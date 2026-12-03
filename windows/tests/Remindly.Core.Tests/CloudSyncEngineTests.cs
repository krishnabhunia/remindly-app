using System.Text.Json.Nodes;
using Remindly.Core;
using Remindly.Core.Sync;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>
/// Issue #23 — Windows and Android drifted apart. These run the REAL DesktopCloudSync + FirestoreTransport
/// against an in-memory Firestore and a "phone" that writes the way Android's SyncRepo does.
///
///   row 1  a phone change stamped at or below the newest stamp this PC has seen must still arrive
///   row 2  without the live listener, the full re-read must really happen while the app keeps running
///   row 3/4  when a phone puts an older copy back, this PC sends its newer copy again (the re-send rule)
///   and    one refused record must not hold the other records back
/// </summary>
public class CloudSyncEngineTests
{
    private static bool CloudDone(FakeFirestore cloud, string id) =>
        JsonNode.Parse(cloud.Get("items", id)!.Json)!["done"]!.GetValue<bool>();

    // ───────────────────────── with the live listener ─────────────────────────

    [Fact]
    public async Task Live_a_phone_edit_stamped_below_this_pcs_newest_stamp_arrives()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);
        using var pc = new FakePc(cloud, new FakeFeed(cloud));
        await pc.Cycle();
        Assert.Equal("Buy milk", pc.Item(1).Title);

        // This PC adds a task at PC-clock 5000 and uploads it: 5000 is now the newest stamp it has seen.
        pc.Add(new Item { Id = 2, Tab = Tab.TASKS, Title = "PC task", CreatedAt = 5000, UpdatedAt = 5000 });
        await pc.Cycle();
        Assert.Equal(5000, cloud.Get("items", "2")!.UpdatedAt);

        // The phone edits task 1 with stamp 4000: its clock is a second behind the PC, or the edit was made
        // offline and only now reached Firestore. 2.16.0's "updatedAt > 5000" query never returned it.
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk AND bread", 4000), 4000);
        cloud.ClearCalls();
        var result = await pc.Cycle();

        Assert.True(result.Live);
        Assert.Equal("Buy milk AND bread", pc.Item(1).Title);
        Assert.Empty(cloud.Calls);   // nothing was read over REST and nothing needed uploading: the listener delivered it
    }

    [Fact]
    public async Task Live_a_phone_that_puts_an_older_copy_back_gets_this_pcs_newer_copy_again()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Pay electricity bill", 1000), 1000);
        using var pc = new FakePc(cloud, new FakeFeed(cloud));
        await pc.Cycle();

        // Ticked on the PC at 2000 and uploaded, while the phone app is not running.
        pc.Edit(1, i => i with { Done = true, DoneAt = 2000, UpdatedAt = 2000 });
        await pc.Cycle();
        Assert.True(CloudDone(cloud, "1"));

        // The phone process starts and (before its fix) uploads its whole local list, stamp-1000 copy included.
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Pay electricity bill", 1000), 1000);
        Assert.False(CloudDone(cloud, "1"));

        var result = await pc.Cycle();

        Assert.Equal(1, result.Uploaded);
        Assert.Equal(2000, cloud.Get("items", "1")!.UpdatedAt);   // the cloud (and so the phone) has the newer copy again
        Assert.True(CloudDone(cloud, "1"));
        Assert.True(pc.Item(1).Done);                              // and the PC never lost it
        Assert.Equal(CloudStatus.UpToDate, pc.Sync.Status);
    }

    [Fact]
    public async Task Live_this_pcs_own_upload_is_not_sent_twice_while_the_listener_catches_up()
    {
        var cloud = new FakeFirestore();
        var feed = new FakeFeed(cloud);
        using var pc = new FakePc(cloud, feed);
        await pc.Cycle();

        feed.Frozen = true;                                        // the listener's copy stops following the cloud
        pc.Add(new Item { Id = 7, Tab = Tab.TASKS, Title = "From the PC", CreatedAt = 3000, UpdatedAt = 3000 });
        Assert.Equal(1, (await pc.Cycle()).Uploaded);

        // The listener still shows the cloud WITHOUT record 7. The PC must not upload it again (that write
        // would be refused: the document exists now) and must not treat it as missing either.
        var behind = await pc.Cycle();
        Assert.Equal(0, behind.Uploaded);
        Assert.Equal(0, behind.Conflicts);
        Assert.Equal(1, cloud.Calls.Count(c => c.StartsWith("WRITE items/7")));

        feed.Frozen = false;                                       // caught up
        Assert.Equal(0, (await pc.Cycle()).Uploaded);

        // A later, OLDER copy from a phone is not hidden by the PC's memory of its own upload.
        cloud.PhoneSet("items", "7", FakePc.PhoneTask(7, "Stale phone copy", 2500), 2500);
        Assert.Equal(1, (await pc.Cycle()).Uploaded);
        Assert.Equal(3000, cloud.Get("items", "7")!.UpdatedAt);
        Assert.Equal("From the PC", pc.Item(7).Title);
    }

    [Fact]
    public async Task Live_listener_wakes_the_loop_so_a_phone_change_arrives_within_seconds()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Call the bank", 1000), 1000);
        var feed = new FakeFeed(cloud);
        // The idle pause is a minute: only the listener's wake-up can explain a change arriving quickly.
        using var pc = new FakePc(cloud, feed, idle: TimeSpan.FromMinutes(1));
        pc.Sync.SetEnabled(true);
        Assert.True(await Until(() => pc.Find(1)?.Title == "Call the bank"));
        Assert.True(feed.Starts >= 1);

        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Call the bank tomorrow", 1500), 1500);
        feed.Push();                                               // the server pushes the change to the listener
        Assert.True(await Until(() => pc.Find(1)?.Title == "Call the bank tomorrow"));

        pc.Sync.SetEnabled(false);
        Assert.True(feed.Stops >= 1);
        Assert.Equal(CloudStatus.Paused, pc.Sync.Status);
    }

    // ───────────────────────── without the live listener (fallback) ─────────────────────────

    [Fact]
    public async Task Fallback_the_full_re_read_really_happens_while_the_app_keeps_running()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);
        using var pc = new FakePc(cloud, feed: null, fallbackFullRead: TimeSpan.FromMilliseconds(400));
        Assert.True((await pc.Cycle()).FullRead);                  // first connection reads everything

        pc.Add(new Item { Id = 2, Tab = Tab.TASKS, Title = "PC task", CreatedAt = 5000, UpdatedAt = 5000 });
        await pc.Cycle();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk AND bread", 4000), 4000);   // below the 5000 mark

        // The quick "changed after the mark" query cannot see it (that part of 2.16.0's behaviour is by design)…
        cloud.ClearCalls();
        var quick = await pc.Cycle();
        if (!quick.FullRead) Assert.Equal("Buy milk", pc.Item(1).Title);

        // …but cycles that keep running must NOT push the full re-read away for ever (2.16.0 reset its clock on
        // every cycle, so it never came). Keep cycling like the app does; the full read has to turn up.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        bool sawFull = quick.FullRead;
        int cycles = 0;
        while (!sawFull && DateTime.UtcNow < deadline)
        {
            await Task.Delay(60);
            sawFull = (await pc.Cycle()).FullRead;
            cycles++;
        }

        Assert.True(sawFull, $"no full re-read in {cycles} cycles");
        Assert.Equal("Buy milk AND bread", pc.Item(1).Title);
        Assert.Contains(cloud.Calls, c => c == "FULL items");
    }

    [Fact]
    public async Task Fallback_between_full_reads_the_quick_query_is_used_and_new_phone_changes_arrive()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);
        using var pc = new FakePc(cloud);                          // no listener; full re-read every 10 minutes
        await pc.Cycle();
        cloud.ClearCalls();

        cloud.PhoneSet("items", "3", FakePc.PhoneTask(3, "New on the phone", 7000), 7000);
        var result = await pc.Cycle();

        Assert.False(result.FullRead);
        Assert.Equal("New on the phone", pc.Item(3).Title);
        Assert.Contains(cloud.Calls, c => c == "QUERY items updatedAt>1000");
        Assert.DoesNotContain(cloud.Calls, c => c.StartsWith("FULL"));
    }

    [Fact]
    public async Task Fallback_sync_now_re_reads_everything_and_re_sends_the_newer_copy()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Pay electricity bill", 1000), 1000);
        using var pc = new FakePc(cloud);
        await pc.Cycle();
        pc.Edit(1, i => i with { Done = true, DoneAt = 2000, UpdatedAt = 2000 });
        await pc.Cycle();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Pay electricity bill", 1000), 1000);   // the phone's start-up overwrite

        // A timer cycle's quick query cannot see the older copy…
        Assert.Equal(0, (await pc.Cycle()).Uploaded);
        Assert.False(CloudDone(cloud, "1"));

        // …"Sync now" (and every periodic full re-read) does, and the newer copy goes up again.
        await pc.Sync.SyncNowAsync();

        Assert.True(CloudDone(cloud, "1"));
        Assert.Equal(2000, cloud.Get("items", "1")!.UpdatedAt);
    }

    [Fact]
    public async Task Fallback_a_write_that_lost_a_race_is_not_forced_and_settles_on_the_next_cycle()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Dentist", 1000), 1000);
        cloud.PhoneSet("items", "2", FakePc.PhoneTask(2, "Other", 5000), 5000);      // the mark is 5000
        using var pc = new FakePc(cloud);
        await pc.Cycle();

        pc.Edit(1, i => i with { Title = "Dentist 4 pm", UpdatedAt = 6000 });          // edited on the PC…
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Dentist 3 pm", 4000), 4000); // …and on the phone, unseen by the quick query

        var first = await pc.Cycle();
        Assert.Equal(1, first.Conflicts);                          // the precondition stopped a blind overwrite
        Assert.Equal(0, first.Uploaded);
        Assert.Equal(4000, cloud.Get("items", "1")!.UpdatedAt);
        Assert.Equal(CloudStatus.UpToDate, pc.Sync.Status);        // a lost race is not an error

        var second = await pc.Cycle();                             // reads everything again, then decides by the stamps
        Assert.True(second.FullRead);
        Assert.Equal(1, second.Uploaded);
        Assert.Equal(6000, cloud.Get("items", "1")!.UpdatedAt);
        Assert.Equal("Dentist 4 pm", pc.Item(1).Title);
    }

    // ───────────────────────── uploads ─────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_record_the_cloud_refuses_does_not_hold_the_others_back(bool live)
    {
        var cloud = new FakeFirestore();
        using var pc = new FakePc(cloud, live ? new FakeFeed(cloud) : null);
        await pc.Cycle();
        for (int id = 1; id <= 3; id++)
            pc.Add(new Item { Id = id, Tab = Tab.TASKS, Title = "Task " + id, CreatedAt = 100, UpdatedAt = 1000 + id });
        cloud.Refuse["items/2"] = (403, "PERMISSION_DENIED");

        var result = await pc.Cycle();

        Assert.Equal(2, result.Uploaded);
        Assert.Equal(1, result.Failed);
        Assert.NotNull(cloud.Get("items", "1"));
        Assert.Null(cloud.Get("items", "2"));
        Assert.NotNull(cloud.Get("items", "3"));                   // 2.16.0 stopped at record 2 and never reached 3
        Assert.Equal(CloudStatus.Error, pc.Sync.Status);
        Assert.Contains("1 record could not be uploaded", pc.Sync.LastError);
        Assert.Contains("PERMISSION_DENIED", pc.Sync.LastError);

        cloud.Refuse.Clear();
        var retry = await pc.Cycle();
        Assert.Equal(1, retry.Uploaded);
        Assert.NotNull(cloud.Get("items", "2"));
        Assert.Equal(CloudStatus.UpToDate, pc.Sync.Status);
        Assert.Null(pc.Sync.LastError);
    }

    [Fact]
    public async Task When_everything_is_refused_the_cycle_stops_asking_after_three()
    {
        var cloud = new FakeFirestore();
        using var pc = new FakePc(cloud);
        await pc.Cycle();
        for (int id = 1; id <= 8; id++)
        {
            pc.Add(new Item { Id = id, Tab = Tab.TASKS, Title = "Task " + id, CreatedAt = 100, UpdatedAt = 1000 + id });
            cloud.Refuse["items/" + id] = (403, "PERMISSION_DENIED");
        }
        cloud.ClearCalls();

        var result = await pc.Cycle();

        Assert.Equal(3, result.Failed);
        Assert.Equal(3, cloud.Calls.Count(c => c.StartsWith("WRITE")));
        Assert.Contains("3 records could not be uploaded", pc.Sync.LastError);
    }

    [Fact]
    public async Task An_unreadable_cloud_record_is_left_alone_the_rest_still_syncs_and_the_gap_is_reported()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", "this is not json", 1000);
        cloud.PhoneSet("items", "2", "[1,2,3]", 1000, schemaVer: 3);             // not an object, from an "older writer"
        cloud.PhoneSet("items", "3", FakePc.PhoneTask(3, "Readable", 1000), 1000);
        using var pc = new FakePc(cloud, new FakeFeed(cloud));
        pc.Add(new Item { Id = 2, Tab = Tab.TASKS, Title = "Local 2", CreatedAt = 100, UpdatedAt = 500 });
        pc.Add(new Item { Id = 4, Tab = Tab.TASKS, Title = "New here", CreatedAt = 100, UpdatedAt = 1500 });

        // The readable record arrives, the new local one goes up, and the cycle still says sync is incomplete
        // (as it has since 2.19): the two unreadable documents stay on the server untouched.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => pc.Cycle());

        Assert.Contains("2 cloud record(s) could not be read", ex.Message);
        Assert.Equal("Readable", pc.Item(3).Title);
        Assert.Null(pc.Find(1));
        Assert.Equal("this is not json", cloud.Get("items", "1")!.Json);          // preserved on the server
        Assert.Equal("[1,2,3]", cloud.Get("items", "2")!.Json);                   // the older local copy (500) is not sent over it (1000)
        Assert.NotNull(cloud.Get("items", "4"));
        Assert.Equal(CloudStatus.Error, pc.Sync.Status);
        Assert.Contains("could not be read", pc.Sync.LastError);
    }

    // ───────────────────────── the listener's connection state ─────────────────────────

    [Fact]
    public async Task When_the_listener_drops_the_engine_falls_back_and_returns_when_it_is_live_again()
    {
        var cloud = new FakeFirestore();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy milk", 1000), 1000);
        var feed = new FakeFeed(cloud);
        using var pc = new FakePc(cloud, feed);
        var live = await pc.Cycle();
        Assert.True(live.Live);
        Assert.True(pc.Sync.Live);
        Assert.Empty(cloud.Calls);                                 // live: no REST reads at all

        feed.Drop();
        Assert.False(pc.Sync.Live);
        Assert.Equal("No connection to Firestore.", pc.Sync.LiveError);
        cloud.PhoneSet("items", "5", FakePc.PhoneTask(5, "While the listener was down", 9000), 9000);
        var fallback = await pc.Cycle();
        Assert.False(fallback.Live);
        Assert.Equal("While the listener was down", pc.Item(5).Title);
        Assert.Contains(cloud.Calls, c => c.StartsWith("QUERY items"));

        feed.GoLive();
        cloud.ClearCalls();
        cloud.PhoneSet("items", "1", FakePc.PhoneTask(1, "Buy oat milk", 1200), 1200);
        Assert.True((await pc.Cycle()).Live);
        Assert.Equal("Buy oat milk", pc.Item(1).Title);
        Assert.Empty(cloud.Calls);
    }

    [Fact]
    public async Task Buy_lists_in_the_settings_document_still_merge_both_ways()
    {
        var cloud = new FakeFirestore();
        var phoneSettings = new JsonObject
        {
            ["theme"] = "DARK",                                    // a phone-only setting Windows must carry through
            ["settingsUpdatedAt"] = 1000,
            ["shopLists"] = new JsonArray(new JsonObject { ["id"] = 11, ["name"] = "Groceries", ["createdAt"] = 900, ["updatedAt"] = 900 }),
        };
        cloud.PhoneSet("settings", "app", phoneSettings.ToJsonString(), 1000);
        using var pc = new FakePc(cloud, new FakeFeed(cloud));
        await pc.Cycle();
        Assert.Contains(pc.Data.Settings.ShopLists, l => l.Name == "Groceries");
        Assert.DoesNotContain(cloud.Calls, c => c.StartsWith("WRITE settings"));   // nothing newer here: no upload

        pc.Data.Settings = pc.Data.Settings with
        {
            ShopLists = pc.Data.Settings.ShopLists.Append(new ShopList { Id = 22, Name = "Party", CreatedAt = 2000, UpdatedAt = 2000 }).ToList(),
        };
        await pc.Cycle();

        var saved = JsonNode.Parse(cloud.Get("settings", "app")!.Json)!;
        Assert.Equal("DARK", saved["theme"]!.GetValue<string>());
        Assert.Equal(2, saved["shopLists"]!.AsArray().Count);
        Assert.True(cloud.Get("settings", "app")!.UpdatedAt > 1000);
        Assert.Equal(0, (await pc.Cycle()).Uploaded);              // and it is not sent again
    }

    private static async Task<bool> Until(Func<bool> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }
}

/// <summary>The small pure rules the engine and the listener rely on.</summary>
public class CloudWireRulesTests
{
    [Theory]
    [InlineData("2026-11-09T08:00:00Z", "2026-11-09T08:00:00Z", 0)]
    [InlineData("2026-11-09T08:00:00.123456Z", "2026-11-09T08:00:00.123456000Z", 0)]   // REST's 6 digits = the listener's 9
    [InlineData("2026-11-09T08:00:00.1Z", "2026-11-09T08:00:00.100000Z", 0)]
    [InlineData("2026-11-09T08:00:00.123456Z", "2026-11-09T08:00:00.123457Z", -1)]
    [InlineData("2026-11-09T08:00:01Z", "2026-11-09T08:00:00.999999Z", 1)]
    [InlineData("2026-11-09T08:00:00.9Z", "2026-11-09T08:00:00.10Z", 1)]                // fractions are not compared as text
    [InlineData(null, "2026-11-09T08:00:00Z", -1)]
    [InlineData("2026-11-09T08:00:00Z", null, 1)]
    [InlineData(null, null, 0)]
    public void Commit_times_are_ordered_whatever_their_precision(string? a, string? b, int expected) =>
        Assert.Equal(expected, Math.Sign(CloudWire.CompareUpdateTime(a, b)));

    [Fact]
    public void A_protobuf_time_is_written_like_the_rest_api_writes_it()
    {
        Assert.Equal("2023-11-14T22:13:20Z", CloudWire.FormatUpdateTime(1_700_000_000, 0));
        Assert.Equal("2023-11-14T22:13:20.123456000Z", CloudWire.FormatUpdateTime(1_700_000_000, 123_456_000));
        Assert.Equal(0, CloudWire.CompareUpdateTime("2023-11-14T22:13:20.123456Z", CloudWire.FormatUpdateTime(1_700_000_000, 123_456_000)));
    }

    [Fact]
    public void An_edit_always_outranks_the_version_it_was_made_from()
    {
        Assert.Equal(5000, CloudWire.NextStamp(now: 5000, previous: 1000));     // normally: the clock
        Assert.Equal(9001, CloudWire.NextStamp(now: 5000, previous: 9000));     // the other device's clock was ahead
        Assert.Equal(5001, CloudWire.NextStamp(now: 5000, previous: 5000));     // two edits in the same millisecond
        Assert.Equal(5000, CloudWire.NextStamp(now: 5000, previous: 0));        // a new record
        Assert.Equal(long.MaxValue, CloudWire.NextStamp(5000, long.MaxValue));  // never overflows
    }

    [Fact]
    public void Only_a_failed_precondition_counts_as_a_lost_race()
    {
        Assert.True(new FirestoreRequestException(400, "Bad Request", "FAILED_PRECONDITION").IsConflict);
        Assert.True(new FirestoreRequestException(409, "Conflict", "ALREADY_EXISTS").IsConflict);
        Assert.True(new FirestoreRequestException(409, "Conflict", null).IsConflict);
        Assert.False(new FirestoreRequestException(400, "Bad Request", "INVALID_ARGUMENT").IsConflict);
        Assert.False(new FirestoreRequestException(403, "Forbidden", "PERMISSION_DENIED").IsConflict);
        Assert.False(new FirestoreRequestException(400, "Bad Request", null).IsConflict);
        Assert.Contains("403 (PERMISSION_DENIED)", new FirestoreRequestException(403, "Forbidden", "PERMISSION_DENIED").Message);
        Assert.Contains("503 (Service Unavailable)", new FirestoreRequestException(503, "Service Unavailable", null).Message);
    }

    [Fact]
    public void Only_googles_status_word_is_taken_from_an_error_body()
    {
        Assert.Equal("FAILED_PRECONDITION", FirestoreTransport.StatusWord("""{"error":{"code":400,"message":"the stored version…","status":"FAILED_PRECONDITION"}}"""));
        Assert.Null(FirestoreTransport.StatusWord("""{"error":{"status":"<script>alert(1)</script>"}}"""));
        Assert.Null(FirestoreTransport.StatusWord("<html>502 Bad Gateway</html>"));
        Assert.Null(FirestoreTransport.StatusWord(""));
        Assert.Null(FirestoreTransport.StatusWord(null));
    }

    [Fact]
    public async Task A_write_goes_to_commit_with_its_precondition_in_the_body()
    {
        var config = new FirebaseConfig { ProjectId = "test-project", ApiKey = "public-test-key" };
        var dir = Path.Combine(Path.GetTempPath(), "remindly-commit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var auth = new FirebaseAuth(config, dir);
            auth.UseTestSession("android-uid", "test@example.com");
            var calls = new List<(string Method, string Uri, string? Authorization, JsonNode Body)>();
            using var http = new HttpClient(new Recorder(async request =>
            {
                calls.Add((request.Method.Method, Uri.UnescapeDataString(request.RequestUri!.ToString()), request.Headers.Authorization?.ToString(),
                    JsonNode.Parse(await request.Content!.ReadAsStringAsync())!));
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(calls.Count == 1
                        ? """{"writeResults":[{"updateTime":"2026-11-09T08:00:01.500000Z"}],"commitTime":"2026-11-09T08:00:01.500000Z"}"""
                        : """{"commitTime":"2026-11-09T08:00:02Z"}"""),
                };
            }));
            using var transport = new FirestoreTransport(config, auth, http, "http://127.0.0.1:8080/v1/");

            // An existing document: "still at the commit time this PC read".
            var read = new CloudDocument("42", """{"id":42}""", 120, 71, "2026-11-09T08:00:00.123456000Z");
            var saved = await transport.CommitAsync("items", new CloudDocument("42", """{"id":42,"done":true}""", 130, 71), read, CancellationToken.None);

            Assert.Equal("POST", calls[0].Method);
            Assert.Equal("http://127.0.0.1:8080/v1/projects/test-project/databases/(default)/documents:commit", calls[0].Uri);
            Assert.Equal("Bearer owner", calls[0].Authorization);
            var write = calls[0].Body["writes"]![0]!;
            Assert.Equal("projects/test-project/databases/(default)/documents/users/android-uid/items/42", write["update"]!["name"]!.GetValue<string>());
            Assert.Equal("""{"id":42,"done":true}""", write["update"]!["fields"]!["json"]!["stringValue"]!.GetValue<string>());
            Assert.Equal("130", write["update"]!["fields"]!["updatedAt"]!["integerValue"]!.GetValue<string>());
            Assert.Equal("71", write["update"]!["fields"]!["schemaVer"]!["integerValue"]!.GetValue<string>());
            Assert.Equal("2026-11-09T08:00:00.123456000Z", write["currentDocument"]!["updateTime"]!.GetValue<string>());
            Assert.Null(write["currentDocument"]!["exists"]);
            Assert.Equal("2026-11-09T08:00:01.500000Z", saved.UpdateTime);   // the next precondition
            Assert.Equal(130, saved.UpdatedAt);

            // A new document: "must not exist yet".
            var created = await transport.CommitAsync("calls", new CloudDocument("7", "{}", 5, 71), null, CancellationToken.None);
            var second = calls[1].Body["writes"]![0]!;
            Assert.False(second["currentDocument"]!["exists"]!.GetValue<bool>());
            Assert.Null(second["currentDocument"]!["updateTime"]);
            Assert.EndsWith("/users/android-uid/calls/7", second["update"]!["name"]!.GetValue<string>());
            Assert.Equal("2026-11-09T08:00:02Z", created.UpdateTime);        // no writeResults: the commit time stands in
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }

    private sealed class Recorder(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }

    [Fact]
    public void A_listener_document_name_splits_into_collection_and_id()
    {
        Assert.Equal(("items", "42"), FirestoreLiveFeed.SplitName("projects/p/databases/(default)/documents/users/uid/items/42"));
        Assert.Equal(("settings", "app"), FirestoreLiveFeed.SplitName("projects/p/databases/(default)/documents/users/uid/settings/app"));
        Assert.Null(FirestoreLiveFeed.SplitName("projects/p/databases/(default)/documents/shares/abc").Collection);
        Assert.Null(FirestoreLiveFeed.SplitName("projects/p/databases/(default)/documents/users/uid/blocked/x/y/z").Collection);
    }
}
