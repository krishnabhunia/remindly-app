namespace Remindly.Core.Sync;

/// <summary>A browser the Google sign-in can be opened in (approved design remindly-2.24.0.D1).</summary>
/// <param name="Name">What the user sees, e.g. "Brave".</param>
/// <param name="ExePath">The program that is started with the sign-in link as its only argument.</param>
/// <param name="IsWindowsDefault">This is the browser Windows opens web links in.</param>
public sealed record SignInBrowser(string Name, string ExePath, bool IsWindowsDefault = false);

/// <summary>How a browser is started: the program and its arguments (the link is one argument, never split).</summary>
public sealed record BrowserStart(string FileName, IReadOnlyList<string> Arguments);

/// <summary>The starting link of one sign-in attempt and the moment Remindly stops waiting for Google's answer.</summary>
public sealed record SignInLink(string Url, DateTimeOffset ExpiresAt);

/// <summary>
/// Rules for choosing the sign-in browser on Windows (design remindly-2.24.0.D1). Everything here is free of the
/// registry and of the screen, so it is tested in Core; the Windows app only feeds it what the registry lists.
/// </summary>
public static class SignInBrowsers
{
    /// <summary>How long Remindly waits for Google's answer, and so how long a sign-in link works (question 41a).</summary>
    public static readonly TimeSpan LinkLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The program in a registry "shell\open\command" value: <c>"C:\Program Files\B\b.exe" --single-argument %1</c>
    /// gives <c>C:\Program Files\B\b.exe</c>. Unquoted values end at the first ".exe". Null when there is none.
    /// </summary>
    public static string? ExeFromCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var c = Environment.ExpandEnvironmentVariables(command.Trim());
        if (c.StartsWith('"'))
        {
            int end = c.IndexOf('"', 1);
            return end > 1 ? c[1..end].Trim() : null;
        }
        int exe = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return c[..(exe + 4)].Trim();
        int space = c.IndexOf(' ');
        return space > 0 ? c[..space] : c;
    }

    /// <summary>
    /// The list shown in the sign-in window: one row per program (the same .exe registered twice shows once),
    /// the Windows default first and tagged, then the others by name. Rows without a program are left out.
    /// </summary>
    public static List<SignInBrowser> Arrange(IEnumerable<(string Name, string? Command)> registered, string? defaultCommand)
    {
        var defaultExe = ExeFromCommand(defaultCommand);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<SignInBrowser>();
        foreach (var (name, command) in registered)
        {
            var exe = ExeFromCommand(command);
            if (exe == null || !seen.Add(NormalisePath(exe))) continue;
            var shown = string.IsNullOrWhiteSpace(name) ? FileName(exe) : name.Trim();
            list.Add(new SignInBrowser(shown, exe, defaultExe != null && SamePath(exe, defaultExe)));
        }
        return list
            .OrderByDescending(b => b.IsWindowsDefault)
            .ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The row selected when the sign-in window opens: the profile's remembered browser if it is in the list,
    /// else the Windows default, else the first row. A remembered program that is no longer registered (one picked
    /// with "Other program…") is shown as its own row so the choice is never lost silently.
    /// </summary>
    public static (List<SignInBrowser> List, int Selected) Preselect(List<SignInBrowser> list, string? rememberedPath, string? rememberedName)
    {
        var rows = new List<SignInBrowser>(list);
        if (!string.IsNullOrWhiteSpace(rememberedPath))
        {
            int at = rows.FindIndex(b => SamePath(b.ExePath, rememberedPath));
            if (at >= 0) return (rows, at);
            rows.Add(new SignInBrowser(string.IsNullOrWhiteSpace(rememberedName) ? FileName(rememberedPath) : rememberedName!, rememberedPath!));
            return (rows, rows.Count - 1);
        }
        int def = rows.FindIndex(b => b.IsWindowsDefault);
        return (rows, def >= 0 ? def : (rows.Count > 0 ? 0 : -1));
    }

    /// <summary>
    /// Starting a browser with the link: the program, and the link as ONE argument. Only the link Remindly made
    /// itself is ever passed; anything else is refused so no other text can reach a command line.
    /// </summary>
    public static BrowserStart StartFor(SignInBrowser browser, string url)
    {
        if (!IsSignInLink(url)) throw new ArgumentException("Only Google's sign-in address can be opened this way.", nameof(url));
        if (string.IsNullOrWhiteSpace(browser.ExePath)) throw new ArgumentException("The browser has no program to start.", nameof(browser));
        return new BrowserStart(browser.ExePath, new[] { url });
    }

    /// <summary>The link starts at Google's account page over https and carries no spaces or quotes.</summary>
    public static bool IsSignInLink(string? url) =>
        url != null
        && url.StartsWith("https://accounts.google.com/", StringComparison.Ordinal)
        && url.IndexOfAny(new[] { ' ', '"', '\r', '\n', '\t' }) < 0;

    /// <summary>The countdown shown while waiting: "4:32", never below "0:00".</summary>
    public static string Countdown(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        var left = expiresAt - now;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        int seconds = (int)Math.Ceiling(left.TotalSeconds);
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    public static bool Expired(DateTimeOffset expiresAt, DateTimeOffset now) => now >= expiresAt;

    /// <summary>The words for the remembered choice in Settings → Account &amp; Sync.</summary>
    public static string ChoiceLabel(string? rememberedPath, string? rememberedName) =>
        string.IsNullOrWhiteSpace(rememberedPath) ? "Ask every time"
        : !string.IsNullOrWhiteSpace(rememberedName) ? rememberedName!
        : FileName(rememberedPath);

    /// <summary>The tick box under the list names the profile only when this PC has more than one.</summary>
    public static string RememberLabel(string? profileName) =>
        string.IsNullOrWhiteSpace(profileName)
            ? "Use this browser for Google sign-in from now on"
            : $"Use this browser for the “{profileName}” profile from now on";

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null && string.Equals(NormalisePath(a), NormalisePath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>"C:\\Program Files\\B\\brave.exe" → "brave", the same on every OS (tests run on Linux too).</summary>
    public static string FileName(string path)
    {
        var p = path.Trim().Trim('"');
        int cut = p.LastIndexOfAny(new[] { '\\', '/' });
        var name = cut >= 0 ? p[(cut + 1)..] : p;
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    private static string NormalisePath(string p) => p.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
}
