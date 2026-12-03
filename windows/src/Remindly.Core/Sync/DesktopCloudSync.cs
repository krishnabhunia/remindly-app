using System.Text.Json;

namespace Remindly.Core.Sync;

public enum CloudStatus { SignedOut, Paused, Connecting, Syncing, UpToDate, Error }

/// <summary>What one sync cycle did (tests and the loop's pacing read it).</summary>
public sealed record CycleResult(bool Live, bool FullRead, int Uploaded, int Conflicts, int Failed, string? Error);

/// <summary>
/// Read-before-write, non-destructive Firestore reconciliation with the Android app. Android's collections use
/// a JSON envelope, last-writer-wins timestamps and deletion tombstones; the desktop preserves unknown Android
/// fields before writing a modified record back.
///
/// How this PC learns what the cloud holds (issue #23):
///   1. A live listener (<see cref="ICloudFeed"/>) delivers every change, whatever updatedAt the writing
///      device stamped on it — including a phone that put an OLDER copy back.
///   2. While the listener is not connected: the "changed after the newest stamp seen" query every cycle
///      (quick, but blind to anything stamped at or below that mark) plus a full re-read every
///      <see cref="FallbackFullReadInterval"/> and on "Sync now", which catches the rest.
///
/// Every cycle then (a) merges cloud records into the local data, never as a replace, and (b) uploads each
/// local record that is NEWER than the cloud's copy. (b) is also the re-send rule: when the cloud holds an
/// older copy than this PC — a phone that was not running overwrote it at start-up — this PC sends its
/// copy again, so both devices end on the newest version.
///
/// The login-check gate (2.22) stands in front of all of it: with a link source given, this PC's data must
/// be linked to exactly the signed-in ID before any cycle runs or the listener connects.
/// </summary>
public sealed class DesktopCloudSync : IDisposable
{
    /// <summary>The record collections shared with Android's Sync.kt (settings/app is handled separately).</summary>
    public static readonly string[] Collections = FirestoreTransport.SyncedCollections;
    private const string SettingsKey = "settings/app";

    private readonly FirestoreTransport _transport;
    private readonly FirebaseAuth _auth;
    private readonly ICloudFeed? _feed;
    private readonly Func<RemindlyData> _snapshot;
    private readonly Action<RemindlyData> _apply;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<string?>? _linkedUid;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);

    // ── What the cloud holds, as far as this PC knows. Touched only while _gate is held. ──
    private Dictionary<string, Dictionary<string, CloudDocument>> _view = EmptyView();
    private CloudDocument? _viewSettings;
    /// <summary>The view is a whole copy (a live snapshot or a full read), not just what a "changed after" query returned.</summary>
    private bool _viewComplete;
    private FullReadSchedule? _fullReads;
    /// <summary>A write was refused because the cloud copy had moved on: read everything again next cycle.</summary>
    private bool _readAgain;
    /// <summary>"collection/id" → what this PC wrote, kept until the listener's copy has caught up with that write.</summary>
    private readonly Dictionary<string, CloudDocument> _ownWrites = new();
    private readonly HashSet<string> _warned = new();
    private volatile bool _forget;

    private CancellationTokenSource? _loopCancel;
    private Task? _loop;
    private string? _loopError;
    private bool _disposed;
    private string? _cachedUserId;

    /// <summary>How long the loop rests when nothing wakes it (a local change is uploaded within this time).</summary>
    public TimeSpan IdleInterval { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Without a live listener the whole cloud copy is read again at this interval.</summary>
    public TimeSpan FallbackFullReadInterval { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>At start the listener gets this long to connect before the first cycle reads over REST instead.</summary>
    public TimeSpan FeedGrace { get; init; } = TimeSpan.FromSeconds(8);

    public CloudStatus Status { get; private set; } = CloudStatus.SignedOut;
    public string? LastError { get; private set; }
    public long LastSuccessAt { get; private set; }
    public int Progress { get; private set; }
    /// <summary>Tests set this without <see cref="SetEnabled"/>, so every cycle they run is explicit and ordered.</summary>
    public bool Enabled { get; internal set; }
    /// <summary>True while the live listener is connected and current (cloud changes arrive within seconds).</summary>
    public bool Live => _feed?.IsLive == true;
    /// <summary>Why the live listener is not connected; null while it is, or when there is none.</summary>
    public string? LiveError => _feed?.LastError;
    public event Action? Changed;

    public DesktopCloudSync(FirestoreTransport transport, FirebaseAuth auth,
        Func<RemindlyData> snapshot, Action<RemindlyData> apply, Func<DateTimeOffset>? now = null,
        Func<string?>? linkedUid = null, ICloudFeed? feed = null)
    {
        _linkedUid = linkedUid;
        _transport = transport;
        _auth = auth;
        _snapshot = snapshot;
        _apply = apply;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _feed = feed;
        _cachedUserId = auth.Uid;
        _auth.Changed += OnAuthChanged;
        if (_feed != null) _feed.Changed += OnFeedChanged;
    }

    private static Dictionary<string, Dictionary<string, CloudDocument>> EmptyView() =>
        Collections.ToDictionary(c => c, _ => new Dictionary<string, CloudDocument>());

    private FullReadSchedule FullReads => _fullReads ??= new FullReadSchedule(FallbackFullReadInterval);

    private void OnAuthChanged()
    {
        // Cancel the old session immediately. The view changes ONLY under _gate (see _forget).
        _loopCancel?.Cancel();
        var uid = _auth.Uid;
        if (_cachedUserId != uid)
        {
            // A new Google account must never reuse another account's copy of the cloud.
            _cachedUserId = uid;
            _forget = true;
            _feed?.Stop();
        }
        SetEnabled(Enabled);
    }

    private void OnFeedChanged()
    {
        Wake();
        Changed?.Invoke();   // the status line shows whether live updates are connected
    }

    /// <summary>Run the next cycle now instead of after the idle interval.</summary>
    public void Wake()
    {
        try { if (_wake.CurrentCount == 0) _wake.Release(); }
        catch (SemaphoreFullException) { /* already signalled */ }
        catch (ObjectDisposedException) { /* shutting down */ }
    }

    private void Report(CloudStatus state, int progress, string? error = null)
    {
        Status = state;
        Progress = progress;
        LastError = error;
        Changed?.Invoke();
    }

    /// <summary>
    /// The login-check gate (2.22): when a link source is given, this PC's data must be linked to exactly the
    /// signed-in ID before any cycle runs. Every path into a sync cycle passes through here.
    /// </summary>
    public bool LinkedToSignedIn => _linkedUid == null || LoginCheck.MayUpload(_linkedUid(), _auth.Uid);

    public void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        if (!enabled || !_auth.IsSignedIn)
        {
            _loopCancel?.Cancel();
            _feed?.Stop();
            Report(!_auth.IsSignedIn ? CloudStatus.SignedOut : CloudStatus.Paused, 0);
            return;
        }
        if (!LinkedToSignedIn)
        {
            // Signed in, but this PC's data belongs to nobody or to another ID: never start the loop or the listener.
            Enabled = false;
            _loopCancel?.Cancel();
            _feed?.Stop();
            Log.Warn("Cloud sync not started: " + LoginCheck.NotLinkedMessage);
            Report(CloudStatus.Paused, 0);
            return;
        }
        _feed?.Start();
        if (_loop is { IsCompleted: false } && _loopCancel?.IsCancellationRequested == false) return;
        _loopCancel?.Dispose();
        _loopCancel = new CancellationTokenSource();
        var ct = _loopCancel.Token;
        Report(CloudStatus.Connecting, 0);
        _loop = Task.Run(() => LoopAsync(ct), ct);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // Give the listener a moment: its first snapshot makes a separate REST read of everything unnecessary.
        if (_feed != null && FeedGrace > TimeSpan.Zero)
        {
            try { if (!_feed.IsLive) await _wake.WaitAsync(FeedGrace, ct); }
            catch (OperationCanceledException) { return; }
        }
        int quick = 0;
        while (!ct.IsCancellationRequested)
        {
            bool again = false;
            try
            {
                var result = await SyncCycleAsync(false, ct);
                again = result.Conflicts > 0;
                _loopError = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // The cycle already reported the error; the log gets it once per outage, not every 15 seconds.
                if (_loopError != ex.Message) Log.Error("Cloud sync cycle failed", ex);
                _loopError = ex.Message;
            }
            try
            {
                // A refused write means the cloud copy moved on: look again soon (twice at most, then the normal pace).
                quick = again && quick < 2 ? quick + 1 : 0;
                if (quick > 0) await Task.Delay(TimeSpan.FromSeconds(2), ct);
                else if (await _wake.WaitAsync(IdleInterval, ct))
                    await Task.Delay(TimeSpan.FromMilliseconds(300), ct);   // let a burst of changes arrive as one batch
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>"Sync now": a full, authoritative pass (reads everything again unless the live listener is connected).</summary>
    public Task SyncNowAsync(CancellationToken ct = default) => SyncCycleAsync(true, ct);

    internal async Task<CycleResult> SyncCycleAsync(bool forceFullRead, CancellationToken ct = default)
    {
        // The link is checked first so "Sync now" on an unlinked PC says what is actually missing.
        if (_auth.IsSignedIn && !LinkedToSignedIn) throw new InvalidOperationException(LoginCheck.NotLinkedMessage);
        if (!Enabled || !_auth.IsSignedIn) throw new InvalidOperationException("Sign in and enable cloud sync first.");
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct, _loopCancel?.Token ?? CancellationToken.None);
        ct = session.Token;
        await _gate.WaitAsync(ct);
        try
        {
            var uid = _auth.Uid;
            void CheckSession()
            {
                ct.ThrowIfCancellationRequested();
                if (!Enabled || !_auth.IsSignedIn || uid != _auth.Uid)
                    throw new OperationCanceledException("Cloud account changed during sync.");
                if (!LinkedToSignedIn)
                    throw new OperationCanceledException("This PC's data is no longer linked to the signed-in Google ID.");
            }
            CheckSession();
            if (_cachedUserId != uid || _forget)
            {
                _forget = false;
                _cachedUserId = uid;
                Forget();
            }
            Report(CloudStatus.Syncing, 5);

            // ── 1. What does the cloud hold? ──
            bool live = false, fullRead = false;
            if (_feed is { IsLive: true } && _feed.Snapshot() is { } snapshot)
            {
                AdoptLive(snapshot);
                live = true;
            }
            else if (!_viewComplete || forceFullRead || _readAgain || Collections.Any(c => FullReads.IsDue(c, _now())))
            {
                await ReadEverythingAsync(ct);
                fullRead = true;
            }
            else await ReadChangesAsync(ct);
            CheckSession();
            Report(CloudStatus.Syncing, 40);

            // ── 2. Compare with this PC. A deep snapshot and the apply callback are marshalled to the UI
            //       thread by the caller; DataStore.MergeInto is last-writer-wins, so edits made meanwhile survive. ──
            var before = _snapshot();
            CheckSession();
            var incoming = new RemindlyData();
            var uploads = new List<(string Collection, CloudDocument Desired, CloudDocument? Old)>();
            int unreadable = 0;

            void Plan<T>(string collection, IEnumerable<T> local, Action<List<T>> accept, Func<T, long> id, Func<T, long> stamp)
            {
                var remote = _view[collection];
                var localById = new Dictionary<string, T>();
                foreach (var rec in local) localById.TryAdd(Key(id(rec)), rec);
                var arrived = new List<T>();
                foreach (var d in remote.Values)
                {
                    try
                    {
                        var wire = d.Json;
                        if (d.SchemaVer < CloudWire.Schema && localById.TryGetValue(d.Id, out var localExisting))
                            wire = CloudWire.OverlayOlderWriter(wire, JsonSerializer.Serialize(localExisting, Json.Options));
                        var obj = JsonSerializer.Deserialize<T>(wire, Json.Options);
                        if (obj != null) arrived.Add(obj); else unreadable++;
                    }
                    catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
                    {
                        unreadable++;
                        if (_warned.Add($"{collection}/{d.Id}@{d.UpdateTime}"))
                            Log.Warn($"Unreadable cloud record in {collection}; preserved on server.");
                    }
                }
                accept(arrived);
                foreach (var (key, rec) in localById)
                {
                    remote.TryGetValue(key, out var old);
                    // Newer here than in the cloud (or missing there): send it. This is also what re-sends a
                    // record after a phone put its older copy back.
                    if (!CloudWire.ShouldUpload(stamp(rec), old)) continue;
                    var desktopJson = JsonSerializer.Serialize(rec, Json.Options);
                    string wireJson;
                    try { wireJson = CloudWire.PreserveUnknownFields(desktopJson, old?.Json); }
                    catch (Exception ex) when (ex is JsonException or ArgumentException) { wireJson = desktopJson; }
                    uploads.Add((collection, new CloudDocument(key, wireJson, stamp(rec), CloudWire.Schema), old));
                }
            }

            Plan("items", before.Items, list => incoming.Items = list,
                x => x.Id, x => x.UpdatedAt > 0 ? x.UpdatedAt : x.CreatedAt);
            Plan("calls", before.Calls ?? new(), list => incoming.Calls = list,
                x => x.Id, x => x.UpdatedAt > 0 ? x.UpdatedAt : x.CreatedAt);
            Plan("places", before.Places, list => incoming.Places = list, x => x.Id, x => x.UpdatedAt);
            Plan("shops", before.Shops, list => incoming.Shops = list, x => x.Id, x => x.UpdatedAt);
            Report(CloudStatus.Syncing, 55);

            // Catalogue entities (cities, chains, products) remain local-only until Android reads and writes
            // them too. Task lists, shop lists and the phone's preferences ride the settings document.
            var settingsPlan = CloudListSettings.Reconcile(_viewSettings, before.Settings, _now().ToUnixTimeMilliseconds());
            incoming.Settings = settingsPlan.Incoming;
            if (settingsPlan.Upload is { } settingsUpload) uploads.Add(("settings", settingsUpload, _viewSettings));

            // Pull is applied FIRST, always through the local merge and never as a replace.
            // Even an empty fresh profile cannot erase the phone's Firestore records.
            CheckSession();
            _apply(incoming);
            Report(CloudStatus.Syncing, 70);

            // ── 3. Upload, one record at a time. A record the cloud refuses never holds the others back. ──
            int uploaded = 0, conflicts = 0, failed = 0;
            string? firstError = null;
            foreach (var (collection, desired, old) in uploads)
            {
                CheckSession();
                try
                {
                    var saved = await _transport.CommitAsync(collection, desired, old, ct);
                    uploaded++;
                    if (collection == "settings")
                    {
                        _viewSettings = saved;
                        _ownWrites[SettingsKey] = saved;
                    }
                    else
                    {
                        _view[collection][desired.Id] = saved;
                        _ownWrites[collection + "/" + desired.Id] = saved;
                    }
                }
                catch (FirestoreRequestException ex) when (ex.IsConflict)
                {
                    // The cloud copy changed after this PC read it (a simultaneous phone write). Nothing was
                    // written. The listener delivers the newer copy; without it, read everything again.
                    conflicts++;
                    if (!live) _readAgain = true;
                }
                catch (FirestoreRequestException ex)
                {
                    // Refused for this record (rules, size…): remember it, keep going with the rest.
                    failed++;
                    firstError ??= ex.Message;
                    if (failed >= 3) break;   // the same refusal for everything: stop asking this cycle
                }
                catch (HttpRequestException)
                {
                    // Connection lost mid-upload: what the cloud holds now is uncertain, so start the next
                    // cycle from a whole copy unless the listener keeps one.
                    if (!live) _readAgain = true;
                    throw;
                }
            }
            if (unreadable > 0)
                throw new InvalidOperationException($"{unreadable} cloud record(s) could not be read. They were preserved; synchronization is incomplete.");
            CheckSession();

            if (failed > 0)
            {
                var message = $"{failed} record{(failed == 1 ? "" : "s")} could not be uploaded. {firstError}";
                Log.Warn("Cloud sync: " + message);
                Report(CloudStatus.Error, 100, message);
            }
            else
            {
                LastSuccessAt = _now().ToUnixTimeMilliseconds();
                Report(CloudStatus.UpToDate, 100);
            }
            return new CycleResult(live, fullRead, uploaded, conflicts, failed, firstError);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Report(CloudStatus.Error, Progress, ex.Message);
            throw;
        }
        finally { _gate.Release(); }
    }

    private void Forget()
    {
        _view = EmptyView();
        _viewSettings = null;
        _viewComplete = false;
        FullReads.Clear();
        _readAgain = false;
        _ownWrites.Clear();
        _warned.Clear();
    }

    private static string Key(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The listener's copy becomes the view. A record this PC wrote a moment ago may not be in that copy yet:
    /// until the listener shows that write (or a later one), this PC's own result stands in for it.
    /// </summary>
    private void AdoptLive(CloudSnapshot snapshot)
    {
        var view = snapshot.Collections;
        foreach (var c in Collections) if (!view.ContainsKey(c)) view[c] = new();
        var settings = snapshot.Settings;
        foreach (var (key, mine) in _ownWrites.ToList())
        {
            int slash = key.IndexOf('/');
            var collection = key[..slash];
            var id = key[(slash + 1)..];
            CloudDocument? seen = key == SettingsKey ? snapshot.Settings
                : view.TryGetValue(collection, out var docs) && docs.TryGetValue(id, out var d) ? d : null;
            if (seen != null && CloudWire.CompareUpdateTime(seen.UpdateTime, mine.UpdateTime) >= 0)
                _ownWrites.Remove(key);              // the listener has this write, or something written after it
            else if (key == SettingsKey) settings = mine;
            else if (view.TryGetValue(collection, out var target)) target[id] = mine;
        }
        _view = view;
        _viewSettings = settings;
        _viewComplete = true;
        _readAgain = false;
        MarkWholeCopy();                              // if the listener drops, the full re-read clock starts here
    }

    /// <summary>Reads every collection and the settings document over REST; the view changes only if all of it arrived.</summary>
    private async Task ReadEverythingAsync(CancellationToken ct)
    {
        var fresh = EmptyView();
        foreach (var c in Collections) fresh[c] = await _transport.ReadCollectionAsync(c, ct);
        var settings = await _transport.ReadSettingsAsync(ct);
        _view = fresh;
        _viewSettings = settings;
        _viewComplete = true;
        _readAgain = false;
        _ownWrites.Clear();
        MarkWholeCopy();                              // ONLY here and on a live snapshot — never after a partial read
    }

    private void MarkWholeCopy()
    {
        var now = _now();
        foreach (var c in Collections) FullReads.Completed(c, now);
    }

    /// <summary>
    /// Between full reads without a listener: the quick "stamped above the newest stamp seen" query. It cannot see
    /// a change stamped at or below that mark — the next full read does. Incremental reads never move the
    /// full-read deadline.
    /// </summary>
    private async Task ReadChangesAsync(CancellationToken ct)
    {
        foreach (var c in Collections)
        {
            var docs = _view[c];
            long mark = docs.Count == 0 ? 0 : docs.Values.Max(d => d.UpdatedAt);
            foreach (var (id, doc) in await _transport.ReadChangedCollectionAsync(c, mark, ct)) docs[id] = doc;
        }
        _viewSettings = await _transport.ReadSettingsAsync(ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _auth.Changed -= OnAuthChanged;
        if (_feed != null) _feed.Changed -= OnFeedChanged;
        _loopCancel?.Cancel();
        _feed?.Dispose();
        _transport.Dispose();
    }
}

/// <summary>When each collection is next due for a whole read (24 hours unless told otherwise); incremental polls never slide it.</summary>
internal sealed class FullReadSchedule
{
    private readonly Dictionary<string, DateTimeOffset> _completed = new();
    private readonly TimeSpan _interval;
    public FullReadSchedule(TimeSpan? interval = null) => _interval = interval ?? TimeSpan.FromHours(24);
    public bool IsDue(string collection, DateTimeOffset now) =>
        !_completed.TryGetValue(collection, out var last) || now - last >= _interval;
    public void Completed(string collection, DateTimeOffset now) => _completed[collection] = now;
    public void Clear() => _completed.Clear();
}
