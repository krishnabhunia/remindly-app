using System.Text;
using System.Text.Json.Nodes;
using Remindly.Core;
using Remindly.Core.Sync;
using Xunit;
using Xunit.Abstractions;

namespace Remindly.Core.Tests;

/// <summary>
/// The real gRPC listener (FirestoreLiveFeed) and the real engine against a local Firestore emulator.
/// Set FIRESTORE_EMULATOR_HOST (for example 127.0.0.1:8085 — "gcloud emulators firestore start
/// --host-port=127.0.0.1:8085"). "The phone" writes through the emulator's REST API exactly the envelope
/// Android's SyncRepo writes: { json, updatedAt, schemaVer: 71 }, with no precondition.
///
/// Without an emulator these tests return at once: CI has none. They were run locally before the pull
/// request (see its "How tested" section).
/// </summary>
public class EmulatorLiveSyncTests : IDisposable
{
    private static readonly string? Host = Environment.GetEnvironmentVariable("FIRESTORE_EMULATOR_HOST");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "remindly-emu-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _http = new();
    private readonly FirebaseConfig _cfg = new() { ProjectId = "remindly-test", ApiKey = "x" };
    private readonly string _uid = "uid-" + Guid.NewGuid().ToString("N")[..10];
    private readonly ITestOutputHelper _out;

    public EmulatorLiveSyncTests(ITestOutputHelper output) => _out = output;

    public void Dispose()
    {
        _http.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private bool NoEmulator()
    {
        if (!string.IsNullOrWhiteSpace(Host)) return false;
        _out.WriteLine("FIRESTORE_EMULATOR_HOST is not set — emulator test not run.");
        return true;
    }

    private string DocUrl(string collection, string id) =>
        $"http://{Host}/v1/projects/{_cfg.ProjectId}/databases/(default)/documents/users/{_uid}/{collection}/{id}";

    private async Task<HttpResponseMessage> Owner(HttpMethod method, string url, JsonNode? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Add("Authorization", "Bearer owner");
        if (body != null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        return await _http.SendAsync(request);
    }

    /// <summary>Android's col.document(id).set(mapOf("json", "updatedAt", "schemaVer")).</summary>
    private async Task PhoneSets(string collection, string id, string json, long updatedAt)
    {
        var body = new JsonObject
        {
            ["fields"] = new JsonObject
            {
                ["json"] = new JsonObject { ["stringValue"] = json },
                ["updatedAt"] = new JsonObject { ["integerValue"] = updatedAt.ToString() },
                ["schemaVer"] = new JsonObject { ["integerValue"] = "71" },
            },
        };
        (await Owner(HttpMethod.Patch, DocUrl(collection, id), body)).EnsureSuccessStatusCode();
    }

    private async Task<CloudDocument?> CloudHolds(string collection, string id)
    {
        using var response = await Owner(HttpMethod.Get, DocUrl(collection, id));
        return response.IsSuccessStatusCode ? FirestoreTransport.Decode(JsonNode.Parse(await response.Content.ReadAsStringAsync())) : null;
    }

    private FirebaseAuth SignedIn()
    {
        var auth = new FirebaseAuth(_cfg, Path.Combine(_dir, "secure-" + Guid.NewGuid().ToString("N")));
        auth.UseTestSession(_uid, "t@example.com");   // its ID token is the emulator's "owner"
        return auth;
    }

    private FirestoreLiveFeed Listener(FirebaseAuth auth) => new(_cfg, auth, DesktopCloudSync.Collections)
    {
        EmulatorEndpoint = Host,
        EmulatorToken = "owner",
        FirstBackoff = TimeSpan.FromMilliseconds(200),
        Log = (message, error) => _out.WriteLine(message + (error == null ? "" : " — " + error.Message)),
    };

    private static async Task<bool> Until(Func<bool> condition, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }

    private static async Task<bool> Until(Func<Task<bool>> condition, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(100);
        }
        return await condition();
    }

    [Fact]
    public async Task The_listener_mirrors_the_account_and_delivers_every_change_whatever_its_stamp()
    {
        if (NoEmulator()) return;
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);
        await PhoneSets("shops", "9", """{"id":9,"name":"D-Mart","updatedAt":50}""", 50);
        await PhoneSets("settings", "app", """{"settingsUpdatedAt":700,"shopLists":[]}""", 700);

        using var feed = Listener(SignedIn());
        int raised = 0;
        feed.Changed += () => Interlocked.Increment(ref raised);
        Assert.Null(feed.Snapshot());                              // nothing until it is live
        feed.Start();
        feed.Start();                                              // a second Start is harmless
        Assert.True(await Until(() => feed.IsLive), "the listener never became live: " + feed.LastError);

        var first = feed.Snapshot()!;
        Assert.Equal(1000, first.Collections["items"]["1"].UpdatedAt);
        Assert.Equal(71, first.Collections["items"]["1"].SchemaVer);
        Assert.Equal("D-Mart", JsonNode.Parse(first.Collections["shops"]["9"].Json)!["name"]!.GetValue<string>());
        Assert.Empty(first.Collections["calls"]);
        Assert.Empty(first.Collections["places"]);
        Assert.Equal(700, first.Settings!.UpdatedAt);
        Assert.True(raised >= 1);

        // The listener's commit time is the SAME instant the REST API reports (it becomes the write precondition).
        var rest = await CloudHolds("items", "1");
        Assert.Equal(0, CloudWire.CompareUpdateTime(rest!.UpdateTime, first.Collections["items"]["1"].UpdateTime));

        // A copy with an OLDER stamp (a phone's start-up overwrite): a "changed after" query cannot see it, the listener does.
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Buy milk (stale phone copy)", 400), 400);
        Assert.True(await Until(() => feed.Snapshot()?.Collections["items"]["1"].UpdatedAt == 400));
        Assert.True(feed.Snapshot()!.Version > first.Version);

        // New documents, the settings document and deletions follow too.
        await PhoneSets("calls", "3", """{"id":3,"number":"+911234567890","source":"MANUAL","updatedAt":60}""", 60);
        await PhoneSets("settings", "app", """{"settingsUpdatedAt":900,"shopLists":[]}""", 900);
        Assert.True(await Until(() => feed.Snapshot() is { } s && s.Collections["calls"].ContainsKey("3") && s.Settings?.UpdatedAt == 900));
        (await Owner(HttpMethod.Delete, DocUrl("calls", "3"))).EnsureSuccessStatusCode();
        Assert.True(await Until(() => feed.Snapshot() is { } s && !s.Collections["calls"].ContainsKey("3")));

        feed.Stop();
        Assert.False(feed.IsLive);
        Assert.Null(feed.Snapshot());
    }

    [Fact]
    public async Task Write_preconditions_hold_on_a_real_firestore_implementation()
    {
        if (NoEmulator()) return;
        var auth = SignedIn();
        using var transport = new FirestoreTransport(_cfg, auth, apiBase: $"http://{Host}/v1/");
        var none = CancellationToken.None;

        // New record: goes in once; a second "must not exist" write is a lost race, not an overwrite.
        var created = await transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "From the PC", 2000), 2000, 71), null, none);
        Assert.False(string.IsNullOrEmpty(created.UpdateTime));
        var again = await Assert.ThrowsAsync<FirestoreRequestException>(() =>
            transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "Other", 2100), 2100, 71), null, none));
        Assert.True(again.IsConflict);

        // Update with the commit time this PC holds: accepted, and the result names the next one.
        var updated = await transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "Edited on the PC", 3000), 3000, 71), created, none);
        Assert.True(CloudWire.CompareUpdateTime(updated.UpdateTime, created.UpdateTime) > 0);
        Assert.Equal(0, CloudWire.CompareUpdateTime(updated.UpdateTime, (await CloudHolds("items", "1"))!.UpdateTime));

        // The phone writes in between: the PC's stale write is refused and the phone's copy is intact.
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Edited on the phone", 3500), 3500);
        var stale = await Assert.ThrowsAsync<FirestoreRequestException>(() =>
            transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "Blind overwrite", 3200), 3200, 71), updated, none));
        Assert.True(stale.IsConflict);
        Assert.Equal(3500, (await CloudHolds("items", "1"))!.UpdatedAt);

        // With the copy read through REST (6 digits) and through the listener (9 digits) alike.
        var read = (await transport.ReadCollectionAsync("items", none))["1"];
        var afterRead = await transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "PC again", 4000), 4000, 71), read, none);
        var nineDigits = afterRead with { UpdateTime = PadToNanoseconds(afterRead.UpdateTime!) };
        await transport.CommitAsync("items", new CloudDocument("1", FakePc.PhoneTask(1, "PC once more", 5000), 5000, 71), nineDigits, none);
        Assert.Equal(5000, (await CloudHolds("items", "1"))!.UpdatedAt);
    }

    private static string PadToNanoseconds(string time)
    {
        var t = time.TrimEnd('Z');
        int dot = t.IndexOf('.');
        return (dot < 0 ? t + "." : t[..(dot + 1)]) + (dot < 0 ? "" : t[(dot + 1)..]).PadRight(9, '0') + "Z";
    }

    [Fact]
    public async Task Another_accounts_documents_never_reach_this_listener()
    {
        if (NoEmulator()) return;
        var other = "other-" + Guid.NewGuid().ToString("N")[..8];
        var url = $"http://{Host}/v1/projects/{_cfg.ProjectId}/databases/(default)/documents/users/{other}/items/1";
        var body = JsonNode.Parse("""{"fields":{"json":{"stringValue":"{}"},"updatedAt":{"integerValue":"1"},"schemaVer":{"integerValue":"71"}}}""");
        (await Owner(HttpMethod.Patch, url, body)).EnsureSuccessStatusCode();
        await PhoneSets("items", "2", FakePc.PhoneTask(2, "Mine", 10), 10);

        using var feed = Listener(SignedIn());
        feed.Start();
        Assert.True(await Until(() => feed.IsLive), "the listener never became live: " + feed.LastError);

        Assert.Equal(new[] { "2" }, feed.Snapshot()!.Collections["items"].Keys.ToArray());
    }

    [Fact]
    public async Task End_to_end_a_low_stamped_phone_edit_arrives_and_a_stale_overwrite_is_sent_again()
    {
        if (NoEmulator()) return;
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);

        var gate = new object();
        var data = DataStore.Heal(new RemindlyData(), Clock.NowMs());
        var auth = SignedIn();
        using var transport = new FirestoreTransport(_cfg, auth, apiBase: $"http://{Host}/v1/");
        using var sync = new DesktopCloudSync(transport, auth,
            snapshot: () => { lock (gate) return Json.Deserialize(Json.Serialize(data))!; },
            apply: incoming => { lock (gate) DataStore.MergeInto(data, incoming, Clock.NowMs()); },
            feed: Listener(auth))
        {
            IdleInterval = TimeSpan.FromMilliseconds(400),         // a local change is uploaded within this time
            FeedGrace = TimeSpan.FromSeconds(10),
        };
        Item? Local(long id) { lock (gate) return data.Items.FirstOrDefault(i => i.Id == id); }

        sync.SetEnabled(true);
        Assert.True(await Until(() => Local(1)?.Title == "Buy milk"), "first sync did not bring the phone's task: " + sync.LastError);
        Assert.True(await Until(() => sync.Live), "the listener never became live: " + sync.LiveError);

        // The PC adds a task stamped 5000; it reaches the cloud.
        lock (gate) data.Items.Add(new Item { Id = 2, Tab = Tab.TASKS, Title = "PC task", CreatedAt = 5000, UpdatedAt = 5000 });
        Assert.True(await Until(async () => (await CloudHolds("items", "2"))?.UpdatedAt == 5000));

        // Row 1: the phone edits task 1 with stamp 4000 — below the PC's newest stamp.
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Buy milk AND bread", 4000), 4000);
        Assert.True(await Until(() => Local(1)?.Title == "Buy milk AND bread"), "the low-stamped phone edit never arrived");

        // The PC ticks it (stamp 6000); the cloud follows. This write's precondition is the commit time the LISTENER reported.
        lock (gate)
        {
            int at = data.Items.FindIndex(i => i.Id == 1);
            data.Items[at] = data.Items[at] with { Done = true, DoneAt = 6000, UpdatedAt = 6000 };
        }
        Assert.True(await Until(async () => (await CloudHolds("items", "1"))?.UpdatedAt == 6000), "the PC's tick never reached the cloud: " + sync.LastError);

        // Rows 3 and 4: a phone that was not running starts and puts its stamp-4000 copy back.
        await PhoneSets("items", "1", FakePc.PhoneTask(1, "Buy milk AND bread", 4000), 4000);
        Assert.True(await Until(async () => (await CloudHolds("items", "1"))?.UpdatedAt == 6000), "the PC did not send its newer copy again: " + sync.LastError);
        var healed = JsonNode.Parse((await CloudHolds("items", "1"))!.Json)!;
        Assert.True(healed["done"]!.GetValue<bool>());
        Assert.True(Local(1)!.Done);

        Assert.True(await Until(() => sync.Status == CloudStatus.UpToDate && sync.LastError == null), $"ended {sync.Status}: {sync.LastError}");
        Assert.True(sync.LastSuccessAt > 0);
        sync.SetEnabled(false);
    }
}
