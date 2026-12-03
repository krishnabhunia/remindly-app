using Remindly.Core;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>
/// Sharing a task list as text (2.25, issue #38, design remindly-2.22.0.D1). The example is Krishna's own:
/// A to H with A, C, D and G done.
/// </summary>
public class TaskShareTests
{
    private static long _id = 5000;

    private static Item Task(string title, bool done = false, long created = 1, long? due = null, Priority? pri = null,
        bool personal = false, string? group = null, long? deleted = null, Tab tab = Tab.TASKS, string? topic = null) => new()
    {
        Id = ++_id, Tab = tab, Title = title, Done = done, DoneAt = done ? created : null, CreatedAt = created, UpdatedAt = created,
        DueAt = due, Priority = pri, Personal = personal, Group = group, DeletedAt = deleted, Topic = topic,
    };

    /// <summary>A to H in the order added; A, C, D and G are done.</summary>
    private static List<Item> Example() => "ABCDEFGH".Select((c, n) => Task(c.ToString(), done: "ACDG".Contains(c), created: 100 + n)).ToList();

    private static List<Item> Ordered(IEnumerable<Item> items, string sort = "DATE") =>
        TaskShare.Order(TaskShare.Shareable(items), sort, Tab.TASKS, insideTaskList: true);

    private static string Share(List<Item> ordered, TaskShareScope scope, TaskShareOpts? opts = null, IReadOnlyCollection<long>? picked = null) =>
        TaskShare.Text("My list", TaskShare.Pick(ordered, scope, picked), opts ?? new TaskShareOpts());

    [Fact]
    public void Scenario_1_full_list_is_exactly_the_example()
    {
        Assert.Equal("A - Done\nB - Active\nC - Done\nD - Done\nE - Active\nF - Active\nG - Done\nH - Active",
            Share(Ordered(Example()), TaskShareScope.All));
    }

    [Fact]
    public void Scenario_2_custom_pick_keeps_only_the_ticked_items_in_list_order()
    {
        var items = Ordered(Example());
        var picked = items.Where(i => "HGA".Contains(i.Title)).Select(i => i.Id).ToHashSet();
        Assert.Equal("A - Done\nG - Done\nH - Active", Share(items, TaskShareScope.Custom, picked: picked));
        // Negative control: nothing ticked, or no set at all, shares nothing.
        Assert.Equal("", Share(items, TaskShareScope.Custom, picked: new HashSet<long>()));
        Assert.Equal("", Share(items, TaskShareScope.Custom));
        // An id that is not in the list adds nothing.
        Assert.Equal("A - Done", Share(items, TaskShareScope.Custom, picked: new HashSet<long> { items[0].Id, -7 }));
    }

    [Fact]
    public void Scenario_3_active_only_and_scenario_4_done_only()
    {
        var items = Ordered(Example());
        Assert.Equal("B - Active\nE - Active\nF - Active\nH - Active", Share(items, TaskShareScope.Active));
        Assert.Equal("A - Done\nC - Done\nD - Done\nG - Done", Share(items, TaskShareScope.Done));
        // Negative control: the two scopes never overlap and together are the full list.
        Assert.Empty(TaskShare.Pick(items, TaskShareScope.Active).Intersect(TaskShare.Pick(items, TaskShareScope.Done)));
        Assert.Equal(items.Count, TaskShare.Pick(items, TaskShareScope.Active).Count + TaskShare.Pick(items, TaskShareScope.Done).Count);
    }

    [Fact]
    public void Scenario_5_item_names_only_drops_the_status_and_combines_with_a_scope()
    {
        var items = Ordered(Example());
        var names = new TaskShareOpts(Status: false);
        Assert.Equal("A\nB\nC\nD\nE\nF\nG\nH", Share(items, TaskShareScope.All, names));
        Assert.Equal("B\nE\nF\nH", Share(items, TaskShareScope.Active, names));
        Assert.DoesNotContain("Done", Share(items, TaskShareScope.Done, names));
    }

    [Fact]
    public void List_name_on_top_and_numbers_are_off_by_default_and_follow_the_switches()
    {
        var items = Ordered(Example());
        Assert.Equal(new TaskShareOpts(true, false, false, ":-"), new TaskShareOpts());
        Assert.Equal("My list:-\n\n1. A - Done\n2. G - Done\n3. H - Active", TaskShare.Text("  My list ",
            items.Where(i => "AGH".Contains(i.Title)).ToList(), new TaskShareOpts(Heading: true, Numbers: true)));
        Assert.Equal("1. B\n2. E\n3. F\n4. H", Share(items, TaskShareScope.Active, new TaskShareOpts(Status: false, Numbers: true)));
        Assert.Equal("My list -\n\nA - Done", TaskShare.Text("My list", items.Take(1).ToList(), new TaskShareOpts(Heading: true, Suffix: " -")));
        // A missing name writes no heading line; no rows writes nothing at all, heading included.
        Assert.Equal("A - Done", TaskShare.Text("  ", items.Take(1).ToList(), new TaskShareOpts(Heading: true)));
        Assert.Equal("", TaskShare.Text("My list", new List<Item>(), new TaskShareOpts(Heading: true, Numbers: true)));
    }

    [Fact]
    public void Options_come_from_the_settings_switches()
    {
        Assert.Equal(new TaskShareOpts(true, false, false, ":-"), TaskShare.OptsOf(new AppSettings()));
        Assert.Equal(new TaskShareOpts(false, true, true, " -"), TaskShare.OptsOf(new AppSettings
        { TaskShareStatus = false, TaskShareHeading = true, TaskShareNumbers = true, ShareHeadingSuffix = " -" }));
    }

    [Fact]
    public void Settings_switches_survive_a_save_and_default_for_older_data_files()
    {
        var saved = Json.Serialize(new RemindlyData { Settings = new AppSettings { TaskShareStatus = false, TaskShareHeading = true, TaskShareNumbers = true } });
        var back = Json.Deserialize(saved)!.Settings;
        Assert.False(back.TaskShareStatus);
        Assert.True(back.TaskShareHeading);
        Assert.True(back.TaskShareNumbers);
        // A data file written before 2.25 has none of the three: status on, the other two off.
        var old = Json.Deserialize("{\"settings\":{}}")!.Settings;
        Assert.True(old.TaskShareStatus);
        Assert.False(old.TaskShareHeading);
        Assert.False(old.TaskShareNumbers);
    }

    [Fact]
    public void Personal_and_deleted_tasks_are_left_out_and_counted()
    {
        var items = Example();
        items.Add(Task("Secret", personal: true, created: 200));
        items.Add(Task("Secret done", done: true, personal: true, created: 201));
        items.Add(Task("Binned", deleted: 9, created: 202));
        items.Add(Task("Binned secret", personal: true, deleted: 9, created: 203));
        items.Add(Task("   ", created: 204));
        var text = Share(Ordered(items), TaskShareScope.All);
        Assert.Equal("A - Done\nB - Active\nC - Done\nD - Done\nE - Active\nF - Active\nG - Done\nH - Active", text);
        Assert.Equal(2, TaskShare.Hidden(items));   // the binned Personal task is not counted: it is not in the list any more
        Assert.Equal("8 lines · 4 done · 4 active · 2 Personal tasks left out", TaskShare.Summary(Ordered(items), TaskShare.Hidden(items)));
        // Negative control: without the Personal flag the same task is shared.
        Assert.Contains("Secret - Active", Share(Ordered(items.Select(i => i with { Personal = false })), TaskShareScope.All));
    }

    [Fact]
    public void Only_the_title_and_status_are_ever_written()
    {
        var item = Task("Pay rent", due: 1_800_000_000_000, pri: Priority.URGENT, group: "Home") with
        { Notes = "account 4417", Url = "https://example.test", AlertType = "A", RepeatMode = "DAILY" };
        Assert.Equal("Pay rent - Active", Share(Ordered(new[] { item }), TaskShareScope.All));
    }

    [Fact]
    public void A_title_is_always_one_line()
    {
        Assert.Equal("Buy milk and eggs", TaskShare.Title(Task("  Buy\r\nmilk \t and   eggs \n")));
        Assert.Equal("", TaskShare.Title(Task(" \n ")));
        Assert.Equal("1. Buy milk - Done", TaskShare.Line(1, Task("Buy\nmilk", done: true), new TaskShareOpts(Numbers: true)));
    }

    [Fact]
    public void Order_keeps_done_and_active_mixed_and_follows_the_page_sort()
    {
        long day = 86_400_000;
        var late = Task("Late", created: 5, due: 30 * day);
        var soon = Task("Soon", done: true, created: 6, due: 10 * day);
        var first = Task("Added first", created: 1);
        var second = Task("Added second", done: true, created: 2);
        var urgent = Task("Urgent one", created: 7, pri: Priority.URGENT);
        var low = Task("Low one", created: 3, pri: Priority.LOW, due: 5 * day);
        var all = new[] { late, soon, first, second, urgent, low };
        string Titles(string sort, bool inside = true, Tab tab = Tab.TASKS) =>
            string.Join("|", TaskShare.Order(all, sort, tab, inside).Select(i => i.Title));

        // DATE: by due date, then the tasks without a date in the order they were added. Status never moves a task.
        Assert.Equal("Low one|Soon|Late|Added first|Added second|Urgent one", Titles("DATE"));
        Assert.Equal(Titles("DATE"), Titles("anything else"));
        // NONE: the order added.
        Assert.Equal("Added first|Added second|Low one|Late|Soon|Urgent one", Titles("NONE"));
        // PRIORITY: Urgent, High, Medium (and none), Low; inside one rank the DATE rule.
        Assert.Equal("Urgent one|Soon|Late|Added first|Added second|Low one", Titles("PRIORITY"));
        // GROUP inside one task list falls back to DATE, as on the page.
        Assert.Equal(Titles("DATE"), Titles("GROUP", inside: true));
    }

    [Fact]
    public void Group_sort_orders_by_list_name_on_all_tasks_and_by_topic_on_learn()
    {
        var items = new[]
        {
            Task("z in Work", created: 1, group: "Work"), Task("loose", created: 2), Task("a in home", created: 3, group: "home"),
            Task("b in Work", done: true, created: 4, group: "Work"),
        };
        Assert.Equal("a in home|z in Work|b in Work|loose",
            string.Join("|", TaskShare.Order(items, "GROUP", Tab.TASKS, insideTaskList: false).Select(i => i.Title)));
        var learn = new[] { Task("x", created: 1, tab: Tab.LEARN, topic: "SQL"), Task("y", created: 2, tab: Tab.LEARN), Task("w", created: 3, tab: Tab.LEARN, topic: "AI") };
        Assert.Equal("w|x|y", string.Join("|", TaskShare.Order(learn, "GROUP", Tab.LEARN, insideTaskList: false).Select(i => i.Title)));
    }

    [Fact]
    public void Order_is_stable_for_equal_keys_and_does_not_change_the_input()
    {
        var a = Task("first", created: 10);
        var b = Task("second", created: 10);
        var input = new List<Item> { b, a };
        Assert.Equal(new[] { "first", "second" }, TaskShare.Order(input, "DATE", Tab.TASKS, true).Select(i => i.Title));
        Assert.Equal(new[] { "second", "first" }, input.Select(i => i.Title));   // sharing only reads
    }

    [Fact]
    public void Messages_say_how_many_lines_and_why_nothing_is_shared()
    {
        Assert.Equal("Copied 8 lines · paste it anywhere", TaskShare.CopiedMessage(8));
        Assert.Equal("Copied 1 line · paste it anywhere (1 Personal task left out)", TaskShare.CopiedMessage(1, 1));
        Assert.Equal("Copied 3 lines · paste it anywhere (2 Personal tasks left out)", TaskShare.CopiedMessage(3, 2));
        Assert.Equal("8 lines · 4 done · 4 active", TaskShare.Summary(Ordered(Example())));
        Assert.Equal("1 line · 0 done · 1 active", TaskShare.Summary(new List<Item> { Task("x") }));
        Assert.Equal("Nothing to share · this list has no Done tasks.", TaskShare.NothingMessage(TaskShareScope.Done));
        Assert.Equal("Nothing to share · this list has no Active tasks.", TaskShare.NothingMessage(TaskShareScope.Active));
        Assert.Equal("Nothing to share · tick at least one item.", TaskShare.NothingMessage(TaskShareScope.Custom));
        Assert.Equal("Nothing to share · this list has no tasks. 3 Personal tasks left out.", TaskShare.NothingMessage(TaskShareScope.All, 3));
    }

    [Fact]
    public void WhatsApp_and_mail_links_carry_the_text_and_refuse_a_list_that_is_too_long()
    {
        const string text = "A - Done\nB - Active";
        Assert.Equal("https://wa.me/?text=A%20-%20Done%0AB%20-%20Active", TaskShare.WhatsAppUrl(text));
        Assert.Equal("mailto:?subject=My%20list%20%26%20more&body=A%20-%20Done%0D%0AB%20-%20Active", TaskShare.MailUrl("My list & more", text));
        Assert.Equal(TaskShare.MailUrl("x", text), TaskShare.MailUrl("x", text.Replace("\n", "\r\n")));   // line ends are written once

        // The limit: the longest text that fits gives a link of at most LinkLimit characters; one more character gives none.
        string prefix = "https://wa.me/?text=";
        var fits = new string('a', TaskShare.LinkLimit - prefix.Length);
        Assert.Equal(TaskShare.LinkLimit, TaskShare.WhatsAppUrl(fits)!.Length);
        Assert.Null(TaskShare.WhatsAppUrl(fits + "a"));
        // Escaping counts: spaces triple in length, so far fewer of them fit.
        Assert.Null(TaskShare.WhatsAppUrl(new string(' ', 700)));
        Assert.NotNull(TaskShare.WhatsAppUrl(new string(' ', 600)));
        Assert.Null(TaskShare.MailUrl("My list", string.Join("\n", Enumerable.Range(1, 400).Select(n => $"Task number {n} - Active"))));
        Assert.Null(TaskShare.MailUrl(new string('s', TaskShare.LinkLimit), "A"));
        Assert.Null(TaskShare.WhatsAppUrl(""));
        Assert.Null(TaskShare.MailUrl("My list", ""));
    }

    [Fact]
    public void Share_window_ends_above_the_lower_quarter_of_the_screen()
    {
        // Work area 0..1000: the line is at 750.
        Assert.Equal(750, TaskShare.MaxWindowHeight(1000));
        Assert.Equal(320, TaskShare.MaxWindowHeight(300));                // never unusably small
        Assert.Equal(100, TaskShare.ClearTop(100, 500, 0, 1000));        // already clear: not moved
        Assert.Equal(250, TaskShare.ClearTop(400, 500, 0, 1000));        // moved up so it ends at 750
        Assert.Equal(40, TaskShare.ClearTop(400, 900, 40, 1000));        // cannot fit: starts at the top of the work area
        Assert.Equal(290, TaskShare.ClearTop(600, 500, 40, 1000));       // a work area that starts below a top taskbar
        // Negative control: with no clearance rule the window would end at 900, inside the lower quarter.
        Assert.True(400 + 500 > 750);
    }
}
