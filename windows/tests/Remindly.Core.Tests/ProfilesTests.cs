using Remindly.Core;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>D3 — Windows profiles: the list, the cap, the one-Google-ID rule, locks, folders, start with Windows, reopen after an update.</summary>
public class ProfileRulesTests
{
    private static List<Profile> Three() => Profiles.Normalize(new[]
    {
        new Profile { Id = "default", Name = "Personal", Uid = "u1", Email = "first.id@gmail.com" },
        new Profile { Id = "work", Name = "Work", Uid = "u2", Email = "second.id@gmail.com", StartWithWindows = true },
        new Profile { Id = "home", Name = "Home" },
    });

    // ---- the list ----

    [Fact]
    public void NoList_IsOneProfileCalledDefault()
    {
        var list = Profiles.Normalize(null);
        var only = Assert.Single(list);
        Assert.Equal("default", only.Id);
        Assert.Equal("Default", only.Name);
        Assert.Equal(Profiles.Palette[0], only.Colour);
    }

    /// <summary>D1 (2.24.0): the first profile is an ordinary profile — the order is kept, and once removed it stays removed.</summary>
    [Fact]
    public void FirstProfile_KeepsItsPlace_AndIsNotMadeAgainOnceRemoved()
    {
        var list = Profiles.Normalize(new[] { new Profile { Id = "work", Name = "Work" }, new Profile { Id = "default", Name = "Personal" } });
        Assert.Equal(new[] { "work", "default" }, list.Select(p => p.Id));
        var withoutFirst = Profiles.Normalize(new[] { new Profile { Id = "work", Name = "Work" } });
        Assert.Equal(new[] { "work" }, withoutFirst.Select(p => p.Id));
        Assert.True(withoutFirst[0].IsDefault);
    }

    [Fact]
    public void EmptyList_BecomesOneProfileInTheBaseFolder()
    {
        var list = Profiles.Normalize(Array.Empty<Profile>());
        var only = Assert.Single(list);
        Assert.Equal("default", only.Id);
        Assert.True(only.IsDefault);
    }

    // ---- the default profile (D1, 2.24.0) ----

    [Fact]
    public void ListFromBeforeDefaults_MakesTheFirstProfileTheDefault()
    {
        // 2.23 and 2.24 wrote no IsDefault: their plain start always opened "default", so that stays the default.
        var list = Profiles.Normalize(new[] { new Profile { Id = "work" }, new Profile { Id = "default" } });
        Assert.Equal("default", Profiles.DefaultOf(list).Id);
        Assert.Single(list, p => p.IsDefault);
    }

    [Fact]
    public void ExactlyOneDefault_TheFirstMarkedWins()
    {
        var list = Profiles.Normalize(new[]
        {
            new Profile { Id = "default" }, new Profile { Id = "work", IsDefault = true }, new Profile { Id = "home", IsDefault = true },
        });
        Assert.Equal(new[] { "work" }, list.Where(p => p.IsDefault).Select(p => p.Id));
    }

    [Fact]
    public void SetDefault_MovesTheMark()
    {
        var r = Profiles.SetDefault(Three(), "home");
        Assert.True(r.Ok);
        Assert.Equal("home", Profiles.DefaultOf(r.List).Id);
        Assert.Single(r.List, p => p.IsDefault);
        Assert.Equal(new[] { "default", "work", "home" }, r.List.Select(p => p.Id));      // the order does not change
        Assert.False(Profiles.SetDefault(Three(), "nobody").Ok);
    }

    [Fact]
    public void DefaultSurvivesTheFile()
    {
        var list = Profiles.SetDefault(Three(), "work").List;
        var json = System.Text.Json.JsonSerializer.Serialize(new ProfileFile { Profiles = list }, Json.Options);
        var back = Profiles.Normalize(System.Text.Json.JsonSerializer.Deserialize<ProfileFile>(json, Json.Options)!.Profiles);
        Assert.Equal("work", Profiles.DefaultOf(back).Id);
    }

    [Fact]
    public void BadAndRepeatedIds_AreDropped()
    {
        var list = Profiles.Normalize(new Profile?[]
        {
            new() { Id = "work" }, new() { Id = "WORK" }, new() { Id = "_removed" }, new() { Id = "..\\up" }, new() { Id = "" }, null,
            new() { Id = "a b" }, new() { Id = "-lead" }, new() { Id = "ok-1" },
        });
        Assert.Equal(new[] { "work", "ok-1" }, list.Select(p => p.Id));
    }

    [Fact]
    public void List_IsCutToFive()
    {
        var many = Enumerable.Range(1, 9).Select(i => new Profile { Id = "p" + i, Name = "P" + i });
        var list = Profiles.Normalize(many);
        Assert.Equal(5, list.Count);
        Assert.Equal("p1", list[0].Id);
        Assert.Equal("p5", list[4].Id);
    }

    [Fact]
    public void RepeatedNamesAndColours_AreMadeDistinct()
    {
        var list = Profiles.Normalize(new[]
        {
            new Profile { Id = "default", Name = "Work", Colour = "#2563eb" },
            new Profile { Id = "b", Name = "work", Colour = "nonsense" },
            new Profile { Id = "c", Name = "  " },
        });
        Assert.Equal(new[] { "Work", "work 2", "C" }, list.Select(p => p.Name));
        Assert.Equal("#2563EB", list[0].Colour);
        Assert.Equal(3, list.Select(p => p.Colour).Distinct().Count());
        Assert.All(list, p => Assert.Contains(p.Colour, Profiles.Palette));
    }

    [Fact]
    public void Normalize_DoesNotChangeTheListItWasGiven()
    {
        var given = new Profile { Id = "WORK", Name = "  Work  " };
        Profiles.Normalize(new[] { given });
        Assert.Equal("WORK", given.Id);
        Assert.Equal("  Work  ", given.Name);
    }

    // ---- adding, the cap ----

    [Fact]
    public void Add_GivesAFolderSafeIdAndTheNextColour()
    {
        var r = Profiles.Add(Profiles.Normalize(null), "Work stuff!", null, startWithWindows: false, now: 42);
        Assert.True(r.Ok);
        Assert.Equal("work-stuff", r.Profile!.Id);
        Assert.Equal("Work stuff!", r.Profile.Name);
        Assert.Equal(Profiles.Palette[1], r.Profile.Colour);
        Assert.False(r.Profile.StartWithWindows);
        Assert.Equal(42, r.Profile.CreatedAt);
        Assert.Equal(2, r.List.Count);
    }

    [Fact]
    public void Add_SixthProfile_IsRefused()
    {
        var list = Profiles.Normalize(null);
        for (var i = 1; i <= 4; i++) list = Profiles.Add(list, "P" + i, null, false, 1).List;
        Assert.Equal(5, list.Count);
        Assert.False(Profiles.CanAdd(list));
        var sixth = Profiles.Add(list, "One more", null, false, 1);
        Assert.False(sixth.Ok);
        Assert.Contains("5 of 5", sixth.Error);
        Assert.Equal(5, sixth.List.Count);
        // Negative control: with one removed the same add goes through, so the refusal above is the cap and nothing else.
        var room = Profiles.Remove(list, "p4").List;
        Assert.True(Profiles.Add(room, "One more", null, false, 1).Ok);
    }

    [Fact]
    public void Add_RefusesAnEmptyOrRepeatedName()
    {
        var list = Three();
        Assert.False(Profiles.Add(list, "   ", null, false, 1).Ok);
        var again = Profiles.Add(list, "WORK", null, false, 1);
        Assert.False(again.Ok);
        Assert.Contains("already called", again.Error);
        Assert.True(Profiles.Add(list, "Work 2", null, false, 1).Ok);
    }

    [Theory]
    [InlineData("Default", "profile")]
    [InlineData("!!!", "profile")]
    [InlineData("Ünïcode Näme", "n-code-n-me")]
    [InlineData("A very long profile name indeed", "a-very-long-profile")]
    public void NewId_IsAlwaysAValidFolderName(string name, string expected)
    {
        var id = Profiles.NewId(name, Array.Empty<string>());
        Assert.True(Profiles.IsValidId(id), id);
        Assert.NotEqual("default", id);
        Assert.Equal(expected, id);
    }

    /// <summary>Review finding (PR #35): a profile named after a Windows device ("CON", "COM1") got a folder that cannot exist.</summary>
    [Theory]
    [InlineData("CON", "profile-con")]
    [InlineData("aux", "profile-aux")]
    [InlineData("Nul", "profile-nul")]
    [InlineData("PRN", "profile-prn")]
    [InlineData("COM1", "profile-com1")]
    [InlineData("lpt9", "profile-lpt9")]
    public void NewId_NeverUsesAWindowsDeviceName(string name, string expected)
    {
        var r = Profiles.Add(Profiles.Normalize(null), name, null, false, 1);
        Assert.True(r.Ok);
        Assert.Equal(expected, r.Profile!.Id);
        Assert.Equal(name, r.Profile.Name);            // the name on screen is still what was typed
        Assert.False(Profiles.IsReservedFolderName(r.Profile.Id));
        Assert.True(Profiles.IsValidId(r.Profile.Id));
    }

    [Fact]
    public void DeviceNames_AreNotValidIds_ButOrdinaryNamesThatLookAlikeAre()
    {
        foreach (var bad in new[] { "con", "prn", "aux", "nul", "com1", "com9", "lpt1" }) Assert.False(Profiles.IsValidId(bad), bad);
        // Negative control: these are ordinary folder names and stay as typed.
        foreach (var fine in new[] { "console", "com", "com10", "comx", "lpt", "null", "work" })
        {
            Assert.True(Profiles.IsValidId(fine), fine);
            Assert.Equal(fine, Profiles.NewId(fine, Array.Empty<string>()));
        }
        // A hand-edited list naming a device is dropped instead of leaving a profile that can never open.
        Assert.Equal(new[] { "work" }, Profiles.Normalize(new[] { new Profile { Id = "con" }, new Profile { Id = "work" } }).Select(p => p.Id));
    }

    [Fact]
    public void NewId_AvoidsIdsInTheListAndFoldersLeftOnDisk()
    {
        Assert.Equal("work-2", Profiles.NewId("Work", new[] { "work" }));
        Assert.Equal("work-3", Profiles.NewId("Work", new[] { "work", "WORK-2" }));
        var r = Profiles.Add(Profiles.Normalize(null), "Work", null, false, 1, foldersOnDisk: new[] { "work" });
        Assert.Equal("work-2", r.Profile!.Id);
    }

    // ---- rename, colour, start, remove ----

    [Fact]
    public void Rename_ChangesTheNameNotTheId()
    {
        var r = Profiles.Rename(Three(), "work", "Office");
        Assert.True(r.Ok);
        Assert.Equal("work", r.Profile!.Id);
        Assert.Equal("Office", Profiles.Find(r.List, "work")!.Name);
        Assert.False(Profiles.Rename(Three(), "work", "home").Ok);
        Assert.True(Profiles.Rename(Three(), "work", "WORK").Ok);
        Assert.False(Profiles.Rename(Three(), "gone", "X").Ok);
    }

    [Fact]
    public void Colour_AndStartWithWindows_AreSetPerProfile()
    {
        var list = Profiles.SetColour(Three(), "home", "#be123c").List;
        Assert.Equal("#BE123C", Profiles.Find(list, "home")!.Colour);
        Assert.False(Profiles.SetColour(list, "home", "red").Ok);
        list = Profiles.SetStartWithWindows(list, "home", true).List;
        Assert.True(Profiles.Find(list, "home")!.StartWithWindows);
        Assert.False(Profiles.Find(list, "default")!.StartWithWindows);
    }

    [Fact]
    public void Remove_TakesAnyProfile_TheFirstOneToo()
    {
        var first = Profiles.Remove(Three(), "default");
        Assert.True(first.Ok);
        Assert.Equal(new[] { "work", "home" }, first.List.Select(p => p.Id));
        var other = Profiles.Remove(Three(), "work");
        Assert.True(other.Ok);
        Assert.Equal(new[] { "default", "home" }, other.List.Select(p => p.Id));
        Assert.False(Profiles.Remove(Three(), "nobody").Ok);
    }

    [Fact]
    public void RemovingTheDefault_MakesTheChosenProfileTheDefault()
    {
        var chosen = Profiles.Remove(Three(), "default", newDefault: "home");
        Assert.Equal("home", Profiles.DefaultOf(chosen.List).Id);
        Assert.Single(chosen.List, p => p.IsDefault);
        // Nothing chosen (or a choice that is gone): the first other profile.
        Assert.Equal("work", Profiles.DefaultOf(Profiles.Remove(Three(), "default").List).Id);
        Assert.Equal("work", Profiles.DefaultOf(Profiles.Remove(Three(), "default", newDefault: "nobody").List).Id);
        // Negative control: removing a profile that is not the default never moves the default, whatever is asked.
        Assert.Equal("default", Profiles.DefaultOf(Profiles.Remove(Three(), "work", newDefault: "home").List).Id);
    }

    [Fact]
    public void NextDefault_IsOnlyForTheDefault()
    {
        Assert.Equal("work", Profiles.NextDefault(Three(), "default")!.Id);
        Assert.Equal("home", Profiles.NextDefault(Three(), "default", "home")!.Id);
        Assert.Null(Profiles.NextDefault(Three(), "work"));
        Assert.Null(Profiles.NextDefault(Profiles.Normalize(null), "default"));      // the last one: nothing to move to
    }

    [Fact]
    public void RemovingTheLastProfile_LeavesOneNewEmptyProfile()
    {
        var onlyWork = Profiles.Normalize(new[] { new Profile { Id = "work", Name = "Work", Uid = "u2", Email = "second.id@gmail.com" } });
        var r = Profiles.Remove(onlyWork, "work", now: 99);
        Assert.True(r.Ok);
        var fresh = Assert.Single(r.List);
        Assert.Equal("default", fresh.Id);                 // the base folder, which holds no profile's data any more
        Assert.Equal(Profiles.FreshName, fresh.Name);
        Assert.True(fresh.IsDefault);
        Assert.Null(fresh.Email);
        Assert.Equal(99, fresh.CreatedAt);
        // The very first profile on its own, too.
        var again = Assert.Single(Profiles.Remove(Profiles.Normalize(null), "default").List);
        Assert.Equal(Profiles.FreshName, again.Name);
    }

    // ---- one Google ID, one profile ----

    [Fact]
    public void SameGoogleId_InAnotherProfile_IsFound_OpenOrClosed()
    {
        var owner = Profiles.OwnerOf(Three(), "u2", "second.id@gmail.com", exceptId: "home");
        Assert.Equal("work", owner!.Id);
        // The profile's own ID is not "another profile".
        Assert.Null(Profiles.OwnerOf(Three(), "u2", "second.id@gmail.com", exceptId: "work"));
        // Negative control: an ID nobody holds is free.
        Assert.Null(Profiles.OwnerOf(Three(), "u9", "third.id@gmail.com", exceptId: "home"));
        Assert.Null(Profiles.OwnerOf(Three(), null, null, exceptId: "home"));
    }

    [Fact]
    public void SameGoogleId_IsFoundByEmailWhenTheAccountIdWasNeverRecorded()
    {
        var list = Profiles.Normalize(new[] { new Profile { Id = "default" }, new Profile { Id = "work", Email = "Second.ID@gmail.com" } });
        Assert.Equal("work", Profiles.OwnerOf(list, "u2", "second.id@GMAIL.com", "default")!.Id);
    }

    [Fact]
    public void SignOut_FreesTheIdForAnotherProfile()
    {
        var list = Profiles.SetAccount(Three(), "work", null, null).List;
        Assert.Null(Profiles.Find(list, "work")!.Uid);
        Assert.Null(Profiles.OwnerOf(list, "u2", "second.id@gmail.com", "home"));
        list = Profiles.SetAccount(list, "home", "u2", "second.id@gmail.com").List;
        Assert.Equal("home", Profiles.OwnerOf(list, "u2", null, "work")!.Id);
    }

    [Theory]
    [InlineData("third.id@gmail.com", "Third id")]
    [InlineData("work@example.com", "Work 2")]
    [InlineData("", "Profile")]
    public void NameFromEmail_IsReadableAndFree(string email, string expected) =>
        Assert.Equal(expected, Profiles.NameFromEmail(email, Three()));

    // ---- what the screen says ----

    [Fact]
    public void WindowTitle_NamesTheProfileOnlyOnceASecondOneExists()
    {
        var one = Profiles.Normalize(null);
        Assert.Equal("Remindly 2.23.0", Profiles.WindowTitle("Remindly 2.23.0", one, "default"));
        Assert.False(Profiles.ShowsIdentity(one));
        Assert.Equal("Remindly 2.23.0 — Work", Profiles.WindowTitle("Remindly 2.23.0", Three(), "work"));
        Assert.Equal("Remindly 2.23.0 — Personal", Profiles.WindowTitle("Remindly 2.23.0", Three(), "default"));
        Assert.True(Profiles.ShowsIdentity(Three()));
    }

    [Fact]
    public void ReminderCardLine_NamesTheProfileAndItsId()
    {
        var work = Profiles.Find(Three(), "work")!;
        Assert.Equal("Work · second.id@gmail.com", Profiles.IdentityLine(work));
        Assert.Equal("Home", Profiles.IdentityLine(Profiles.Find(Three(), "home")!));
        Assert.Equal("W", Profiles.Initial("work"));
        Assert.Equal("•", Profiles.Initial("  "));
    }

    [Fact]
    public void TrayText_NamesTheProfile_AndFitsWindowsLimit()
    {
        var one = Profiles.Normalize(null);
        Assert.Equal("Remindly 2.23.0", Profiles.TrayText("Remindly 2.23.0", one, "default", null));
        Assert.Equal("Remindly 2.23.0\nNext: Today 5:00 PM", Profiles.TrayText("Remindly 2.23.0", one, "default", "Next: Today 5:00 PM"));
        Assert.Equal("Remindly 2.23.0 · Work\nNext: Today 5:00 PM", Profiles.TrayText("Remindly 2.23.0", Three(), "work", "Next: Today 5:00 PM"));
        var longText = Profiles.TrayText("Remindly 2.23.0", Three(), "work", new string('x', 200));
        Assert.Equal(63, longText.Length);
        Assert.StartsWith("Remindly 2.23.0 · Work", longText);
    }

    [Fact]
    public void Balloon_NamesItsProfileOnlyOnceASecondOneExists()
    {
        Assert.Equal("Remindly update", Profiles.BalloonTitle("Remindly update", Profiles.Normalize(null), "default"));
        Assert.Equal("Remindly update · Work", Profiles.BalloonTitle("Remindly update", Three(), "work"));
    }

    [Fact]
    public void MenuRow_SaysOpenClosedOrThisWindow()
    {
        var list = Three();
        Assert.Equal("this window", Profiles.RowStatus(list[1], "work", open: true));
        Assert.Equal("second.id@gmail.com · open", Profiles.RowStatus(list[1], "default", open: true));
        Assert.Equal("not signed in · closed", Profiles.RowStatus(list[2], "default", open: false));
        Assert.Equal("this window · default", Profiles.RowStatus(list[0], "default", open: true));
        Assert.Equal("first.id@gmail.com · closed · default", Profiles.RowStatus(list[0], "work", open: false));
        Assert.Equal("3 of 5", Profiles.CountLabel(list));
    }

    // ---- desktop shortcuts ----

    /// <summary>
    /// Review round 3 (PR #35): "Work/Home" and "Work:Home" both gave "Remindly - Work Home.lnk"; the second shortcut
    /// replaced the first, and removing either profile deleted the other's shortcut.
    /// </summary>
    [Fact]
    public void Shortcut_TwoNamesThatGiveTheSameFileName_GetDifferentFiles()
    {
        Assert.Equal("Remindly - Work.lnk", Profiles.ShortcutFileName("Work"));
        Assert.Equal(Profiles.ShortcutFileName("Work/Home"), Profiles.ShortcutFileName("Work:Home"));   // the clash the finding describes…
        Assert.Equal("Remindly - Work Home.lnk", Profiles.ShortcutFileName("Work/Home"));
        Assert.Equal("Remindly - Work Home (2).lnk", Profiles.ShortcutFileName("Work:Home", attempt: 2));   // …and the way out of it
        Assert.NotEqual(Profiles.ShortcutFileName("Work/Home", 1), Profiles.ShortcutFileName("Work:Home", 2));
        Assert.Equal("Remindly - profile.lnk", Profiles.ShortcutFileName("///"));
        Assert.Equal("Remindly - A B.lnk", Profiles.ShortcutFileName("A<>|?*\"B."));
    }

    [Fact]
    public void Shortcut_BelongsToTheProfileItStarts_NotToWhoeverSharesItsFileName()
    {
        Assert.True(Profiles.ShortcutStarts("--profile work-home", "work-home"));
        Assert.False(Profiles.ShortcutStarts("--profile work-home", "work-home-2"));     // the other profile's shortcut is not ours
        Assert.True(Profiles.ShortcutStarts("--profile work-home-2 --tray", "work-home-2"));
        Assert.True(Profiles.ShortcutStarts("--data-dir \"C:\\x\" --profile \"Work\"", "work"));
        Assert.True(Profiles.ShortcutStarts("", "default"));                             // no --profile starts the first profile
        Assert.False(Profiles.ShortcutStarts("", "work"));
        Assert.False(Profiles.ShortcutStarts("--profile work", "default"));
        // What the app writes is what it recognises.
        Assert.True(Profiles.ShortcutStarts(Profiles.StartArguments("work"), "work"));
        Assert.True(Profiles.ShortcutStarts(Profiles.StartArguments("default"), "default"));
    }

    // ---- reminder cards of several profiles ----

    [Fact]
    public void ReminderColumns_OnAWideScreen_SitSideBySide()
    {
        // 2560 wide, cards 380 with a 4 gap: every profile has a full column of its own, right to left.
        var lefts = Enumerable.Range(0, 5).Select(c => Profiles.AlertLeft(0, 2560, 380, c, 5)).ToList();
        Assert.Equal(new double[] { 2172, 1788, 1404, 1020, 636 }, lefts);
        // Three profiles on a 1920 screen: full columns too.
        Assert.Equal(new double[] { 1532, 1148, 764 }, Enumerable.Range(0, 3).Select(c => Profiles.AlertLeft(0, 1920, 380, c, 3)));
    }

    /// <summary>Review finding (PR #35): on a 1366-wide screen the fourth and fifth profile were both clamped to the left edge.</summary>
    [Fact]
    public void ReminderColumns_OnANarrowScreen_NeverShareOneSpot()
    {
        var lefts = Enumerable.Range(0, 5).Select(c => Profiles.AlertLeft(0, 1366, 380, c, 5)).ToList();
        Assert.Equal(5, lefts.Distinct().Count());
        Assert.All(lefts, l => Assert.InRange(l, 0, 1366 - 380));
        Assert.Equal(978, lefts[0]);                       // the first column is where a single profile's cards always were
        // Each column is far enough from the next for its card to stay recognisable (here 244 of 380 wide).
        for (int i = 1; i < lefts.Count; i++) Assert.True(lefts[i - 1] - lefts[i] >= 200, $"columns {i - 1} and {i} are {lefts[i - 1] - lefts[i]} apart");
        // Two profiles on the same screen still get full columns.
        Assert.Equal(594, Profiles.AlertLeft(0, 1366, 380, 1, 2));
    }

    [Fact]
    public void ReminderColumns_OneProfile_IsWhereCardsAlwaysWere()
    {
        Assert.Equal(1920 - 380 - 8, Profiles.AlertLeft(0, 1920, 380, 0, 1));
        Assert.Equal(100, Profiles.AlertLeft(100, 400, 380, 0, 1));     // a screen narrower than a card: stay on it
        Assert.Equal(100, Profiles.AlertLeft(100, 400, 380, 3, 5));
    }

    /// <summary>
    /// Review round 2 (PR #35): Work alone showed a card in column 0; Default was opened later and also took column 0.
    /// A profile's column is its place in the list, whichever profiles are open.
    /// </summary>
    [Fact]
    public void ReminderColumn_IsTheProfilesFixedPlace_NotItsPlaceAmongOpenProfiles()
    {
        var list = Three();
        Assert.Equal((0, 3), Profiles.AlertSlot(list, "default"));
        Assert.Equal((1, 3), Profiles.AlertSlot(list, "work"));
        Assert.Equal((2, 3), Profiles.AlertSlot(list, "home"));
        // Work's cards are in the same place whether it runs alone or with the others: nothing can be opened on top of them.
        var workAlone = Profiles.AlertLeft(0, 1920, 380, Profiles.AlertSlot(list, "work").Column, Profiles.AlertSlot(list, "work").Columns);
        var defaultLater = Profiles.AlertLeft(0, 1920, 380, Profiles.AlertSlot(list, "default").Column, Profiles.AlertSlot(list, "default").Columns);
        Assert.NotEqual(workAlone, defaultLater);
        // One profile on this PC: the card is where it always was.
        Assert.Equal((0, 1), Profiles.AlertSlot(Profiles.Normalize(null), "default"));
    }

    /// <summary>Review round 2 (PR #35): a setting changed during a download let go of the one update lock.</summary>
    [Fact]
    public void UpdateLock_IsKeptWhileADownloadRuns_OrAFileWaitsToInstall()
    {
        Assert.False(Profiles.MayReleaseUpdateLock(downloading: true, waitingToInstall: false));
        Assert.False(Profiles.MayReleaseUpdateLock(downloading: false, waitingToInstall: true));
        Assert.True(Profiles.MayReleaseUpdateLock(downloading: false, waitingToInstall: false));
    }

    /// <summary>Review finding (PR #35): a cancelled re-sign-in freed the profile's Google ID for another profile.</summary>
    [Fact]
    public void GoogleId_IsGivenUpOnlyWhenTheSavedSignInIsGone()
    {
        Assert.False(Profiles.ShouldReleaseAccount(hasSavedSession: true));    // signing in again, cancelled or failed: still this profile's ID
        Assert.True(Profiles.ShouldReleaseAccount(hasSavedSession: false));    // signed out
    }

    // ---- folders ----

    [Fact]
    public void FirstProfile_StaysInTheFolderRemindlyAlwaysUsed()
    {
        var root = Path.Combine("C:", "Users", "k", "AppData", "Local", "Remindly");
        Assert.Equal(root, Profiles.FolderFor(root, "default"));
        Assert.Equal(root, Profiles.FolderFor(root, null));
        Assert.Equal(Path.Combine(root, "profiles", "work"), Profiles.FolderFor(root, "work"));
        Assert.Equal(Path.Combine(root, "profiles", "_removed"), Profiles.RemovedRoot(root));
    }

    [Fact]
    public void RemovedFolder_IsKeptThirtyDays()
    {
        var removed = new DateTime(2026, 12, 2, 10, 15, 0);
        var name = Profiles.RemovedFolderName("work-2", removed);
        Assert.Equal("work-2-20261202-101500", name);
        Assert.Equal(removed, Profiles.RemovedAt(name));
        Assert.False(Profiles.RemovedExpired(name, removed.AddDays(29)));
        Assert.True(Profiles.RemovedExpired(name, removed.AddDays(31)));
        // A folder we did not name is never deleted.
        Assert.Null(Profiles.RemovedAt("something-else"));
        Assert.False(Profiles.RemovedExpired("something-else", removed.AddYears(5)));
    }

    // ---- locks ----

    [Fact]
    public void Locks_OnePerProfile_FirstProfileKeepsTheOldNames()
    {
        Assert.Equal(@"Local\Remindly.SingleInstance", Profiles.LockName("default"));
        Assert.Equal(@"Local\Remindly.SingleInstance", Profiles.LockName(null));
        Assert.Equal(@"Local\Remindly.Activate", Profiles.ActivateName("default"));
        Assert.Equal(@"Local\Remindly.Exit", Profiles.ExitName("default"));
        Assert.Equal(@"Local\Remindly.SingleInstance.work", Profiles.LockName("work"));
        Assert.Equal(@"Local\Remindly.Activate.work", Profiles.ActivateName("work"));
        Assert.Equal(@"Local\Remindly.Exit.work", Profiles.ExitName("work"));
        Assert.NotEqual(Profiles.LockName("work"), Profiles.LockName("home"));
    }

    // ---- start with Windows ----

    [Fact]
    public void Autostart_StartsEveryMarkedProfile()
    {
        var list = Profiles.SetStartWithWindows(Three(), "default", true).List;
        Assert.Equal(new[] { "default", "work" }, Profiles.AutostartIds(list));
        Assert.Equal(new[] { "work" }, Profiles.AutostartIds(Three()));
    }

    [Fact]
    public void Autostart_AnEntryFromBeforeProfiles_StartsTheFirstProfile()
    {
        var none = Profiles.Normalize(null);
        Assert.False(Profiles.AnyStartsWithWindows(none));
        Assert.Equal(new[] { "default" }, Profiles.AutostartIds(none));
    }

    [Fact]
    public void Autostart_WithNothingMarked_StartsTheDefaultProfile()
    {
        var list = Profiles.SetDefault(Profiles.Normalize(new[] { new Profile { Id = "default" }, new Profile { Id = "work" } }), "work").List;
        Assert.Equal(new[] { "work" }, Profiles.AutostartIds(list));
    }

    [Fact]
    public void NewProfile_DoesNotStartWithWindows_UnlessAsked()
    {
        Assert.False(Profiles.Add(Three(), "Side", null, false, 1).Profile!.StartWithWindows);
        Assert.True(Profiles.Add(Three(), "Side", null, true, 1).Profile!.StartWithWindows);
    }

    // ---- update: reopen the same set ----

    [Fact]
    public void AfterAnUpdate_TheSameProfilesComeBack_HiddenOnesHidden()
    {
        const long now = 1_000_000_000;
        var notes = new[]
        {
            new ReopenEntry { Id = "work", Hidden = true, At = now - 5_000 },
            new ReopenEntry { Id = "default", Hidden = false, At = now - 4_000 },
        };
        var plan = Profiles.ReopenPlan(notes, Three(), now);
        Assert.Equal(new[] { "default", "work" }, plan.Select(p => p.Id));
        Assert.False(plan[0].Hidden);
        Assert.True(plan[1].Hidden);
        // Home was closed before the update, so it stays closed.
        Assert.DoesNotContain(plan, p => p.Id == "home");
    }

    [Fact]
    public void ReopenPlan_IgnoresStaleNotesAndRemovedProfiles_NewestNoteWins()
    {
        const long now = 1_000_000_000;
        var notes = new ReopenEntry?[]
        {
            new() { Id = "work", Hidden = true, At = now - Profiles.ReopenFreshMs - 1 },
            new() { Id = "gone", Hidden = false, At = now },
            new() { Id = "home", Hidden = true, At = now - 9_000 },
            new() { Id = "home", Hidden = false, At = now - 1_000 },
            null,
        };
        var plan = Profiles.ReopenPlan(notes, Three(), now);
        var only = Assert.Single(plan);
        Assert.Equal("home", only.Id);
        Assert.False(only.Hidden);
        Assert.Empty(Profiles.ReopenPlan(null, Three(), now));
    }

    [Theory]
    [InlineData(new string[0], "")]
    [InlineData(new[] { "Personal" }, "Personal")]
    [InlineData(new[] { "Personal", "Work" }, "Personal and Work")]
    [InlineData(new[] { "Personal", "Work", "Home" }, "Personal, Work and Home")]
    public void UpdateDialog_ListsTheOpenProfiles(string[] names, string expected) =>
        Assert.Equal(expected, Profiles.JoinNames(names));

    [Fact]
    public void StartArguments_AlwaysNameTheProfile_ThePlainStartNone()
    {
        // Since 2.26 no --profile means "the default profile", so a launch of the first profile names it (review finding, PR #46).
        Assert.Equal("--profile default", Profiles.StartArguments("default"));
        Assert.Equal("--profile default --tray", Profiles.StartArguments("default", tray: true));
        Assert.Equal("", Profiles.PlainStartArguments());
        Assert.Equal("--tray --updated", Profiles.PlainStartArguments(tray: true, updated: true));
        Assert.Equal("--profile work", Profiles.StartArguments("work"));
        Assert.Equal("--profile work --tray --updated", Profiles.StartArguments("work", tray: true, updated: true));
        Assert.Equal("--profile work --cloud-setup --data-dir \"C:\\x y\"", Profiles.StartArguments("work", cloudSetup: true, baseDirOverride: "C:\\x y\\"));
    }

    [Fact]
    public void DesktopShortcut_OfTheFirstProfile_NamesItExactly()
    {
        // With no --profile a start opens whichever profile is the default, so a shortcut for "default" must say so.
        var args = Profiles.StartArguments("default");
        Assert.Equal("--profile default", args);
        Assert.True(Profiles.ShortcutStarts(args, "default"));
        Assert.False(Profiles.ShortcutStarts(args, "work"));
    }

    [Fact]
    public void HandOverArguments_NameTheProfileAndTheNewDefault()
    {
        Assert.Equal("--finish-remove home --new-default work", Profiles.FinishRemoveArguments("home", "work"));
        Assert.Equal("--finish-remove home", Profiles.FinishRemoveArguments("home", null));
        Assert.Equal("--finish-remove home", Profiles.FinishRemoveArguments("home", "..\\bad"));
        Assert.Equal("--finish-remove home --data-dir \"C:\\x\"", Profiles.FinishRemoveArguments("home", null, "C:\\x\\"));
    }

    [Theory]
    [InlineData("profiles", true)]
    [InlineData("updates", true)]
    [InlineData("profiles.json", true)]
    [InlineData("profiles.json.broken-20261203-101500", true)]
    [InlineData("profiles.lock", true)]
    [InlineData("update.lock", true)]
    [InlineData("reopen.json", true)]
    [InlineData("remindly-data.json", false)]
    [InlineData("remindly.log", false)]
    [InlineData("backups", false)]
    [InlineData("secure", false)]
    public void SharedEntriesOfTheBaseFolder_AreKnown(string name, bool shared) =>
        Assert.Equal(shared, Profiles.IsSharedRootEntry(name));
}

/// <summary>profiles.json on disk: damaged files, two writers, removed folders, reopen notes.</summary>
[Collection("storage")]
public class ProfileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "remindly-profiles-" + Guid.NewGuid().ToString("N"));
    private readonly string _prevRoot = AppPaths.DataRoot;

    public ProfileStoreTests() => AppPaths.DataRoot = _dir;

    public void Dispose()
    {
        AppPaths.DataRoot = _prevRoot;
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Paths_FirstProfileUsesTheSharedFolder_OthersTheirOwn_UpdatesStayShared()
    {
        Assert.Equal(_dir, AppPaths.BaseRoot);
        Assert.Equal(_dir, AppPaths.DataRoot);
        Assert.Equal("default", AppPaths.ProfileId);
        AppPaths.SelectProfile("work");
        Assert.Equal("work", AppPaths.ProfileId);
        Assert.Equal(_dir, AppPaths.BaseRoot);
        Assert.Equal(Path.Combine(_dir, "profiles", "work"), AppPaths.DataRoot);
        Assert.Equal(Path.Combine(_dir, "profiles", "work", "remindly-data.json"), AppPaths.DataFile);
        Assert.Equal(Path.Combine(_dir, "profiles", "work", "remindly.log"), AppPaths.LogFile);
        Assert.Equal(Path.Combine(_dir, "updates"), AppPaths.UpdatesDir);
        Assert.Equal(Path.Combine(_dir, "profiles.json"), AppPaths.ProfilesFile);
        AppPaths.SelectProfile(null);
        Assert.Equal(_dir, AppPaths.DataRoot);
    }

    [Fact]
    public void TwoProfiles_KeepSeparateData()
    {
        var d = new RemindlyData();
        d.Items.Add(new Item { Id = 1, Tab = Tab.TASKS, Title = "personal task" });
        DataStore.Save(d);
        AppPaths.SelectProfile("work");
        Assert.Empty(DataStore.Load().Items);
        var w = new RemindlyData();
        w.Items.Add(new Item { Id = 2, Tab = Tab.TASKS, Title = "work task" });
        DataStore.Save(w);
        AppPaths.SelectProfile(null);
        Assert.Equal("personal task", Assert.Single(DataStore.Load().Items).Title);
        AppPaths.SelectProfile("work");
        Assert.Equal("work task", Assert.Single(DataStore.Load().Items).Title);
    }

    /// <summary>
    /// The end state in the words of the request: with Personal and Work open, a reminder due in Work shows once,
    /// labelled Work — and Personal, which does not hold that reminder, shows nothing.
    /// </summary>
    [Fact]
    public void WithPersonalAndWorkOpen_AReminderDueInWork_ShowsOnce_LabelledWork()
    {
        ProfileStore.Update(l => Profiles.Rename(l, "default", "Personal"));
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        ProfileStore.Update(l => Profiles.SetAccount(l, "work", "u2", "second.id@gmail.com"));
        long now = T.At(2026, 12, 2, 9, 1);
        AppPaths.SelectProfile("work");
        var work = new RemindlyData();
        work.Items.Add(new Item { Id = 7, Tab = Tab.TASKS, Title = "Send the report", DueAt = T.At(2026, 12, 2, 9) });
        DataStore.Save(work);

        var shown = new List<(string Label, string Title)>();
        foreach (var profile in ProfileStore.Load())   // each open profile is its own program reading its own folder
        {
            AppPaths.SelectProfile(profile.Id);
            var fired = new HashSet<string>();
            foreach (var alert in Reminders.Due(DataStore.Load(), now, fired))
            {
                shown.Add((Profiles.IdentityLine(profile), alert.Title));
                fired.Add(alert.Key);
            }
            // The next tick of the same profile does not show it again.
            Assert.Empty(Reminders.Due(DataStore.Load(), now + 15_000, fired));
        }

        var only = Assert.Single(shown);
        Assert.Equal("Send the report", only.Title);
        Assert.Equal("Work · second.id@gmail.com", only.Label);
    }

    /// <summary>Negative control for the test above: the same reminder saved in BOTH folders does show twice — which is why one Google ID may live in one profile only.</summary>
    [Fact]
    public void NegativeControl_TheSameReminderInTwoProfiles_ShowsTwice()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        long now = T.At(2026, 12, 2, 9, 1);
        int shown = 0;
        foreach (var profile in ProfileStore.Load())
        {
            AppPaths.SelectProfile(profile.Id);
            var d = new RemindlyData();
            d.Items.Add(new Item { Id = 7, Tab = Tab.TASKS, Title = "Send the report", DueAt = T.At(2026, 12, 2, 9) });
            DataStore.Save(d);
            shown += Reminders.Due(DataStore.Load(), now, new HashSet<string>()).Count;
        }
        Assert.Equal(2, shown);
        // …and the rule that prevents it: the second profile is refused the ID the first one holds.
        var list = Profiles.SetAccount(ProfileStore.Load(), "default", "u1", "first.id@gmail.com").List;
        Assert.Equal("default", Profiles.OwnerOf(list, "u1", "first.id@gmail.com", "work")!.Id);
    }

    [Fact]
    public void NoFile_IsTheFirstProfileOnly_AndNothingIsWritten()
    {
        Assert.Equal("default", Assert.Single(ProfileStore.Load()).Id);
        Assert.False(File.Exists(AppPaths.ProfilesFile));
    }

    [Fact]
    public void Update_WritesAndReadsBack()
    {
        var r = ProfileStore.Update(l => Profiles.Add(l, "Work", "#15803D", true, 7));
        Assert.True(r.Ok);
        var list = ProfileStore.Load();
        Assert.Equal(new[] { "default", "work" }, list.Select(p => p.Id));
        Assert.Equal("#15803D", list[1].Colour);
        Assert.True(list[1].StartWithWindows);
        ProfileStore.Update(l => Profiles.SetAccount(l, "work", "u2", "second.id@gmail.com"));
        Assert.Equal("second.id@gmail.com", ProfileStore.Load()[1].Email);
    }

    [Fact]
    public void RefusedChange_LeavesTheFileAlone()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        var before = File.ReadAllText(AppPaths.ProfilesFile);
        var r = ProfileStore.Update(l => Profiles.Remove(l, "nobody"));
        Assert.False(r.Ok);
        Assert.Equal(before, File.ReadAllText(AppPaths.ProfilesFile));
    }

    [Fact]
    public void DamagedFile_IsKeptAside_AndProfilesComeBackFromTheirFolders()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "work"));
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "_removed", "old-20260101-000000"));
        File.WriteAllText(AppPaths.ProfilesFile, "{ this is not json");

        var list = ProfileStore.Load();

        Assert.Equal(new[] { "default", "work" }, list.Select(p => p.Id));
        Assert.Single(Directory.GetFiles(_dir, "profiles.json.broken-*"));
        // The damaged file itself is still there until the next change writes a good one.
        Assert.Equal("{ this is not json", File.ReadAllText(AppPaths.ProfilesFile));
        Assert.Contains("profiles.json unreadable", File.ReadAllText(AppPaths.LogFile));
    }

    [Fact]
    public void DamagedFile_NegativeControl_AGoodFileIsNotKeptAside()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        ProfileStore.Load();
        Assert.Empty(Directory.GetFiles(_dir, "profiles.json.broken-*"));
    }

    [Fact]
    public void NewProfile_NeverLandsOnAFolderLeftOnDisk()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "work"));
        File.WriteAllText(AppPaths.ProfilesFile, "{\"version\":1,\"profiles\":[{\"id\":\"default\"}]}");
        var r = ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1, ProfileStore.FolderIds()));
        Assert.Equal("work-2", r.Profile!.Id);
    }

    [Fact]
    public async Task TwoWindows_ChangingTheListAtOnce_BothChangesSurvive()
    {
        var names = new[] { "A", "B", "C", "D" };
        await Task.WhenAll(names.Select(n => Task.Run(() => ProfileStore.Update(l => Profiles.Add(l, n, null, false, 1)))));
        Assert.Equal(new[] { "a", "b", "c", "d", "default" }, ProfileStore.Load().Select(p => p.Id).OrderBy(x => x, StringComparer.Ordinal));
    }

    [Fact]
    public void RemovedProfile_FolderMovesToRemoved_AndIsDeletedAfterThirtyDays()
    {
        var work = Path.Combine(_dir, "profiles", "work");
        Directory.CreateDirectory(Path.Combine(work, "secure"));
        File.WriteAllText(Path.Combine(work, "remindly-data.json"), "{}");
        var at = new DateTime(2026, 12, 2, 10, 15, 0);

        var moved = ProfileStore.MoveToRemoved("work", at);

        Assert.Equal(Path.Combine(_dir, "profiles", "_removed", "work-20261202-101500"), moved);
        Assert.False(Directory.Exists(work));
        Assert.True(File.Exists(Path.Combine(moved!, "remindly-data.json")));
        Assert.Equal(0, ProfileStore.PurgeRemoved(at.AddDays(29)));
        Assert.True(Directory.Exists(moved));
        Assert.Equal(1, ProfileStore.PurgeRemoved(at.AddDays(31)));
        Assert.False(Directory.Exists(moved));
    }

    /// <summary>
    /// Review round 2 (PR #35): the folder was moved away and its sign-in deleted before the list was saved; when the
    /// save failed the profile stayed on the list with no data. Now the move is undone and the sign-in is untouched.
    /// </summary>
    [Fact]
    public void RemoveThatCannotBeSaved_PutsTheFolderBack_WithItsSignIn()
    {
        var work = Path.Combine(_dir, "profiles", "work");
        Directory.CreateDirectory(Path.Combine(work, "secure"));
        File.WriteAllText(Path.Combine(work, "secure", "session.bin"), "session");
        File.WriteAllText(Path.Combine(work, "remindly-data.json"), "{\"items\":[]}");
        var moved = ProfileStore.MoveToRemoved("work", new DateTime(2026, 12, 2, 10, 15, 0))!;
        Assert.False(Directory.Exists(work));
        // The profile was started meanwhile and found nothing: an empty folder is in the way.
        Directory.CreateDirectory(Path.Combine(work, "backups"));
        Directory.Delete(Path.Combine(work, "backups"));

        ProfileStore.MoveBack(moved, "work");

        Assert.False(Directory.Exists(moved));
        Assert.Equal("session", File.ReadAllText(Path.Combine(work, "secure", "session.bin")));
        Assert.True(File.Exists(Path.Combine(work, "remindly-data.json")));
    }

    [Fact]
    public void MoveBack_NeverOverwritesAFolderThatHoldsSomething()
    {
        var work = Path.Combine(_dir, "profiles", "work");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "remindly-data.json"), "old");
        var moved = ProfileStore.MoveToRemoved("work", new DateTime(2026, 12, 2, 10, 15, 0))!;
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "remindly-data.json"), "new");
        Assert.Throws<IOException>(() => ProfileStore.MoveBack(moved, "work"));
        Assert.Equal("new", File.ReadAllText(Path.Combine(work, "remindly-data.json")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(moved, "remindly-data.json")));      // and the removed copy is still there
    }

    [Fact]
    public void SavedSignIn_IsDeletedFromARemovedFolder_OnlyWhenAsked()
    {
        var work = Path.Combine(_dir, "profiles", "work");
        Directory.CreateDirectory(Path.Combine(work, "secure"));
        File.WriteAllText(Path.Combine(work, "secure", "session.bin"), "session");
        var moved = ProfileStore.MoveToRemoved("work", new DateTime(2026, 12, 2, 10, 15, 0))!;
        Assert.True(File.Exists(Path.Combine(moved, "secure", "session.bin")));       // moving alone does not sign out
        ProfileStore.DeleteSavedSignIn(moved);
        Assert.False(Directory.Exists(Path.Combine(moved, "secure")));
    }

    [Fact]
    public void RemovingTheSameNameTwice_KeepsBothFolders()
    {
        var at = new DateTime(2026, 12, 2, 10, 15, 0);
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "work"));
        var first = ProfileStore.MoveToRemoved("work", at);
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "work"));
        var second = ProfileStore.MoveToRemoved("work", at);
        Assert.NotEqual(first, second);
        Assert.True(Directory.Exists(first) && Directory.Exists(second));
    }

    [Fact]
    public void BadIds_AreNeverMoved()
    {
        Assert.Throws<ArgumentException>(() => ProfileStore.MoveToRemoved("..", DateTime.Now));
        Assert.Null(ProfileStore.MoveToRemoved("never-existed", DateTime.Now));
    }

    /// <summary>D1: the first profile's data sits in the base folder next to what every profile shares; only its own part moves.</summary>
    [Fact]
    public void FirstProfile_MovesItsOwnFilesToRemoved_AndLeavesTheSharedOnes()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        Directory.CreateDirectory(Path.Combine(_dir, "profiles", "work"));
        Directory.CreateDirectory(Path.Combine(_dir, "updates"));
        Directory.CreateDirectory(Path.Combine(_dir, "secure"));
        Directory.CreateDirectory(Path.Combine(_dir, "backups"));
        File.WriteAllText(Path.Combine(_dir, "secure", "session.bin"), "session");
        File.WriteAllText(Path.Combine(_dir, "remindly-data.json"), "{\"items\":[]}");
        File.WriteAllText(Path.Combine(_dir, "reopen.json"), "[]");
        var at = new DateTime(2026, 12, 3, 12, 0, 0);

        var moved = ProfileStore.MoveToRemoved("default", at)!;

        Assert.Equal(Path.Combine(_dir, "profiles", "_removed", "default-20261203-120000"), moved);
        Assert.True(File.Exists(Path.Combine(moved, "remindly-data.json")));
        Assert.True(File.Exists(Path.Combine(moved, "secure", "session.bin")));
        Assert.True(Directory.Exists(Path.Combine(moved, "backups")));
        Assert.False(File.Exists(Path.Combine(_dir, "remindly-data.json")));
        // Shared: untouched.
        Assert.True(File.Exists(AppPaths.ProfilesFile));
        Assert.True(Directory.Exists(Path.Combine(_dir, "profiles", "work")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "updates")));
        Assert.True(File.Exists(Path.Combine(_dir, "reopen.json")));
        Assert.False(Directory.Exists(Path.Combine(moved, "profiles")));
    }

    [Fact]
    public void FirstProfile_MoveBack_PutsEveryFileBackInTheBaseFolder()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "remindly-data.json"), "mine");
        Directory.CreateDirectory(Path.Combine(_dir, "secure"));
        var moved = ProfileStore.MoveToRemoved("default", new DateTime(2026, 12, 3, 12, 0, 0))!;
        Assert.False(File.Exists(Path.Combine(_dir, "remindly-data.json")));

        ProfileStore.MoveBack(moved, "default");

        Assert.Equal("mine", File.ReadAllText(Path.Combine(_dir, "remindly-data.json")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "secure")));
        Assert.False(Directory.Exists(moved));
    }

    [Fact]
    public void FirstProfile_WithNothingOfItsOwn_HasNothingToMove()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        Assert.Null(ProfileStore.MoveToRemoved("default", DateTime.Now));
    }

    [Fact]
    public void ListWithoutTheFirstProfile_StaysThatWayOnDisk()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        ProfileStore.Update(l => Profiles.Remove(l, "default"));
        var list = ProfileStore.Load();
        Assert.Equal(new[] { "work" }, list.Select(p => p.Id));
        Assert.Equal("work", Profiles.DefaultOf(list).Id);
        // Negative control: with no file at all the base folder's profile is still there (an install from before profiles).
        File.Delete(AppPaths.ProfilesFile);
        Assert.Contains(ProfileStore.Load(), p => p.Id == "default");
    }

    // ---- rolling back to a build from before profiles (review finding, PR #35) ----

    [Theory]
    [InlineData("2.22.0", false)]
    [InlineData("2.14.0", false)]
    [InlineData("2.22.0-beta013", false)]
    [InlineData("2.23.0", true)]
    [InlineData("2.23.0-beta001", true)]
    [InlineData("3.0.0", true)]
    public void OnlyBuildsFrom223_KnowProfiles(string version, bool expected) =>
        Assert.Equal(expected, Remindly.Core.Updates.UpdateLogic.SupportsProfiles(version));

    [Theory]
    [InlineData("2.24.0", false)]
    [InlineData("2.25.0", false)]
    [InlineData("2.26.0-beta001", true)]
    [InlineData("2.26.0", true)]
    public void OnlyBuildsFrom226_KnowAnyDefaultProfile(string version, bool expected) =>
        Assert.Equal(expected, Remindly.Core.Updates.UpdateLogic.SupportsAnyDefaultProfile(version));

    [Fact]
    public void RollbackWarning_OnlyWhenTheDefaultWouldChange()
    {
        string W(string v, bool exists, bool isDefault) => Remindly.Core.Updates.UpdateLogic.DefaultProfileWarning(v, exists, isDefault, "Work");
        Assert.Equal("", W("2.24.0", exists: true, isDefault: true));        // nothing changes for the user
        Assert.Equal("", W("2.26.0", exists: false, isDefault: false));      // that build knows defaults
        Assert.Contains("not Work", W("2.25.0", exists: true, isDefault: false));
        Assert.Contains("first profile was removed", W("2.23.0", exists: false, isDefault: false));
    }

    [Fact]
    public void RollbackFromAnotherProfile_IsAlsoSavedWhereTheOldBuildReads()
    {
        // The first profile has auto update on and its own tasks; the Work profile starts the rollback.
        var first = new RemindlyData();
        first.Items.Add(new Item { Id = 1, Tab = Tab.TASKS, Title = "personal task" });
        DataStore.Save(first);
        Assert.True(DataStore.Load().Settings.UpdateAutoCheck);
        var firstFile = AppPaths.DataFile;
        AppPaths.SelectProfile("work");

        DataStore.StageVersionChangeIn(firstFile, "2.14.0", autoCheckOff: true);

        AppPaths.SelectProfile(null);
        var after = DataStore.Load();
        Assert.False(after.Settings.UpdateAutoCheck);                         // the old build must not update itself straight back
        Assert.Equal("2.14.0", after.Settings.UpdatePendingPinnedVersion);
        Assert.Equal("personal task", Assert.Single(after.Items).Title);      // nothing else in the file changed
    }

    [Fact]
    public void RollbackStaging_KeepsAutoUpdateWhenTheOldBuildDoesNotNeedItOff_AndWorksWithoutAFile()
    {
        var file = Path.Combine(_dir, "remindly-data.json");
        Assert.False(File.Exists(file));
        DataStore.StageVersionChangeIn(file, "2.22.0", autoCheckOff: false);
        var d = Json.Deserialize(File.ReadAllText(file))!;
        Assert.True(d.Settings.UpdateAutoCheck);
        Assert.Equal("2.22.0", d.Settings.UpdatePendingPinnedVersion);
    }

    [Fact]
    public void RollbackStaging_StopsWhenTheFirstProfilesFileCannotBeRead()
    {
        Directory.CreateDirectory(_dir);
        var file = Path.Combine(_dir, "remindly-data.json");
        File.WriteAllText(file, "{ not json");
        Assert.ThrowsAny<Exception>(() => DataStore.StageVersionChangeIn(file, "2.14.0", autoCheckOff: true));
        Assert.Equal("{ not json", File.ReadAllText(file));                   // left exactly as it was
    }

    [Fact]
    public void ReopenNotes_AreReadOnce()
    {
        ProfileStore.Update(l => Profiles.Add(l, "Work", null, false, 1));
        ProfileStore.NoteReopen("default", hidden: false, now: 1000);
        ProfileStore.NoteReopen("work", hidden: false, now: 1500);
        ProfileStore.NoteReopen("work", hidden: true, now: 2000);

        var plan = ProfileStore.TakeReopen(ProfileStore.Load(), now: 3000);

        Assert.Equal(new[] { "default", "work" }, plan.Select(p => p.Id));
        Assert.True(plan[1].Hidden);
        Assert.Empty(ProfileStore.TakeReopen(ProfileStore.Load(), now: 3000));
    }

    [Fact]
    public void ReopenNotes_DamagedFile_ReopensNothing()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "reopen.json"), "not json");
        Assert.Empty(ProfileStore.TakeReopen(ProfileStore.Load(), now: 3000));
    }
}
