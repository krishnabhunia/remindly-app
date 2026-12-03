using System.Net;
using System.Text.Json.Nodes;
using Remindly.Core;
using Remindly.Core.Sync;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>
/// Login check (design D2, issue #32): the decision table, the account link, the set-aside copy and the gate
/// that keeps one Google ID's records out of another ID's cloud area.
/// </summary>
[Collection("storage")]
public class LoginCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "remindly-login-" + Guid.NewGuid().ToString("N"));
    private readonly string _prevRoot = AppPaths.DataRoot;

    public LoginCheckTests() => AppPaths.DataRoot = _dir;

    public void Dispose()
    {
        AppPaths.DataRoot = _prevRoot;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Item Todo(long id, string title = "Pay rent", long stamp = 5) =>
        new() { Id = id, Tab = Tab.TASKS, Title = title, CreatedAt = 1, UpdatedAt = stamp };

    private static RemindlyData WithOneTask() => new() { Items = { Todo(1) } };

    // ───────────────────────── the nine cells of the table ─────────────────────────

    [Theory]
    [InlineData(DeviceData.Empty, CloudArea.Empty, LoginOutcome.StartFresh)]                  // A
    [InlineData(DeviceData.Unlinked, CloudArea.Empty, LoginOutcome.AskCopyOrBlank)]           // B
    [InlineData(DeviceData.Empty, CloudArea.HasData, LoginOutcome.Download)]                  // C
    [InlineData(DeviceData.Unlinked, CloudArea.HasData, LoginOutcome.AskMergeOrCloudOnly)]    // D
    [InlineData(DeviceData.SameAccount, CloudArea.Empty, LoginOutcome.NormalSync)]            // E
    [InlineData(DeviceData.SameAccount, CloudArea.HasData, LoginOutcome.NormalSync)]          // E
    [InlineData(DeviceData.OtherAccount, CloudArea.Empty, LoginOutcome.StopOtherAccount)]     // F
    [InlineData(DeviceData.OtherAccount, CloudArea.HasData, LoginOutcome.StopOtherAccount)]   // F
    [InlineData(DeviceData.Empty, CloudArea.Unknown, LoginOutcome.CheckFailed)]               // G
    [InlineData(DeviceData.Unlinked, CloudArea.Unknown, LoginOutcome.CheckFailed)]            // G
    public void Every_cell_of_the_table_has_its_outcome(DeviceData device, CloudArea cloud, LoginOutcome expected) =>
        Assert.Equal(expected, LoginCheck.Decide(device, cloud));

    [Fact]
    public void A_linked_pc_is_decided_without_reading_the_cloud()
    {
        Assert.False(LoginCheck.NeedsCloudCheck(DeviceData.SameAccount));
        Assert.False(LoginCheck.NeedsCloudCheck(DeviceData.OtherAccount));
        Assert.True(LoginCheck.NeedsCloudCheck(DeviceData.Empty));
        Assert.True(LoginCheck.NeedsCloudCheck(DeviceData.Unlinked));
        // The cloud was never read for these, so "Unknown" must not turn them into a failed check.
        Assert.Equal(LoginOutcome.NormalSync, LoginCheck.Decide(DeviceData.SameAccount, CloudArea.Unknown));
        Assert.Equal(LoginOutcome.StopOtherAccount, LoginCheck.Decide(DeviceData.OtherAccount, CloudArea.Unknown));
    }

    [Fact]
    public void Whose_data_is_on_the_pc()
    {
        Assert.Equal(DeviceData.Empty, LoginCheck.Classify(DataStore.Heal(new RemindlyData(), 1), null, "uid-a"));
        Assert.Equal(DeviceData.Unlinked, LoginCheck.Classify(WithOneTask(), null, "uid-a"));
        Assert.Equal(DeviceData.Unlinked, LoginCheck.Classify(WithOneTask(), "", "uid-a"));
        Assert.Equal(DeviceData.SameAccount, LoginCheck.Classify(WithOneTask(), "uid-a", "uid-a"));
        Assert.Equal(DeviceData.OtherAccount, LoginCheck.Classify(WithOneTask(), "uid-a", "uid-b"));
        // A linked PC stays linked even after every record was removed: the next ID must still be asked.
        Assert.Equal(DeviceData.OtherAccount, LoginCheck.Classify(new RemindlyData(), "uid-a", "uid-b"));
    }

    [Fact]
    public void Any_record_counts_as_data_so_nothing_is_uploaded_by_assumption()
    {
        Assert.False(LoginCheck.HasData(DataStore.Heal(new RemindlyData(), 1)));
        Assert.True(LoginCheck.HasData(new RemindlyData { Items = { Todo(1) with { DeletedAt = 9 } } }));   // a tombstone
        Assert.True(LoginCheck.HasData(new RemindlyData { Calls = new() { new CallReminder { Id = 2, Number = "1" } } }));
        Assert.True(LoginCheck.HasData(new RemindlyData { Shops = { new Shop { Id = 3, Name = "Market" } } }));
        Assert.True(LoginCheck.HasData(new RemindlyData { Settings = new AppSettings { TaskLists = new() { new TaskList { Id = 4, Name = "Home" } } } }));
        Assert.True(LoginCheck.HasData(new RemindlyData { Settings = new AppSettings { ShopLists = new() { T.List(5, "Groceries") } } }));
    }

    [Fact]
    public void Only_case_B_has_no_preselected_choice()
    {
        Assert.Null(LoginCheck.Preselected(LoginOutcome.AskCopyOrBlank));
        Assert.Equal(LoginChoice.BackupAndMerge, LoginCheck.Preselected(LoginOutcome.AskMergeOrCloudOnly));      // decision 12a
        Assert.Equal(LoginChoice.SetAsideThenLink, LoginCheck.Preselected(LoginOutcome.StopOtherAccount));       // decision 11a
        Assert.Equal(LoginChoice.LinkOnly, LoginCheck.Preselected(LoginOutcome.StartFresh));
        Assert.Equal(LoginChoice.LinkOnly, LoginCheck.Preselected(LoginOutcome.Download));
        Assert.Null(LoginCheck.Preselected(LoginOutcome.CheckFailed));
        Assert.Null(LoginCheck.Preselected(LoginOutcome.NormalSync));
    }

    [Fact]
    public void A_failed_check_and_a_normal_sync_offer_no_data_choice()
    {
        Assert.Empty(LoginCheck.Allowed(LoginOutcome.CheckFailed));
        Assert.Empty(LoginCheck.Allowed(LoginOutcome.NormalSync));
        Assert.Equal(new[] { LoginChoice.LinkOnly }, LoginCheck.Allowed(LoginOutcome.StartFresh));
        Assert.Equal(new[] { LoginChoice.LinkOnly }, LoginCheck.Allowed(LoginOutcome.Download));
        foreach (var asked in new[] { LoginOutcome.AskCopyOrBlank, LoginOutcome.AskMergeOrCloudOnly, LoginOutcome.StopOtherAccount })
        {
            Assert.Contains(LoginChoice.BackupAndMerge, LoginCheck.Allowed(asked));
            Assert.Contains(LoginChoice.SetAsideThenLink, LoginCheck.Allowed(asked));
            Assert.DoesNotContain(LoginChoice.LinkOnly, LoginCheck.Allowed(asked));
        }
    }

    [Theory]
    [InlineData("uid-a", "uid-a", true)]
    [InlineData("uid-a", "uid-b", false)]
    [InlineData(null, "uid-a", false)]
    [InlineData("", "uid-a", false)]
    [InlineData("uid-a", null, false)]
    [InlineData("uid-a", "UID-A", false)]
    public void Upload_needs_a_link_to_exactly_the_signed_in_id(string? linked, string? signedIn, bool expected) =>
        Assert.Equal(expected, LoginCheck.MayUpload(linked, signedIn));

    // ───────────────────────── upgrade ─────────────────────────

    [Fact]
    public void A_pc_that_was_already_syncing_is_linked_once_without_a_question()
    {
        var syncing = new AppSettings { CloudSyncSetupComplete = true };
        Assert.Equal("uid-a", LoginCheck.UpgradeLink(syncing, "uid-a"));
        Assert.Equal("uid-a", LoginCheck.UpgradeLink(syncing with { CloudSyncEnabled = false }, "uid-a"));   // paused still counts
        Assert.Null(LoginCheck.UpgradeLink(syncing, null));                                                   // signed out: asked at the next sign-in
        Assert.Null(LoginCheck.UpgradeLink(new AppSettings(), "uid-a"));                                      // never set up
        Assert.Null(LoginCheck.UpgradeLink(syncing with { CloudLinkChecked = true }, "uid-b"));               // only once per PC
        Assert.Null(LoginCheck.UpgradeLink(syncing with { CloudLinkedUid = "uid-a" }, "uid-b"));              // never re-links
    }

    [Fact]
    public void The_link_is_off_by_default_and_survives_a_save()
    {
        var s = new AppSettings();
        Assert.Null(s.CloudLinkedUid);
        Assert.Null(s.CloudLinkedEmail);
        Assert.False(s.CloudLinkChecked);
        var data = new RemindlyData { Settings = s with { CloudLinkedUid = "uid-a", CloudLinkedEmail = "first.id@gmail.com", CloudLinkChecked = true } };
        var back = Json.Deserialize(Json.Serialize(data))!;
        Assert.Equal("uid-a", back.Settings.CloudLinkedUid);
        Assert.Equal("first.id@gmail.com", back.Settings.CloudLinkedEmail);
        Assert.True(back.Settings.CloudLinkChecked);
    }

    [Fact]
    public void Importing_a_backup_or_cloud_data_never_changes_whose_pc_this_is()
    {
        var mine = new RemindlyData { Settings = new AppSettings { CloudLinkedUid = "uid-a", CloudLinkedEmail = "first.id@gmail.com", CloudLinkChecked = true } };
        var theirs = new RemindlyData
        {
            Items = { Todo(7) },
            Settings = new AppSettings { CloudLinkedUid = "uid-b", CloudLinkedEmail = "second.id@gmail.com" },
        };
        DataStore.MergeInto(mine, theirs, 10);
        Assert.Single(mine.Items);
        Assert.Equal("uid-a", mine.Settings.CloudLinkedUid);
        Assert.Equal("first.id@gmail.com", mine.Settings.CloudLinkedEmail);
    }

    // ───────────────────────── set aside ─────────────────────────

    [Fact]
    public void Set_aside_file_names_are_file_safe_and_recognisable()
    {
        var name = LoginCheck.SetAsideFileName("First.ID@Gmail.com", new DateTime(2026, 12, 1, 9, 5, 7));
        Assert.Equal("set-aside-first.id_gmail.com-20261201-090507.json", name);
        Assert.True(LoginCheck.IsSetAsideFile(Path.Combine("x", name)));
        Assert.Equal("set-aside-no-account-20261201-090507.json", LoginCheck.SetAsideFileName(null, new DateTime(2026, 12, 1, 9, 5, 7)));
        var odd = LoginCheck.SetAsideFileName("a/b\\c:d*e?@x.y", new DateTime(2026, 1, 2, 3, 4, 5));
        Assert.Equal(-1, odd.IndexOfAny(Path.GetInvalidFileNameChars()));
        Assert.DoesNotContain("@", odd);
        Assert.False(LoginCheck.IsSetAsideFile("remindly-data-2026-12-01.json"));
    }

    [Fact]
    public void Clearing_removes_every_record_and_the_link_but_keeps_this_pcs_own_preferences()
    {
        var data = new RemindlyData
        {
            Items = { Todo(1) },
            Calls = new() { new CallReminder { Id = 2, Number = "1" } },
            Places = { new GeoPlace { Id = 3, Name = "Home" } },
            Shops = { new Shop { Id = 4, Name = "Market" } },
            Products = { new Product { Id = 5, Name = "Milk" } },
            Cities = { new City { Id = 6, Name = "Pune" } },
            Chains = { new Chain { Id = 7, Name = "Chain" } },
            FiredKeys = { "k" },
            Settings = new AppSettings
            {
                TaskLists = new() { new TaskList { Id = 8, Name = "Home" } },
                ShopLists = new() { T.List(9, "Groceries") },
                ShopDefaultListId = 9,
                CloudLinkedUid = "uid-a",
                CloudLinkedEmail = "first.id@gmail.com",
                CloudLinkChecked = true,
                CloudSyncSetupComplete = true,
                Design = "COMMAND",
                UpdateBeta = true,
                StartWithWindows = true,
                DeviceTag = 77,
            },
        };
        var cleared = LoginCheck.Cleared(data);
        Assert.False(LoginCheck.HasData(cleared));
        Assert.Empty(cleared.FiredKeys);
        Assert.Null(cleared.Settings.ShopDefaultListId);
        Assert.Null(cleared.Settings.CloudLinkedUid);
        Assert.Null(cleared.Settings.CloudLinkedEmail);
        Assert.True(cleared.Settings.CloudLinkChecked);
        Assert.Equal("COMMAND", cleared.Settings.Design);
        Assert.True(cleared.Settings.UpdateBeta);
        Assert.True(cleared.Settings.StartWithWindows);
        Assert.Equal(77, cleared.Settings.DeviceTag);
        // The original is untouched: clearing works on a copy until the set-aside file is safely written.
        Assert.Single(data.Items);
        Assert.Equal(DeviceData.Empty, LoginCheck.Classify(DataStore.Heal(cleared, 1), cleared.Settings.CloudLinkedUid, "uid-b"));
    }

    [Fact]
    public void A_set_aside_copy_holds_everything_and_is_never_rotated_or_used_as_the_newest_backup()
    {
        var data = new RemindlyData { Items = { Todo(1), Todo(2, "Call the electrician") }, Calls = new() { new CallReminder { Id = 3, Number = "1" } } };
        var path = DataStore.WriteSetAside(data, "first.id@gmail.com", new DateTime(2026, 12, 1, 9, 5, 7));
        Assert.True(File.Exists(path));
        Assert.StartsWith(AppPaths.BackupDir, path);
        var back = DataStore.Parse(File.ReadAllText(path))!;
        Assert.Equal(2, back.Items.Count);
        Assert.Single(back.Calls!);

        // A second set-aside in the same second gets its own file.
        var second = DataStore.WriteSetAside(data, "first.id@gmail.com", new DateTime(2026, 12, 1, 9, 5, 7));
        Assert.NotEqual(path, second);
        Assert.Equal(2, DataStore.SetAsideFiles().Count);

        // Nine daily saves rotate the daily copies down to seven; the set-aside copies stay.
        for (int day = 1; day <= 9; day++)
            File.WriteAllText(Path.Combine(AppPaths.BackupDir, $"remindly-data-2026-11-{day:00}.json"), Json.Serialize(new RemindlyData()));
        DataStore.Save(new RemindlyData());
        DataStore.Save(new RemindlyData());
        Assert.True(Directory.GetFiles(AppPaths.BackupDir, "remindly-data-*.json").Length <= 7);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(second));

        // A damaged data file falls back to a daily copy, never to another account's set-aside data.
        File.WriteAllText(AppPaths.DataFile, "{ not json");
        Assert.Empty(DataStore.Load().Items);
    }

    [Fact]
    public void Email_addresses_are_shortened_for_the_log()
    {
        Assert.Equal("f…d@gmail.com", LoginCheck.ShortEmail("first.id@gmail.com"));
        Assert.Equal("a…@x.org", LoginCheck.ShortEmail("ab@x.org"));
        Assert.Equal("(no e-mail)", LoginCheck.ShortEmail(null));
        Assert.DoesNotContain("first.id", LoginCheck.ShortEmail("first.id@gmail.com"));
    }

    // ───────────────────────── the gate, in the reporter's terms ─────────────────────────

    private sealed class CountingServer : HttpMessageHandler
    {
        public int Writes, Reads;
        public bool SettingsExist, ItemExists, Fail;
        public readonly List<string> Urls = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!Fail && request.Method == HttpMethod.Post && path.EndsWith(":commit"))
            {
                // documents:commit carries the document's name in the body; the log keeps it visible as "WRITE <name>".
                var name = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!["writes"]![0]!["update"]!["name"]!.GetValue<string>();
                lock (Urls) Urls.Add("WRITE " + name);
                Interlocked.Increment(ref Writes);
                return Json200("{}");
            }
            lock (Urls) Urls.Add(request.Method.Method + " " + request.RequestUri);
            if (Fail) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Interlocked.Increment(ref Reads);
            if (path.EndsWith("/settings/app"))
                return SettingsExist
                    ? Json200("""{"name":"projects/p/databases/(default)/documents/users/u/settings/app","updateTime":"2026-12-01T00:00:00Z","fields":{"json":{"stringValue":"{}"},"updatedAt":{"integerValue":"1"},"schemaVer":{"integerValue":"71"}}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post) return Json200("[]");
            if (ItemExists && path.EndsWith("/items"))
                return Json200("""{"documents":[{"name":"projects/p/databases/(default)/documents/users/u/items/42","updateTime":"2026-12-01T00:00:00Z","fields":{"json":{"stringValue":"{\"id\":42}"},"updatedAt":{"integerValue":"9"},"schemaVer":{"integerValue":"71"}}}]}""");
            return Json200("{}");
        }

        private static HttpResponseMessage Json200(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    }

    private sealed record Rig(FirebaseAuth Auth, CountingServer Server, FirestoreTransport Transport, HttpClient Http) : IDisposable
    {
        public void Dispose() { Transport.Dispose(); Http.Dispose(); Server.Dispose(); }
    }

    private Rig SignedInAs(string uid, string email)
    {
        var config = new FirebaseConfig { ProjectId = "test-project", ApiKey = "test-only" };
        var auth = new FirebaseAuth(config, Path.Combine(_dir, "secure-" + Guid.NewGuid().ToString("N")));
        auth.UseTestSession(uid, email);
        var server = new CountingServer();
        var http = new HttpClient(server);
        return new Rig(auth, server, new FirestoreTransport(config, auth, http, "http://127.0.0.1:8080/v1/"), http);
    }

    private static DesktopCloudSync Engine(Rig rig, RemindlyData data, Func<string?>? linkedUid) =>
        new(rig.Transport, rig.Auth,
            () => Json.Deserialize(Json.Serialize(data))!,
            incoming => DataStore.MergeInto(data, incoming, 20),
            () => DateTimeOffset.FromUnixTimeMilliseconds(1800000000000L),
            linkedUid);

    [Fact]
    public async Task After_a_second_id_signs_in_none_of_the_first_ids_records_reach_its_cloud_area()
    {
        using var rig = SignedInAs("uid-second", "second.id@gmail.com");
        var data = WithOneTask();                                   // belongs to the first ID
        using var sync = Engine(rig, data, () => "uid-first");

        sync.SetEnabled(true);                                      // what sign-in and "turn sync on" do
        Assert.False(sync.Enabled);
        Assert.Equal(CloudStatus.Paused, sync.Status);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncNowAsync());   // "Sync now"
        Assert.Equal(LoginCheck.NotLinkedMessage, refused.Message);
        await Task.Delay(150);
        Assert.Equal(0, rig.Server.Writes);
        Assert.Equal(0, rig.Server.Reads);
        Assert.Single(data.Items);                                  // and the PC's own data is untouched
    }

    [Fact]
    public async Task An_unlinked_pc_uploads_nothing_until_the_account_is_checked()
    {
        using var rig = SignedInAs("uid-new", "new.id@gmail.com");
        var data = WithOneTask();
        string? link = null;
        using var sync = Engine(rig, data, () => link);

        sync.SetEnabled(true);
        Assert.False(sync.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncNowAsync());
        Assert.Equal(0, rig.Server.Writes);

        // The person chose "Copy this PC's data into this account": the PC is linked, and only now it uploads.
        link = "uid-new";
        sync.SetEnabled(true);
        Assert.True(sync.Enabled);
        await sync.SyncNowAsync();
        Assert.Equal(1, rig.Server.Writes);
        sync.SetEnabled(false);
    }

    /// <summary>
    /// Negative control, recorded in the suite: with the gate switched off (the engine as it was before 2.22)
    /// the very same sign-in uploads the first ID's record into the second ID's cloud area.
    /// </summary>
    [Fact]
    public async Task Negative_control_without_the_gate_the_same_sign_in_uploads_the_first_ids_record()
    {
        using var rig = SignedInAs("uid-second", "second.id@gmail.com");
        var data = WithOneTask();
        using var sync = Engine(rig, data, linkedUid: null);
        sync.SetEnabled(true);
        await sync.SyncNowAsync();
        Assert.Equal(1, rig.Server.Writes);
        Assert.Contains(rig.Server.Urls, u => u.StartsWith("WRITE") && u.Contains("/users/uid-second/items/1"));
        sync.SetEnabled(false);
    }

    [Fact]
    public async Task A_link_that_changes_while_a_cycle_runs_stops_before_the_upload()
    {
        using var rig = SignedInAs("uid-a", "first.id@gmail.com");
        var data = WithOneTask();
        string? link = "uid-a";
        int snapshots = 0;
        using var sync = new DesktopCloudSync(rig.Transport, rig.Auth,
            () => { snapshots++; link = "uid-other"; return Json.Deserialize(Json.Serialize(data))!; },   // the link changes mid-cycle
            incoming => DataStore.MergeInto(data, incoming, 20),
            () => DateTimeOffset.FromUnixTimeMilliseconds(1800000000000L),
            () => link);
        sync.SetEnabled(true);
        try { await sync.SyncNowAsync(); } catch (OperationCanceledException) { } catch (InvalidOperationException) { }
        await Task.Delay(150);
        Assert.True(snapshots >= 1);
        Assert.Equal(0, rig.Server.Writes);
        sync.SetEnabled(false);
    }

    // ───────────────────────── is the cloud area empty? ─────────────────────────

    [Fact]
    public async Task A_new_account_has_no_settings_document_and_no_records()
    {
        using var rig = SignedInAs("uid-new", "new.id@gmail.com");
        Assert.Equal(CloudArea.Empty, await rig.Transport.ProbeCloudAreaAsync(CancellationToken.None));
        Assert.Equal(0, rig.Server.Writes);
        Assert.Equal(1 + FirestoreTransport.SyncedCollections.Length, rig.Server.Reads);
        Assert.All(rig.Server.Urls, u => Assert.StartsWith("GET ", u));
        Assert.All(rig.Server.Urls, u => Assert.Contains("/users/uid-new/", u));
        Assert.Contains(rig.Server.Urls, u => u.Contains("/items?pageSize=1"));
    }

    [Fact]
    public async Task An_account_with_settings_or_with_any_record_is_an_existing_account()
    {
        using (var rig = SignedInAs("uid-a", "first.id@gmail.com"))
        {
            rig.Server.SettingsExist = true;
            Assert.Equal(CloudArea.HasData, await rig.Transport.ProbeCloudAreaAsync(CancellationToken.None));
        }
        using (var rig = SignedInAs("uid-a", "first.id@gmail.com"))
        {
            rig.Server.ItemExists = true;                           // signed in once on a phone that never wrote settings
            Assert.Equal(CloudArea.HasData, await rig.Transport.ProbeCloudAreaAsync(CancellationToken.None));
            Assert.Equal(0, rig.Server.Writes);
        }
    }

    [Fact]
    public async Task A_cloud_area_that_cannot_be_read_is_unknown_never_empty()
    {
        using var rig = SignedInAs("uid-a", "first.id@gmail.com");
        rig.Server.Fail = true;
        Assert.Equal(CloudArea.Unknown, await rig.Transport.ProbeCloudAreaAsync(CancellationToken.None));
        Assert.Equal(LoginOutcome.CheckFailed, LoginCheck.Decide(DeviceData.Unlinked, CloudArea.Unknown));
        Assert.Equal(0, rig.Server.Writes);
    }
}
