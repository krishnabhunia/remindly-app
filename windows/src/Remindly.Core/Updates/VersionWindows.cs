namespace Remindly.Core.Updates;

/// <summary>
/// Updating and downgrading are two separate windows (Krishna, 2 Dec 2026, design UD1). The Update window lists only
/// versions newer than the running one, the Downgrade window only older ones, each with its own three filters.
/// Every word of the two windows is here so it can be tested without WPF.
/// </summary>
public static class VersionWindows
{
    public static readonly IReadOnlyList<string> UpdateFilters = ["All", "New Release", "Beta Updates"];
    public static readonly IReadOnlyList<string> DowngradeFilters = ["All Older Version", "Old Beta Version", "Old Release Version"];

    public static IReadOnlyList<string> Filters(bool older) => older ? DowngradeFilters : UpdateFilters;

    /// <summary>Only the newer (or only the older) installable Windows versions, newest first.</summary>
    public static IReadOnlyList<ReleaseInfo> Side(IEnumerable<ReleaseInfo> releases, string current, bool older) =>
        UpdateLogic.SelectVersions(releases, current, older)
            .GroupBy(r => r.DisplayVersion, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

    /// <summary>
    /// Filter 0 is everything; in the Update window 1 = releases and 2 = betas, in the Downgrade window
    /// 1 = betas and 2 = releases (the order Krishna gave the filters in).
    /// </summary>
    public static IReadOnlyList<ReleaseInfo> Apply(IReadOnlyList<ReleaseInfo> side, bool older, int filter)
    {
        if (filter <= 0) return side;
        var betas = older ? filter == 1 : filter == 2;
        return side.Where(r => r.IsBeta == betas).ToList();
    }

    /// <summary><paramref name="keep"/> while it is shown, else the newest release, else the newest line.</summary>
    public static ReleaseInfo? Preselect(IReadOnlyList<ReleaseInfo> shown, string? keep = null) =>
        (keep is null ? null : shown.FirstOrDefault(r => string.Equals(r.DisplayVersion, keep, StringComparison.OrdinalIgnoreCase)))
        ?? shown.FirstOrDefault(r => !r.IsBeta) ?? shown.FirstOrDefault();

    /// <summary>The newest release in the Update window; nothing is "latest" among older versions.</summary>
    public static bool IsLatest(IReadOnlyList<ReleaseInfo> side, ReleaseInfo r, bool older) =>
        !older && !r.IsBeta && ReferenceEquals(side.FirstOrDefault(x => !x.IsBeta), r);

    public static string Title(bool older) => older ? "Remindly · Downgrade" : "Remindly · Update";
    public static string Heading(bool older) => older ? "Downgrade Remindly" : "Update Remindly";

    public static string Installed(string current, bool older) =>
        $"Installed: v{current} · " + (older ? "Only older versions are listed." : "Only newer versions are listed.");

    public static string Line(ReleaseInfo r, bool latest) =>
        $"v{r.DisplayVersion}  ·  {(r.IsBeta ? "Beta" : "Release")}" + (latest ? "  ·  Latest" : "");

    public static string Action(ReleaseInfo? r, bool older) =>
        r is null ? "Choose a version" : (older ? "Downgrade to v" : "Update to v") + r.DisplayVersion;

    public static string FilterText(string label, int count) => $"{label}  {count}";

    public static string Empty(bool older, int filter) => older
        ? filter switch { 1 => "There is no older beta version to go back to.", 2 => "There is no older release to go back to.", _ => "There is no older version to go back to." }
        : filter switch { 1 => "There is no newer release.", 2 => "There is no newer beta version.", _ => "Remindly is up to date. There is no newer version." };

    public static string Status(int shown, bool older) => shown == 0 ? "" :
        $"{shown} {(older ? "older" : "newer")} {(shown == 1 ? "version" : "versions")} listed. " +
        (older ? "Your data is backed up first." : "Each download is checked against its SHA-256 before it is installed.");

    public const string DowngradeWarning =
        "Downgrading puts an older version back. A backup of your data is saved first. Settings made only in newer versions may not carry back.";

    /// <summary>A release update goes straight in; a beta and every downgrade ask first.</summary>
    public static string? Question(string current, ReleaseInfo chosen, bool older)
    {
        if (older)
            return $"Downgrade Remindly from v{current} to v{chosen.DisplayVersion}?\n\n" +
                   "A backup of your data is saved first.\n" +
                   "Settings made only in newer versions may not carry back.\n" +
                   "Automatic update checks pause, so Remindly does not update straight back.";
        if (chosen.IsBeta)
            return $"Install test version v{chosen.DisplayVersion}?\n\n" +
                   "Beta versions are test builds from an open pull request and can hold unfinished work.\n" +
                   "A release version installs without this question.";
        return null;
    }
}
