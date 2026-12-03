using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Remindly.Core;
using Remindly.Core.Sync;

namespace Remindly.Core.Tests;

/// <summary>
/// An in-memory stand-in for the Firestore REST surface that FirestoreTransport uses (list a collection,
/// runQuery "updatedAt &gt; x", get settings/app, documents:commit with an updateTime / exists precondition —
/// answering like the Firestore emulator does: 400 FAILED_PRECONDITION, 409 ALREADY_EXISTS), plus
/// "the phone": an unconditional set() of the {json, updatedAt, schemaVer} envelope, exactly what Android's
/// SyncRepo.pushItems does.
/// </summary>
internal sealed class FakeFirestore : HttpMessageHandler
{
    public sealed record Doc(string Json, long UpdatedAt, int SchemaVer, string UpdateTime);

    private const string Prefix = "projects/test/databases/(default)/documents/users/uid";
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, Doc>> _cols = new();
    private readonly List<string> _calls = new();
    private int _clock;

    /// <summary>"collection/id" → HTTP status and Google status word to answer a write with (a record the cloud refuses).</summary>
    public Dictionary<string, (int Http, string Word)> Refuse { get; } = new();
    /// <summary>Goes up on every stored change.</summary>
    public long Version { get; private set; }

    public List<string> Calls { get { lock (_gate) return _calls.ToList(); } }
    public void ClearCalls() { lock (_gate) _calls.Clear(); }

    public Doc? Get(string collection, string id)
    {
        lock (_gate) return _cols.TryGetValue(collection, out var c) && c.TryGetValue(id, out var d) ? d : null;
    }

    public Dictionary<string, Dictionary<string, Doc>> Copy()
    {
        lock (_gate) return _cols.ToDictionary(kv => kv.Key, kv => new Dictionary<string, Doc>(kv.Value));
    }

    private string Tick() => CloudWire.FormatUpdateTime(1_700_000_000 + ++_clock, 123_456_000);

    /// <summary>What Android does: col.document(id).set(mapOf("json", "updatedAt", "schemaVer")) — no precondition.</summary>
    public void PhoneSet(string collection, string id, string json, long updatedAt, int schemaVer = 71)
    {
        lock (_gate)
        {
            if (!_cols.TryGetValue(collection, out var c)) _cols[collection] = c = new();
            c[id] = new Doc(json, updatedAt, schemaVer, Tick());
            Version++;
        }
    }

    private static JsonObject Wire(string collection, string id, Doc d) => new()
    {
        ["name"] = $"{Prefix}/{collection}/{id}",
        ["updateTime"] = d.UpdateTime,
        ["fields"] = new JsonObject
        {
            ["json"] = new JsonObject { ["stringValue"] = d.Json },
            ["updatedAt"] = new JsonObject { ["integerValue"] = d.UpdatedAt.ToString() },
            ["schemaVer"] = new JsonObject { ["integerValue"] = d.SchemaVer.ToString() },
        },
    };

    private static HttpResponseMessage Reply(HttpStatusCode code, JsonNode? body) =>
        new(code) { Content = new StringContent(body?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(int http, string word) => Reply((HttpStatusCode)http,
        new JsonObject { ["error"] = new JsonObject { ["code"] = http, ["status"] = word, ["message"] = "refused" } });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
        var path = Uri.UnescapeDataString(r.RequestUri!.AbsolutePath);
        var body = r.Content == null ? null : JsonNode.Parse(await r.Content.ReadAsStringAsync(ct));

        lock (_gate)
        {
            if (r.Method == HttpMethod.Post && path.EndsWith("/documents:commit", StringComparison.Ordinal))
            {
                var write = body!["writes"]![0]!;
                var name = write["update"]!["name"]!.GetValue<string>();
                var doc = name[(name.IndexOf(Prefix, StringComparison.Ordinal) + Prefix.Length)..].Trim('/').Split('/');
                var (col, id) = (doc[0], doc[1]);
                if (Refuse.TryGetValue($"{col}/{id}", out var refusal))
                {
                    _calls.Add($"WRITE {col}/{id} REFUSED {refusal.Word}");
                    return Error(refusal.Http, refusal.Word);
                }
                if (!_cols.TryGetValue(col, out var c)) _cols[col] = c = new();
                c.TryGetValue(id, out var existing);
                var precondition = write["currentDocument"];
                if (precondition?["exists"] is { } exists && !exists.GetValue<bool>())
                {
                    if (existing != null) { _calls.Add($"WRITE {col}/{id} CONFLICT"); return Error(409, "ALREADY_EXISTS"); }
                }
                else if (existing == null || CloudWire.CompareUpdateTime(precondition?["updateTime"]?.GetValue<string>(), existing.UpdateTime) != 0)
                {
                    _calls.Add($"WRITE {col}/{id} CONFLICT");
                    return Error(400, "FAILED_PRECONDITION");
                }
                var f = write["update"]!["fields"]!;
                var saved = new Doc(f["json"]!["stringValue"]!.GetValue<string>(),
                    long.Parse(f["updatedAt"]!["integerValue"]!.GetValue<string>()),
                    int.Parse(f["schemaVer"]!["integerValue"]!.GetValue<string>()), Tick());
                c[id] = saved;
                Version++;
                _calls.Add($"WRITE {col}/{id} updatedAt={saved.UpdatedAt}");
                return Reply(HttpStatusCode.OK, new JsonObject
                {
                    ["writeResults"] = new JsonArray(new JsonObject { ["updateTime"] = saved.UpdateTime }),
                    ["commitTime"] = saved.UpdateTime,
                });
            }

            var rel = path[(path.IndexOf(Prefix, StringComparison.Ordinal) + Prefix.Length)..];
            if (r.Method == HttpMethod.Post && rel == ":runQuery")
            {
                var col = body!["structuredQuery"]!["from"]![0]!["collectionId"]!.GetValue<string>();
                var after = long.Parse(body["structuredQuery"]!["where"]!["fieldFilter"]!["value"]!["integerValue"]!.GetValue<string>());
                _calls.Add($"QUERY {col} updatedAt>{after}");
                var rows = new JsonArray();
                if (_cols.TryGetValue(col, out var c))
                    foreach (var (id, d) in c.Where(kv => kv.Value.UpdatedAt > after))
                        rows.Add(new JsonObject { ["document"] = Wire(col, id, d) });
                if (rows.Count == 0) rows.Add(new JsonObject { ["readTime"] = Tick() });
                return Reply(HttpStatusCode.OK, rows);
            }

            var parts = rel.Trim('/').Split('/');
            if (r.Method == HttpMethod.Get && parts.Length == 1)
            {
                _calls.Add($"FULL {parts[0]}");
                var docs = new JsonArray();
                if (_cols.TryGetValue(parts[0], out var c)) foreach (var (id, d) in c) docs.Add(Wire(parts[0], id, d));
                return Reply(HttpStatusCode.OK, new JsonObject { ["documents"] = docs });
            }
            if (r.Method == HttpMethod.Get && parts.Length == 2)
            {
                _calls.Add($"GET {parts[0]}/{parts[1]}");
                return _cols.TryGetValue(parts[0], out var c) && c.TryGetValue(parts[1], out var d)
                    ? Reply(HttpStatusCode.OK, Wire(parts[0], parts[1], d))
                    : Reply(HttpStatusCode.NotFound, null);
            }
            return Reply(HttpStatusCode.NotFound, null);
        }
    }
}

/// <summary>
/// A live listener over <see cref="FakeFirestore"/>: its copy follows the cloud at once, or stays where it was
/// while <see cref="Frozen"/> (a listener that has not caught up yet), or is not live at all.
/// </summary>
internal sealed class FakeFeed : ICloudFeed
{
    private readonly FakeFirestore _cloud;
    private CloudSnapshot? _held;

    public FakeFeed(FakeFirestore cloud, bool live = true) { _cloud = cloud; IsLive = live; }

    public event Action? Changed;
    public bool IsLive { get; private set; }
    public string? LastError { get; private set; }
    public int Starts { get; private set; }
    public int Stops { get; private set; }

    /// <summary>While true the copy does not follow the cloud (the listener is behind).</summary>
    public bool Frozen
    {
        get => _held != null;
        set => _held = value ? Build() : null;
    }

    public void GoLive() { IsLive = true; LastError = null; Changed?.Invoke(); }
    public void Drop(string why = "No connection to Firestore.") { IsLive = false; LastError = why; Changed?.Invoke(); }
    /// <summary>The server pushed a change: wake whoever listens.</summary>
    public void Push() => Changed?.Invoke();

    public void Start() => Starts++;
    public void Stop() => Stops++;
    public void Dispose() { }

    public CloudSnapshot? Snapshot() => !IsLive ? null : _held is { } held ? Clone(held) : Build();

    private CloudSnapshot Build()
    {
        var copy = _cloud.Copy();
        CloudDocument? settings = null;
        var collections = new Dictionary<string, Dictionary<string, CloudDocument>>();
        foreach (var (name, docs) in copy)
        {
            if (name == "settings")
            {
                if (docs.TryGetValue("app", out var s)) settings = new CloudDocument("app", s.Json, s.UpdatedAt, s.SchemaVer, s.UpdateTime);
                continue;
            }
            collections[name] = docs.ToDictionary(kv => kv.Key,
                kv => new CloudDocument(kv.Key, kv.Value.Json, kv.Value.UpdatedAt, kv.Value.SchemaVer, kv.Value.UpdateTime));
        }
        return new CloudSnapshot { Collections = collections, Settings = settings, Version = _cloud.Version };
    }

    private static CloudSnapshot Clone(CloudSnapshot s) => new()
    {
        Collections = s.Collections.ToDictionary(kv => kv.Key, kv => new Dictionary<string, CloudDocument>(kv.Value)),
        Settings = s.Settings,
        Version = s.Version,
    };
}

/// <summary>A Windows PC: local data and the real sync engine over the fake cloud.</summary>
internal sealed class FakePc : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "remindly-sync-" + Guid.NewGuid().ToString("N"));
    private readonly object _dataGate = new();
    private readonly FakeFirestore _cloud;
    public RemindlyData Data { get; private set; }
    public DesktopCloudSync Sync { get; private set; } = null!;
    public FirebaseAuth Auth { get; private set; } = null!;

    public FakePc(FakeFirestore cloud, ICloudFeed? feed = null, TimeSpan? fallbackFullRead = null, TimeSpan? idle = null)
    {
        _cloud = cloud;
        Data = DataStore.Heal(new RemindlyData(), Clock.NowMs());
        Start(feed, fallbackFullRead, idle);
    }

    /// <summary>A new engine = the app was closed and opened again (what the engine knows about the cloud is in memory only).</summary>
    public void Start(ICloudFeed? feed = null, TimeSpan? fallbackFullRead = null, TimeSpan? idle = null)
    {
        var cfg = new FirebaseConfig { ProjectId = "test", ApiKey = "k" };
        Auth = new FirebaseAuth(cfg, Path.Combine(_dir, "secure-" + Guid.NewGuid().ToString("N")));
        Auth.UseTestSession("uid", "t@example.com");
        var transport = new FirestoreTransport(cfg, Auth, new HttpClient(_cloud, disposeHandler: false), "http://fake/v1/");
        Sync = new DesktopCloudSync(transport, Auth,
            snapshot: () => { lock (_dataGate) return Json.Deserialize(Json.Serialize(Data))!; },
            apply: incoming => { lock (_dataGate) DataStore.MergeInto(Data, incoming, Clock.NowMs()); },   // AppState.ApplyCloud's merge
            feed: feed)   // no link source: the login-check gate (LoginCheckTests) is not what these tests are about
        {
            FallbackFullReadInterval = fallbackFullRead ?? TimeSpan.FromMinutes(10),
            IdleInterval = idle ?? TimeSpan.FromSeconds(15),
            FeedGrace = TimeSpan.Zero,
            // Enabled without the background loop, so every cycle a test runs is explicit and ordered.
            Enabled = true,
        };
    }

    /// <summary>One timer-driven cycle (not the "Sync now" button).</summary>
    public Task<CycleResult> Cycle() => Sync.SyncCycleAsync(forceFullRead: false);

    public Item Item(long id) { lock (_dataGate) return Data.Items.Single(i => i.Id == id); }
    public Item? Find(long id) { lock (_dataGate) return Data.Items.FirstOrDefault(i => i.Id == id); }

    public void Edit(long id, Func<Item, Item> change)
    {
        lock (_dataGate)
        {
            int at = Data.Items.FindIndex(i => i.Id == id);
            Data.Items[at] = change(Data.Items[at]);
        }
    }

    public void Add(Item item) { lock (_dataGate) Data.Items.Add(item); }

    public void Dispose()
    {
        try { Sync.Dispose(); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A task as the phone's Gson writes it (the Windows model mirrors it field for field).</summary>
    public static string PhoneTask(long id, string title, long updatedAt, bool done = false) =>
        JsonSerializer.Serialize(new Item
        {
            Id = id, Tab = Tab.TASKS, Title = title, CreatedAt = 500, UpdatedAt = updatedAt, Done = done, DoneAt = done ? updatedAt : null,
        }, Json.Options);
}
