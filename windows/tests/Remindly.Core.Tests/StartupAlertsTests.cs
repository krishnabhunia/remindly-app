using Remindly.Core;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>Settings → Reminder popups (approved design SP1): the Windows start-up round and the popup layouts.</summary>
public class StartupAlertsTests
{
    private const long Now = 1764822600000;

    [Fact]
    public void Defaults_are_summary_card_one_minute_three_popups_layout_B_and_popups_on()
    {
        var s = new AppSettings();
        Assert.True(s.StartupPopups);
        Assert.Equal(StartupAlerts.Summary, s.StartupPopupMode);
        Assert.Equal(1, s.StartupDelayMinutes);
        Assert.Equal(3, s.StartupMaxPopups);
        Assert.Equal(PopupLayouts.Split, s.PopupLayout);
    }

    [Fact]
    public void Old_data_without_the_new_keys_gets_the_defaults()
    {
        var d = Json.Deserialize("{\"version\":2,\"settings\":{\"design\":\"BOARD\"}}")!;
        var healed = DataStore.Heal(d, Now).Settings;
        Assert.True(healed.StartupPopups);
        Assert.Equal(StartupAlerts.Summary, healed.StartupPopupMode);
        Assert.Equal(1, healed.StartupDelayMinutes);
        Assert.Equal(3, healed.StartupMaxPopups);
        Assert.Equal(PopupLayouts.Split, healed.PopupLayout);
    }

    [Fact]
    public void Unknown_values_are_healed_to_the_defaults()
    {
        var d = new RemindlyData { Settings = new AppSettings { StartupPopupMode = "loud", StartupDelayMinutes = 7, StartupMaxPopups = 40, PopupLayout = "x" } };
        var s = DataStore.Heal(d, Now).Settings;
        Assert.Equal(StartupAlerts.Summary, s.StartupPopupMode);
        Assert.Equal(1, s.StartupDelayMinutes);
        Assert.Equal(3, s.StartupMaxPopups);
        Assert.Equal(PopupLayouts.Split, s.PopupLayout);
        Assert.Equal(StartupAlerts.Each, StartupAlerts.NormalizeMode(" each "));
        Assert.Equal(PopupLayouts.Row, PopupLayouts.Normalize("row"));
    }

    [Fact]
    public void Settings_survive_a_save_and_are_never_taken_from_an_import()
    {
        var mine = new AppSettings { StartupPopups = false, StartupPopupMode = StartupAlerts.TrayOnly, StartupDelayMinutes = 5, StartupMaxPopups = 1, PopupLayout = PopupLayouts.Row };
        var current = DataStore.Heal(new RemindlyData { Settings = mine }, Now);
        var reread = Json.Deserialize(Json.Serialize(current))!.Settings;
        Assert.False(reread.StartupPopups);
        Assert.Equal(StartupAlerts.TrayOnly, reread.StartupPopupMode);
        Assert.Equal(5, reread.StartupDelayMinutes);
        Assert.Equal(1, reread.StartupMaxPopups);
        Assert.Equal(PopupLayouts.Row, reread.PopupLayout);

        var incoming = DataStore.Heal(new RemindlyData { Settings = new AppSettings() }, Now);
        DataStore.MergeInto(current, incoming, Now);
        Assert.False(current.Settings.StartupPopups);
        Assert.Equal(StartupAlerts.TrayOnly, current.Settings.StartupPopupMode);
        Assert.Equal(PopupLayouts.Row, current.Settings.PopupLayout);
    }

    [Theory]
    [InlineData(StartupAlerts.Each, 3, 2, 2, 0)]      // fits: every reminder its own popup
    [InlineData(StartupAlerts.Each, 3, 3, 3, 0)]
    [InlineData(StartupAlerts.Each, 3, 7, 2, 5)]      // over the limit: 2 popups + a card for the other 5 (3 windows)
    [InlineData(StartupAlerts.Each, 1, 4, 0, 4)]      // limit 1: one card for all
    [InlineData(StartupAlerts.Each, 5, 5, 5, 0)]
    [InlineData(StartupAlerts.Summary, 3, 3, 0, 3)]   // one card for all
    [InlineData(StartupAlerts.Summary, 3, 1, 1, 0)]   // a card for one reminder would just be a popup
    public void Plan_splits_popups_and_summary(string mode, int max, int due, int popups, int summarized)
    {
        var p = StartupAlerts.PlanStartup(true, mode, max, due);
        Assert.Equal(popups, p.Popups);
        Assert.Equal(summarized, p.Summarized);
        Assert.False(p.TrayNote);
        int windows = p.Popups + (p.Summarized > 0 ? 1 : 0);
        if (mode == StartupAlerts.Each) Assert.True(windows <= max);
    }

    [Fact]
    public void Tray_only_and_popups_off_show_no_window()
    {
        Assert.Equal(new StartupAlerts.Plan(0, 0, true), StartupAlerts.PlanStartup(true, StartupAlerts.TrayOnly, 3, 4));
        Assert.Equal(new StartupAlerts.Plan(0, 0, true), StartupAlerts.PlanStartup(false, StartupAlerts.Each, 3, 4));
        Assert.Equal(new StartupAlerts.Plan(0, 0, false), StartupAlerts.PlanStartup(false, StartupAlerts.Each, 3, 0));
    }

    [Fact]
    public void Release_time_follows_the_wait_after_sign_in()
    {
        Assert.Equal(Now, StartupAlerts.ReleaseAt(Now, 0));
        Assert.Equal(Now + 120_000, StartupAlerts.ReleaseAt(Now, 2));
        Assert.Equal(Now + 60_000, StartupAlerts.ReleaseAt(Now, 9));   // unknown → default 1 minute
        Assert.Equal("Right away", StartupAlerts.DelayLabel(0));
        Assert.Equal("5 minutes", StartupAlerts.DelayLabel(5));
        Assert.Equal("1 reminder due", StartupAlerts.DueCountText(1));
        Assert.Equal("3 reminders due", StartupAlerts.DueCountText(3));
    }

    [Fact]
    public void Only_reminders_due_by_the_start_are_the_backlog()
    {
        DueAlert A(long at, string key) => new(AlertKind.ITEM, 1, at, "t", "b", key, false);
        var (backlog, later) = StartupAlerts.SplitBacklog(new[] { A(Now - 3_600_000, "old"), A(Now, "edge"), A(Now + 120_000, "new") }, Now);
        Assert.Equal(new[] { "old", "edge" }, backlog.Select(a => a.Key));
        Assert.Equal(new[] { "new" }, later.Select(a => a.Key));
    }

    [Fact]
    public void A_reminder_almost_a_day_old_at_the_start_stays_in_the_backlog_through_the_wait()
    {
        var due = Now - Reminders.CatchUpWindowMs + 60_000;   // 23 h 59 min before the start
        var data = DataStore.Heal(new RemindlyData
        {
            Items = { new Item { Id = 77, Tab = Tab.TASKS, Title = "Old", DueAt = due, DueHasTime = true, CreatedAt = 1, UpdatedAt = 1 } },
        }, Now);
        var fired = new HashSet<string>();
        Assert.Empty(Reminders.Due(data, Now + 5 * 60_000, fired));            // after a 5-minute wait it is past the window
        Assert.Single(Reminders.Due(data, Now, fired));                         // as of the start it is still due
        data.Items[0] = data.Items[0] with { Done = true };
        Assert.Empty(Reminders.Due(data, Now, fired));                          // done meanwhile: it drops out
    }

    [Fact]
    public void Windows_start_launch_of_another_profile_says_so()
    {
        Assert.Equal("--profile work --startup --tray", Profiles.StartArguments("work", tray: true, windowsStart: true));
        Assert.DoesNotContain("--startup", Profiles.StartArguments("work", tray: true));
    }
}
