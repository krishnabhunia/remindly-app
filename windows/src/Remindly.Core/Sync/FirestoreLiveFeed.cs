using Google.Api.Gax.Grpc;
using Google.Cloud.Firestore.V1;
using Grpc.Core;

namespace Remindly.Core.Sync;

/// <summary>
/// The live Firestore listener: one gRPC Listen stream (the call the Android SDK's snapshot listeners use)
/// with a query per collection plus the settings document, authenticated with the user's Firebase ID token,
/// so the security rules see the same /users/{uid} owner as on the phone.
///
/// It keeps a mirror of the cloud documents. Every change arrives — a document a phone put back with an OLDER
/// updatedAt included — which a "changed after timestamp X" query cannot see. The loop and the headers are
/// the ones Remindly for Windows 1.0.1 used (windows-earlier/…/FirestoreSync.cs).
///
/// No resume tokens: every (re)connection reads the whole account once, then only changes. Firestore bills
/// one read per document for that; a stream normally stays up for long periods.
/// </summary>
public sealed class FirestoreLiveFeed : ICloudFeed
{
    public const string SettingsCollection = "settings";
    public const string SettingsDocument = "app";

    private readonly FirebaseConfig _cfg;
    private readonly FirebaseAuth _auth;
    private readonly string[] _collections;
    private readonly object _gate = new();
    private Dictionary<string, Dictionary<string, CloudDocument>> _mirror = new();
    private CloudDocument? _settings;
    private long _version;
    private bool _live;
    private FirestoreClient? _client;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <summary>Tests only: "127.0.0.1:8085" (the Firestore emulator) instead of firestore.googleapis.com.</summary>
    public string? EmulatorEndpoint { get; init; }
    /// <summary>Tests only: the emulator's "owner" token instead of a Firebase ID token.</summary>
    public string? EmulatorToken { get; init; }
    /// <summary>Tests only: the first reconnection delay (doubles up to a minute).</summary>
    public TimeSpan FirstBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public event Action? Changed;
    public string? LastError { get; private set; }
    public Action<string, Exception?>? Log { get; set; }

    public FirestoreLiveFeed(FirebaseConfig cfg, FirebaseAuth auth, IEnumerable<string> collections)
    {
        _cfg = cfg;
        _auth = auth;
        _collections = collections.ToArray();
    }

    public bool IsLive { get { lock (_gate) return _live; } }

    public CloudSnapshot? Snapshot()
    {
        lock (_gate)
        {
            if (!_live) return null;
            return new CloudSnapshot
            {
                Collections = _mirror.ToDictionary(kv => kv.Key, kv => new Dictionary<string, CloudDocument>(kv.Value)),
                Settings = _settings,
                Version = _version,
            };
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _cts != null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _ = Task.Run(() => RunAsync(ct), ct);
        }
    }

    public void Stop()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            _cts = null;
            _live = false;
            _mirror = new();
            _settings = null;
            _version++;
            LastError = null;
        }
        try { cts?.Cancel(); cts?.Dispose(); } catch { /* already gone */ }
    }

    public void Dispose()
    {
        lock (_gate) _disposed = true;
        Stop();
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Log?.Invoke("Live feed listener failed", ex); }
    }

    // ───────────────────────── the listen loop ─────────────────────────

    private string Database => _cfg.FirestoreDatabase;

    private FirestoreClient BuildClient()
    {
        // HTTP/2 keep-alive pings: a connection that died silently (laptop sleep, Wi-Fi change, NAT timeout)
        // fails the stream within about a minute instead of looking connected and delivering nothing.
        var adapter = GrpcNetClientAdapter.Default.WithAdditionalOptions(options => options.HttpHandler = new SocketsHttpHandler
        {
            KeepAlivePingDelay = TimeSpan.FromSeconds(45),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(20),
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            EnableMultipleHttp2Connections = true,
        });
        var builder = new FirestoreClientBuilder { GrpcAdapter = adapter };
        if (EmulatorEndpoint != null)
        {
            builder.Endpoint = EmulatorEndpoint;
            builder.ChannelCredentials = ChannelCredentials.Insecure;
        }
        else builder.ChannelCredentials = ChannelCredentials.SecureSsl;   // the user's ID token rides in the call headers
        return builder.Build();
    }

    private async Task<CallSettings> CallSettingsAsync(CancellationToken ct)
    {
        var token = EmulatorToken ?? await _auth.GetIdTokenAsync(ct);
        return CallSettings.FromHeader("Authorization", "Bearer " + token)
            .MergedWith(CallSettings.FromHeader("google-cloud-resource-prefix", Database))
            .MergedWith(CallSettings.FromHeader("x-goog-request-params", "database=" + Uri.EscapeDataString(Database)))
            .MergedWith(CallSettings.FromCancellationToken(ct));
    }

    private Target TargetFor(int id, string collection, string root) => collection == SettingsCollection
        ? new Target
        {
            TargetId = id,
            Documents = new Target.Types.DocumentsTarget { Documents = { $"{root}/{SettingsCollection}/{SettingsDocument}" } },
        }
        : new Target
        {
            TargetId = id,
            Query = new Target.Types.QueryTarget
            {
                Parent = root,
                StructuredQuery = new StructuredQuery { From = { new StructuredQuery.Types.CollectionSelector { CollectionId = collection } } },
            },
        };

    /// <summary>projects/p/databases/(default)/documents/users/{uid}/{collection}/{id} → (collection, id).</summary>
    internal static (string? Collection, string Id) SplitName(string name)
    {
        const string marker = "/documents/users/";
        int at = name.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return (null, "");
        var rest = name[(at + marker.Length)..].Split('/');
        return rest.Length == 3 ? (rest[1], rest[2]) : (null, "");
    }

    /// <summary>A Firestore document → the envelope the phone writes; null when it is not one ({json, updatedAt, schemaVer}).</summary>
    internal static CloudDocument? Decode(Document d, string id)
    {
        if (!d.Fields.TryGetValue("json", out var json) || json.ValueTypeCase != Value.ValueTypeOneofCase.StringValue) return null;
        long stamp = d.Fields.TryGetValue("updatedAt", out var u) && u.ValueTypeCase == Value.ValueTypeOneofCase.IntegerValue ? u.IntegerValue : 0;
        int schema = d.Fields.TryGetValue("schemaVer", out var s) && s.ValueTypeCase == Value.ValueTypeOneofCase.IntegerValue ? (int)s.IntegerValue : 0;
        var time = d.UpdateTime == null ? null : CloudWire.FormatUpdateTime(d.UpdateTime.Seconds, d.UpdateTime.Nanos);
        return new CloudDocument(id, json.StringValue, stamp, schema, time);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var backoff = FirstBackoff;
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var uid = _auth.Uid ?? throw new InvalidOperationException("Signed out");
                var root = $"{_cfg.DocumentsRoot}/users/{uid}";
                _client ??= BuildClient();
                var settings = await CallSettingsAsync(ct);
                using var stream = _client.Listen(settings);

                var targets = new Dictionary<int, string>();
                int next = 1;
                foreach (var c in _collections) targets[next++] = c;
                targets[next] = SettingsCollection;
                foreach (var (id, collection) in targets)
                    await stream.WriteAsync(new ListenRequest { Database = Database, AddTarget = TargetFor(id, collection, root) });

                // Until every target is CURRENT this connection's documents are collected aside; the published
                // mirror (if any) is replaced only by a complete copy.
                var docs = _collections.ToDictionary(c => c, _ => new Dictionary<string, CloudDocument>());
                // Every document name the server sent per target (also ones that are not a Remindly envelope),
                // to compare with the server's own count.
                var names = targets.Values.ToDictionary(c => c, _ => new HashSet<string>());
                CloudDocument? settingsDoc = null;
                var current = new HashSet<int>();
                bool published = false;
                bool dirty = false;

                await foreach (var resp in stream.GetResponseStream().WithCancellation(ct))
                {
                    switch (resp.ResponseTypeCase)
                    {
                        case ListenResponse.ResponseTypeOneofCase.TargetChange:
                        {
                            var change = resp.TargetChange;
                            if (change.TargetChangeType == TargetChange.Types.TargetChangeType.Remove)
                            {
                                var denied = change.Cause?.Code == (int)StatusCode.PermissionDenied;
                                throw new RpcException(new Status(denied ? StatusCode.PermissionDenied : StatusCode.Aborted,
                                    change.Cause?.Message ?? "listen target removed"));
                            }
                            if (change.TargetChangeType == TargetChange.Types.TargetChangeType.Reset)
                            {
                                // "Forget what you have for these targets; their whole content follows, then CURRENT."
                                // (The emulator answers every change to a query this way; the service does it rarely.)
                                foreach (var id in change.TargetIds.Count == 0 ? targets.Keys.ToList() : change.TargetIds.ToList())
                                {
                                    if (!targets.TryGetValue(id, out var collection)) continue;
                                    current.Remove(id);
                                    names[collection].Clear();
                                    if (collection == SettingsCollection) settingsDoc = null;
                                    else docs[collection].Clear();
                                    dirty = true;
                                }
                            }
                            if (change.TargetChangeType == TargetChange.Types.TargetChangeType.Current)
                            {
                                if (change.TargetIds.Count == 0) foreach (var id in targets.Keys) current.Add(id);
                                foreach (var id in change.TargetIds) current.Add(id);
                            }
                            // A consistent point: everything sent so far belongs to one snapshot.
                            bool boundary = change.ResumeToken.Length > 0 || (change.TargetIds.Count == 0 &&
                                change.TargetChangeType is TargetChange.Types.TargetChangeType.NoChange or TargetChange.Types.TargetChangeType.Current);
                            if (boundary && current.Count == targets.Count && (!published || dirty))
                            {
                                lock (_gate)
                                {
                                    if (ct.IsCancellationRequested) return;
                                    _mirror = docs.ToDictionary(kv => kv.Key, kv => new Dictionary<string, CloudDocument>(kv.Value));
                                    _settings = settingsDoc;
                                    _version++;
                                    _live = true;
                                    LastError = null;
                                }
                                if (!published) Log?.Invoke($"Live cloud listener connected ({docs.Values.Sum(d => d.Count)} records)", null);
                                published = true;
                                dirty = false;
                                backoff = FirstBackoff;
                                failures = 0;
                                Raise();
                            }
                            break;
                        }
                        case ListenResponse.ResponseTypeOneofCase.DocumentChange:
                        {
                            var d = resp.DocumentChange.Document;
                            var (collection, id) = SplitName(d.Name);
                            if (collection == null) break;
                            // A change that only lists removed targets means the document left the query.
                            bool left = resp.DocumentChange.TargetIds.Count == 0 && resp.DocumentChange.RemovedTargetIds.Count > 0;
                            if (names.TryGetValue(collection, out var known)) { if (left) known.Remove(id); else known.Add(id); }
                            var doc = left ? null : Decode(d, id);
                            if (collection == SettingsCollection)
                            {
                                if (id != SettingsDocument) break;
                                if (doc != null) { settingsDoc = doc; dirty = true; }
                                else if (left && settingsDoc != null) { settingsDoc = null; dirty = true; }
                            }
                            else if (docs.TryGetValue(collection, out var map))
                            {
                                if (doc != null) { map[id] = doc; dirty = true; }
                                else if (map.Remove(id)) dirty = true;      // left the query, or is no longer a Remindly envelope
                            }
                            break;
                        }
                        case ListenResponse.ResponseTypeOneofCase.DocumentDelete:
                        case ListenResponse.ResponseTypeOneofCase.DocumentRemove:
                        {
                            var name = resp.ResponseTypeCase == ListenResponse.ResponseTypeOneofCase.DocumentDelete
                                ? resp.DocumentDelete.Document : resp.DocumentRemove.Document;
                            var (collection, id) = SplitName(name);
                            if (collection != null && names.TryGetValue(collection, out var known)) known.Remove(id);
                            if (collection == SettingsCollection) { if (id == SettingsDocument && settingsDoc != null) { settingsDoc = null; dirty = true; } }
                            else if (collection != null && docs.TryGetValue(collection, out var map) && map.Remove(id)) dirty = true;
                            break;
                        }
                        case ListenResponse.ResponseTypeOneofCase.Filter:
                        {
                            // The server's count for a target. A different count means documents left the target
                            // without a delete message: start over rather than keep a wrong copy.
                            if (!targets.TryGetValue(resp.Filter.TargetId, out var collection)) break;
                            if (names[collection].Count != resp.Filter.Count)
                                throw new RpcException(new Status(StatusCode.Aborted, $"'{collection}' count differs from the server — reading again"));
                            break;
                        }
                    }
                }
                throw new RpcException(new Status(StatusCode.Unavailable, "listen stream ended"));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested) return;
                var why = Describe(ex);
                bool changed;
                lock (_gate)
                {
                    changed = _live || LastError != why;
                    _live = false;
                    LastError = why;
                }
                // One log line per outage (with the cause the first time), not one per retry while offline.
                if (++failures == 1) Log?.Invoke("Live cloud listener disconnected — " + why, ex is RpcException ? null : ex);
                if (changed) Raise();
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, 60_000));
            }
        }
    }

    private static string Describe(Exception ex) => ex is RpcException rpc
        ? rpc.StatusCode switch
        {
            StatusCode.PermissionDenied => "Firestore security rules refused the live listener.",
            StatusCode.Unauthenticated => "The sign-in was not accepted by Firestore; sign in again if this stays.",
            StatusCode.Unavailable or StatusCode.DeadlineExceeded => "No connection to Firestore.",
            _ => $"Firestore listener stopped ({rpc.StatusCode}).",
        }
        : ex.Message;
}
