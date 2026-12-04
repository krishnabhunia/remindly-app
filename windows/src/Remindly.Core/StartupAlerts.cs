namespace Remindly.Core;

/// <summary>One choice in a Settings list: the stored code and the words shown for it.</summary>
public sealed record SettingChoice(string Code, string Label);

/// <summary>
/// How reminders that are already due when Windows starts are shown (approved design remindly-2.29.0 SP1, 4 Dec 2026),
/// and which layout every reminder popup uses. All of it is kept on this PC only: it is never sent to the cloud, never
/// taken from an imported backup and Android ignores it.
/// </summary>
public static class StartupAlerts
{
    public const string Each = "EACH";
    public const string Summary = "SUMMARY";
    public const string TrayOnly = "TRAY";
    public const string DefaultMode = Summary;

    public static readonly IReadOnlyList<SettingChoice> Modes = new[]
    {
        new SettingChoice(Each, "Each popup"),
        new SettingChoice(Summary, "One summary card"),
        new SettingChoice(TrayOnly, "Tray badge only"),
    };

    public static readonly IReadOnlyList<int> DelayChoices = new[] { 0, 1, 2, 5 };
    public const int DefaultDelayMinutes = 1;

    public static readonly IReadOnlyList<int> MaxChoices = new[] { 1, 3, 5 };
    public const int DefaultMaxPopups = 3;

    public static string NormalizeMode(string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        return Modes.Any(m => m.Code == c) ? c : DefaultMode;
    }

    public static int NormalizeDelay(int minutes) => DelayChoices.Contains(minutes) ? minutes : DefaultDelayMinutes;

    public static int NormalizeMax(int max) => MaxChoices.Contains(max) ? max : DefaultMaxPopups;

    public static string DelayLabel(int minutes) => minutes switch { 0 => "Right away", 1 => "1 minute", _ => $"{minutes} minutes" };

    /// <summary>What the first round of reminders after a Windows start turns into.</summary>
    /// <param name="popups">How many of the due reminders (the earliest first) get their own popup.</param>
    /// <param name="summarized">How many of the rest go into one summary card (0 = no card).</param>
    /// <param name="trayNote">True when nothing pops up and the tray says how many are due.</param>
    public sealed record Plan(int Popups, int Summarized, bool TrayNote);

    /// <summary>
    /// Splits <paramref name="due"/> reminders found at Windows start-up. Off or "Tray badge only" → no window at all.
    /// "One summary card" → one card for every reminder. "Each popup" → up to <paramref name="maxPopups"/> windows; when
    /// there are more, the last window becomes a summary card for the rest ("+N more"), so the limit is never passed.
    /// </summary>
    public static Plan PlanStartup(bool popupsOn, string? mode, int maxPopups, int due)
    {
        if (due <= 0) return new Plan(0, 0, false);
        if (!popupsOn) return new Plan(0, 0, true);
        switch (NormalizeMode(mode))
        {
            case TrayOnly: return new Plan(0, 0, true);
            case Summary: return due == 1 ? new Plan(1, 0, false) : new Plan(0, due, false);
            default:
                int max = NormalizeMax(maxPopups);
                if (due <= max) return new Plan(due, 0, false);
                int popups = max - 1;
                return new Plan(popups, due - popups, false);
        }
    }

    /// <summary>The tray text for reminders that waited at start-up, e.g. "3 reminders due".</summary>
    public static string DueCountText(int count) => count == 1 ? "1 reminder due" : $"{count} reminders due";

    /// <summary>
    /// Splits what is due during the wait after a Windows start: the backlog (due by the time the program started),
    /// which follows the start-up settings, and reminders that came due after the start, which pop up as usual.
    /// </summary>
    public static (List<DueAlert> Backlog, List<DueAlert> Later) SplitBacklog(IEnumerable<DueAlert> due, long startedAt)
    {
        var all = due.ToList();
        return (all.Where(a => a.FireAt <= startedAt).ToList(), all.Where(a => a.FireAt > startedAt).ToList());
    }

    /// <summary>When the start-up round may show something: <paramref name="startedAt"/> plus the chosen wait.</summary>
    public static long ReleaseAt(long startedAt, int delayMinutes) => startedAt + NormalizeDelay(delayMinutes) * 60_000L;
}

/// <summary>The two reminder popup layouts (approved design remindly-2.29.0 SP1 options A and B).</summary>
public static class PopupLayouts
{
    /// <summary>A: Done · Snooze · Open · Dismiss in one row.</summary>
    public const string Row = "ROW";
    /// <summary>B: Done and Snooze on the left, Open and Dismiss on the right, Esc / Enter keys.</summary>
    public const string Split = "SPLIT";
    public const string Default = Split;

    public static readonly IReadOnlyList<SettingChoice> All = new[]
    {
        new SettingChoice(Row, "A · Dismiss in the action row"),
        new SettingChoice(Split, "B · Split footer (Esc = Dismiss, Enter = Done)"),
    };

    public static string Normalize(string? code)
    {
        var c = (code ?? "").Trim().ToUpperInvariant();
        return All.Any(l => l.Code == c) ? c : Default;
    }
}
