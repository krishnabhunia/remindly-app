using System.Text;

namespace Remindly.Core;

/// <summary>Which tasks of a list are shared: everything, one status, or a hand-picked set.</summary>
public enum TaskShareScope { All, Active, Done, Custom }

/// <summary>
/// What each shared line carries: Status adds " - Done" / " - Active", Heading puts "List name:-" and a blank
/// line on top, Numbers writes "1. " before each task. The defaults give exactly "A - Done".
/// </summary>
public sealed record TaskShareOpts(bool Status = true, bool Heading = false, bool Numbers = false, string Suffix = ":-");

/// <summary>
/// Sharing and copying a task list as text (2.25, issue #38, design remindly-2.22.0.D1):
///   A - Done
///   B - Active
/// One task per line, in the page's order with Done and Active mixed. Notes, due dates, reminders and priority
/// are never written; Personal and deleted tasks are left out. All pure and unit-tested; reading only.
/// </summary>
public static class TaskShare
{
    public const string DoneWord = "Done";
    public const string ActiveWord = "Active";

    /// <summary>
    /// The longest link handed to Windows. Windows refuses or cuts longer ones, so a longer list is copied
    /// instead and the user pastes it (the approved fallback).
    /// </summary>
    public const int LinkLimit = 2000;

    /// <summary>Share windows end above the lower quarter of the screen (the 25% clearance rule).</summary>
    public const double ClearFraction = 0.25;

    public static TaskShareOpts OptsOf(AppSettings s) =>
        new(s.TaskShareStatus, s.TaskShareHeading, s.TaskShareNumbers, s.ShareHeadingSuffix ?? ":-");

    /// <summary>A title on one line: line breaks and runs of spaces become one space.</summary>
    public static string Title(Item item)
    {
        var sb = new StringBuilder();
        bool gap = false;
        foreach (char c in item.Title ?? "")
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { gap = sb.Length > 0; continue; }
            if (gap) { sb.Append(' '); gap = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Tasks that may be shared: not deleted, not Personal, with a title.</summary>
    public static List<Item> Shareable(IEnumerable<Item> items) =>
        items.Where(i => i.DeletedAt == null && !i.Personal && Title(i).Length > 0).ToList();

    /// <summary>How many live tasks are left out because they are Personal.</summary>
    public static int Hidden(IEnumerable<Item> items) => items.Count(i => i.DeletedAt == null && i.Personal);

    /// <summary>
    /// One order for the whole list, Done and Active mixed, using the page's sort (the phone's sort for the tab):
    /// DATE is by due date, then tasks without a date in the order they were added; PRIORITY is Urgent, High,
    /// Medium, Low; GROUP is by list (Tasks) or topic (Learn), named ones A–Z first; NONE is the order added.
    /// Inside one task list GROUP falls back to DATE, as on the page.
    /// </summary>
    public static List<Item> Order(IEnumerable<Item> items, string? sort, Tab tab, bool insideTaskList)
    {
        var list = items.ToList();
        if (sort == "GROUP" && insideTaskList) sort = "DATE";
        long Basis(Item i) => i.DueAt ?? i.CreatedAt;
        IOrderedEnumerable<Item> Then(IOrderedEnumerable<Item> xs) =>
            xs.ThenBy(i => i.DueAt == null).ThenBy(Basis).ThenBy(i => i.CreatedAt).ThenBy(i => i.Id);
        switch (sort)
        {
            case "NONE":
                return list.OrderBy(i => i.CreatedAt).ThenBy(i => i.Id).ToList();
            case "PRIORITY":
                int Rank(Item i) => i.Priority switch { Priority.URGENT => 0, Priority.HIGH => 1, Priority.LOW => 3, _ => 2 };
                return Then(list.OrderBy(Rank)).ToList();
            case "GROUP":
                string? Name(Item i) { var n = (tab == Tab.LEARN ? i.Topic : i.Group)?.Trim(); return string.IsNullOrEmpty(n) ? null : n; }
                return Then(list.OrderBy(i => Name(i) == null).ThenBy(i => Name(i)?.ToLowerInvariant(), StringComparer.Ordinal)).ToList();
            default:
                return Then(list.OrderBy(_ => 0)).ToList();
        }
    }

    /// <summary>The rows of one scope, keeping the given order. Custom keeps only the ticked ids.</summary>
    public static List<Item> Pick(IEnumerable<Item> ordered, TaskShareScope scope, IReadOnlyCollection<long>? picked = null) => scope switch
    {
        TaskShareScope.Active => ordered.Where(i => !i.Done).ToList(),
        TaskShareScope.Done => ordered.Where(i => i.Done).ToList(),
        TaskShareScope.Custom => ordered.Where(i => picked != null && picked.Contains(i.Id)).ToList(),
        _ => ordered.ToList(),
    };

    public static string Line(int n, Item item, TaskShareOpts o)
    {
        var sb = new StringBuilder();
        if (o.Numbers) sb.Append(n).Append(". ");
        sb.Append(Title(item));
        if (o.Status) sb.Append(" - ").Append(item.Done ? DoneWord : ActiveWord);
        return sb.ToString();
    }

    /// <summary>The shared text, lines joined with "\n". No rows gives an empty text: there is nothing to share.</summary>
    public static string Text(string? listName, IReadOnlyList<Item> rows, TaskShareOpts o)
    {
        if (rows.Count == 0) return "";
        var body = string.Join("\n", rows.Select((item, index) => Line(index + 1, item, o)));
        var name = (listName ?? "").Trim();
        return o.Heading && name.Length > 0 ? name + (o.Suffix ?? "") + "\n\n" + body : body;
    }

    private static string Lines(int n) => n == 1 ? "1 line" : $"{n} lines";
    private static string LeftOut(int hidden) => hidden == 1 ? "1 Personal task left out" : $"{hidden} Personal tasks left out";

    /// <summary>"8 lines · 4 done · 4 active", plus the Personal tasks left out.</summary>
    public static string Summary(IReadOnlyList<Item> rows, int hidden = 0)
    {
        int done = rows.Count(i => i.Done);
        var text = $"{Lines(rows.Count)} · {done} done · {rows.Count - done} active";
        return hidden > 0 ? text + " · " + LeftOut(hidden) : text;
    }

    /// <summary>"Copied 8 lines · paste it anywhere".</summary>
    public static string CopiedMessage(int lines, int hidden = 0) =>
        $"Copied {Lines(lines)} · paste it anywhere" + (hidden > 0 ? $" ({LeftOut(hidden)})" : "");

    /// <summary>Why a scope has nothing to share, in plain words.</summary>
    public static string NothingMessage(TaskShareScope scope, int hidden = 0)
    {
        var text = scope switch
        {
            TaskShareScope.Active => "Nothing to share · this list has no Active tasks.",
            TaskShareScope.Done => "Nothing to share · this list has no Done tasks.",
            TaskShareScope.Custom => "Nothing to share · tick at least one item.",
            _ => "Nothing to share · this list has no tasks.",
        };
        return hidden > 0 ? text + " " + LeftOut(hidden) + "." : text;
    }

    private static string? Link(string prefix, string text)
    {
        // Escaping never shortens a text, so a text over the limit cannot fit.
        if (text.Length == 0 || text.Length > LinkLimit) return null;
        var url = prefix + Uri.EscapeDataString(text);
        return url.Length <= LinkLimit ? url : null;
    }

    /// <summary>The wa.me link that opens WhatsApp with the text filled in, or null when the list is too long for a link.</summary>
    public static string? WhatsAppUrl(string text) => Link("https://wa.me/?text=", text);

    /// <summary>The mailto link (subject = list name, body = the text), or null when the list is too long for a link.</summary>
    public static string? MailUrl(string? subject, string text)
    {
        var head = "mailto:?subject=" + Uri.EscapeDataString((subject ?? "").Trim()) + "&body=";
        if (head.Length >= LinkLimit) return null;
        return Link(head, text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
    }

    /// <summary>Tallest a share window may be so the lower quarter of the screen's work area stays clear.</summary>
    public static double MaxWindowHeight(double workHeight) => Math.Max(320, Math.Floor(workHeight * (1 - ClearFraction)));

    /// <summary>
    /// Where the window's top goes so its bottom edge stays above the lower quarter of the work area. A window
    /// that already fits is not moved; one that cannot fit starts at the top of the work area.
    /// </summary>
    public static double ClearTop(double top, double height, double workTop, double workHeight)
    {
        double line = workTop + workHeight * (1 - ClearFraction);
        return Math.Max(workTop, Math.Min(top, line - height));
    }
}
