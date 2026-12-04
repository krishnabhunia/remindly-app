using System.Text;
using System.Text.Json;

namespace Remindly.Core;

/// <summary>One Remindly window on this PC: its own data folder, its own sign-in, its own lock.</summary>
public sealed class Profile
{
    public string Id { get; set; } = Profiles.DefaultId;
    public string Name { get; set; } = "";
    public string Colour { get; set; } = "";
    public bool StartWithWindows { get; set; }
    /// <summary>The Google account last signed in to this profile (kept after sign-out is cleared — see <see cref="Profiles.SetAccount"/>).</summary>
    public string? Uid { get; set; }
    public string? Email { get; set; }
    public long CreatedAt { get; set; }
    /// <summary>The profile the Start-menu icon and a plain start open. Exactly one profile in a normalized list has it.</summary>
    public bool IsDefault { get; set; }

    public Profile Copy() => (Profile)MemberwiseClone();
}

public sealed class ProfileFile
{
    public int Version { get; set; } = 1;
    public List<Profile> Profiles { get; set; } = new();
}

/// <summary>What a profile change came back with: the new list, or why nothing changed.</summary>
public sealed record ProfileChange(List<Profile> List, Profile? Profile, string? Error)
{
    public bool Ok => Error == null;
}

/// <summary>One profile that was open when an update or Setup closed Remindly, so it can come back the same way.</summary>
public sealed class ReopenEntry
{
    public string Id { get; set; } = Profiles.DefaultId;
    public bool Hidden { get; set; }
    public long At { get; set; }
}

/// <summary>
/// Profile rules with no IO: the list, the cap, names, colours, the one-Google-ID rule, lock names and folders.
/// The profile with id "default" lives in the folder Remindly always used, so nothing moves on upgrade. Since 2.26 it is
/// an ordinary profile: it can be removed, and any profile can be the default one (<see cref="Profile.IsDefault"/>).
/// </summary>
public static class Profiles
{
    public const string DefaultId = "default";
    public const string DefaultName = "Default";
    /// <summary>The name of the empty profile Remindly starts with again after the last profile was removed.</summary>
    public const string FreshName = "Profile";
    public const string RemovedFolder = "_removed";
    public const int Max = 5;
    public const int MaxNameLength = 24;
    /// <summary>A removed profile's folder is kept this long before it is deleted for good.</summary>
    public const long RemovedKeepMs = 30L * 24 * 60 * 60 * 1000;
    /// <summary>A reopen note older than this is from an update that never finished; it is ignored.</summary>
    public const long ReopenFreshMs = 15L * 60 * 1000;

    /// <summary>Five colours, one per possible profile, readable on light and dark grounds.</summary>
    public static readonly string[] Palette = { "#2563EB", "#C2410C", "#15803D", "#7E22CE", "#BE123C" };
    public static readonly string[] PaletteNames = { "Blue", "Orange", "Green", "Purple", "Red" };

    // ---- the list ----

    /// <summary>
    /// Makes any list safe to use: ids are valid and unique, at most five, the order is kept, never empty (an empty list
    /// becomes one profile in the base folder), and exactly one profile is the default — the first one marked, else the
    /// profile "default" (a list written before 2.26 marks none), else the first.
    /// </summary>
    public static List<Profile> Normalize(IEnumerable<Profile?>? raw)
    {
        var result = new List<Profile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p0 in raw ?? Array.Empty<Profile?>())
        {
            if (p0 == null) continue;
            var p = p0.Copy();
            p.Id = (p.Id ?? "").Trim().ToLowerInvariant();
            if (!IsValidId(p.Id) || !seen.Add(p.Id)) continue;
            if (result.Count < Max) result.Add(p);
        }
        if (result.Count == 0) result.Add(new Profile { Id = DefaultId });
        var chosen = result.FirstOrDefault(p => p.IsDefault) ?? Find(result, DefaultId) ?? result[0];
        foreach (var p in result) p.IsDefault = ReferenceEquals(p, chosen);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedColours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in result)
        {
            p.Name = CleanName(p.Name);
            if (p.Name.Length == 0) p.Name = p.Id == DefaultId ? DefaultName : Capitalise(p.Id);
            if (!usedNames.Add(p.Name)) { p.Name = UniqueName(p.Name, usedNames); usedNames.Add(p.Name); }
            p.Uid = string.IsNullOrWhiteSpace(p.Uid) ? null : p.Uid.Trim();
            p.Email = string.IsNullOrWhiteSpace(p.Email) ? null : p.Email.Trim();
        }
        foreach (var p in result)
        {
            var c = NormalColour(p.Colour);
            if (c != null) { p.Colour = c; usedColours.Add(c); }
            else p.Colour = "";
        }
        foreach (var p in result.Where(p => p.Colour.Length == 0))
        {
            p.Colour = Palette.FirstOrDefault(c => !usedColours.Contains(c)) ?? Palette[0];
            usedColours.Add(p.Colour);
        }
        return result;
    }

    /// <summary>Names Windows keeps for devices: a folder called "con" or "com1" cannot be created.</summary>
    public static bool IsReservedFolderName(string? name)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (n is "con" or "prn" or "aux" or "nul") return true;
        return n.Length == 4 && (n.StartsWith("com") || n.StartsWith("lpt")) && char.IsDigit(n[3]);
    }

    public static bool IsValidId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 32) return false;
        if (id == RemovedFolder || IsReservedFolderName(id)) return false;
        if (!(id[0] is >= 'a' and <= 'z' or >= '0' and <= '9')) return false;
        return id.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    }

    public static string CleanName(string? name)
    {
        var s = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Length > MaxNameLength ? s[..MaxNameLength].Trim() : s;
    }

    private static string Capitalise(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string UniqueName(string name, ICollection<string> used)
    {
        for (var n = 2; n < 100; n++)
        {
            var suffix = " " + n;
            var stem = name.Length + suffix.Length > MaxNameLength ? name[..(MaxNameLength - suffix.Length)].Trim() : name;
            var candidate = stem + suffix;
            if (!used.Contains(candidate, StringComparer.OrdinalIgnoreCase)) return candidate;
        }
        return name;
    }

    /// <summary>"#rrggbb" in upper case, or null when the text is not a colour.</summary>
    public static string? NormalColour(string? colour)
    {
        var c = (colour ?? "").Trim();
        if (c.Length != 7 || c[0] != '#') return null;
        return c.Skip(1).All(Uri.IsHexDigit) ? c.ToUpperInvariant() : null;
    }

    public static string ColourName(string? colour)
    {
        var i = Array.FindIndex(Palette, c => string.Equals(c, colour, StringComparison.OrdinalIgnoreCase));
        return i < 0 ? "Custom" : PaletteNames[i];
    }

    /// <summary>The first palette colour no profile uses yet.</summary>
    public static string NextColour(IEnumerable<Profile> list)
    {
        var used = new HashSet<string>(list.Select(p => p.Colour), StringComparer.OrdinalIgnoreCase);
        return Palette.FirstOrDefault(c => !used.Contains(c)) ?? Palette[0];
    }

    /// <summary>A folder-safe id from a name: "Work stuff" → "work-stuff"; never "default", "_removed" or one already taken.</summary>
    public static string NewId(string? name, IEnumerable<string> taken)
    {
        var sb = new StringBuilder();
        foreach (var ch in CleanName(name).ToLowerInvariant())
        {
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') sb.Append(ch);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var stem = sb.ToString().Trim('-');
        if (stem.Length > 20) stem = stem[..20].Trim('-');
        if (stem.Length == 0 || stem == DefaultId) stem = "profile";
        // "CON", "AUX", "NUL", "COM1"… are device names on Windows: the folder could never be created.
        if (IsReservedFolderName(stem)) stem = "profile-" + stem;
        var used = new HashSet<string>(taken.Select(t => (t ?? "").ToLowerInvariant()), StringComparer.Ordinal) { DefaultId, RemovedFolder };
        if (!used.Contains(stem)) return stem;
        for (var n = 2; ; n++) if (!used.Contains($"{stem}-{n}")) return $"{stem}-{n}";
    }

    public static Profile? Find(IEnumerable<Profile> list, string? id) =>
        list.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>The default profile: the one a plain start (Start menu, an old shortcut, Windows start-up) opens.</summary>
    public static Profile DefaultOf(IReadOnlyCollection<Profile> list) =>
        list.FirstOrDefault(p => p.IsDefault) ?? Find(list, DefaultId) ?? list.FirstOrDefault() ?? new Profile { Id = DefaultId, Name = DefaultName, IsDefault = true };

    /// <summary>"★ Make default".</summary>
    public static ProfileChange SetDefault(IEnumerable<Profile> current, string id)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        if (p == null) return new(list, null, "That profile no longer exists.");
        foreach (var x in list) x.IsDefault = ReferenceEquals(x, p);
        return new(list, p, null);
    }

    /// <summary>
    /// Which profile becomes the default when <paramref name="removing"/> goes: the one asked for when it stays, else the
    /// first other profile; null when <paramref name="removing"/> is not the default (nothing changes) or is the last one.
    /// </summary>
    public static Profile? NextDefault(IReadOnlyCollection<Profile> list, string removing, string? wanted = null)
    {
        var gone = Find(list, removing);
        if (gone == null || !DefaultOf(list).Id.Equals(gone.Id, StringComparison.Ordinal)) return null;
        var others = list.Where(p => p.Id != gone.Id).ToList();
        if (others.Count == 0) return null;
        return Find(others, wanted) ?? others[0];
    }

    public static bool CanAdd(IReadOnlyCollection<Profile> list) => list.Count < Max;

    /// <summary>"3 of 5" — how the menu and Settings count profiles.</summary>
    public static string CountLabel(IReadOnlyCollection<Profile> list) => $"{list.Count} of {Max}";

    /// <summary>Why this name cannot be used, or null when it can.</summary>
    public static string? NameProblem(IEnumerable<Profile> list, string? name, string? exceptId = null)
    {
        var clean = CleanName(name);
        if (clean.Length == 0) return "Give the profile a name.";
        if (list.Any(p => p.Id != exceptId && string.Equals(p.Name, clean, StringComparison.OrdinalIgnoreCase)))
            return $"Another profile is already called {clean}.";
        return null;
    }

    public static ProfileChange Add(IEnumerable<Profile> current, string? name, string? colour, bool startWithWindows, long now,
        IEnumerable<string>? foldersOnDisk = null)
    {
        var list = Normalize(current);
        if (!CanAdd(list)) return new(list, null, $"{Max} of {Max} profiles are in use. Remove one to add another.");
        var problem = NameProblem(list, name);
        if (problem != null) return new(list, null, problem);
        var taken = list.Select(p => p.Id).Concat(foldersOnDisk ?? Array.Empty<string>());
        var p = new Profile
        {
            Id = NewId(name, taken), Name = CleanName(name), Colour = NormalColour(colour) ?? NextColour(list),
            StartWithWindows = startWithWindows, CreatedAt = now,
        };
        list.Add(p);
        return new(list, p, null);
    }

    public static ProfileChange Rename(IEnumerable<Profile> current, string id, string? name)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        if (p == null) return new(list, null, "That profile no longer exists.");
        var problem = NameProblem(list, name, p.Id);
        if (problem != null) return new(list, null, problem);
        p.Name = CleanName(name);
        return new(list, p, null);
    }

    public static ProfileChange SetColour(IEnumerable<Profile> current, string id, string? colour)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        var c = NormalColour(colour);
        if (p == null) return new(list, null, "That profile no longer exists.");
        if (c == null) return new(list, null, "That is not a colour.");
        p.Colour = c;
        return new(list, p, null);
    }

    public static ProfileChange SetStartWithWindows(IEnumerable<Profile> current, string id, bool on)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        if (p == null) return new(list, null, "That profile no longer exists.");
        p.StartWithWindows = on;
        return new(list, p, null);
    }

    /// <summary>
    /// Takes a profile off the list — any profile, the first one too. When it was the default, <paramref name="newDefault"/>
    /// (or the first other profile) becomes the default. When it was the last one, one new empty profile called
    /// "Profile" takes its place in the base folder, so Remindly always has a profile to open.
    /// </summary>
    public static ProfileChange Remove(IEnumerable<Profile> current, string id, string? newDefault = null, long now = 0)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        if (p == null) return new(list, null, "That profile no longer exists.");
        var next = NextDefault(list, p.Id, newDefault);
        list.Remove(p);
        if (list.Count == 0)
        {
            list.Add(new Profile { Id = DefaultId, Name = FreshName, Colour = Palette[0], CreatedAt = now, IsDefault = true });
            return new(list, p, null);
        }
        if (next != null) foreach (var x in list) x.IsDefault = x.Id == next.Id;
        return new(list, p, null);
    }

    // ---- one Google ID, one profile ----

    /// <summary>Records which Google account a profile holds; pass nulls on sign-out so the ID is free for another profile.</summary>
    public static ProfileChange SetAccount(IEnumerable<Profile> current, string id, string? uid, string? email)
    {
        var list = Normalize(current);
        var p = Find(list, id);
        if (p == null) return new(list, null, "That profile no longer exists.");
        p.Uid = string.IsNullOrWhiteSpace(uid) ? null : uid.Trim();
        p.Email = string.IsNullOrWhiteSpace(email) ? null : email.Trim();
        return new(list, p, null);
    }

    /// <summary>
    /// The other profile already holding this Google ID, open or closed — two profiles on one ID would ring every reminder twice.
    /// Matches on the account id, and on the e-mail too so a list written before the id was known still counts.
    /// </summary>
    public static Profile? OwnerOf(IEnumerable<Profile> list, string? uid, string? email, string exceptId)
    {
        var u = (uid ?? "").Trim();
        var e = (email ?? "").Trim();
        if (u.Length == 0 && e.Length == 0) return null;
        foreach (var p in list)
        {
            if (string.Equals(p.Id, exceptId, StringComparison.OrdinalIgnoreCase)) continue;
            if (u.Length > 0 && string.Equals(p.Uid, u, StringComparison.Ordinal)) return p;
            if (e.Length > 0 && string.Equals(p.Email, e, StringComparison.OrdinalIgnoreCase)) return p;
        }
        return null;
    }

    /// <summary>A profile name from an e-mail, for "Open this ID in a new profile": third.id@gmail.com → "Third id".</summary>
    public static string NameFromEmail(string? email, IEnumerable<Profile> list)
    {
        var local = (email ?? "").Split('@')[0];
        var words = new string(local.Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray());
        var name = CleanName(words);
        if (name.Length == 0) name = "Profile";
        name = CleanName(Capitalise(name));
        var used = list.Select(p => p.Name).ToList();
        return used.Contains(name, StringComparer.OrdinalIgnoreCase) ? UniqueName(name, used) : name;
    }

    // ---- what the screen says ----

    /// <summary>The letter in the profile chip: "Work" → "W".</summary>
    public static string Initial(string? name)
    {
        var s = CleanName(name);
        foreach (var c in s) if (char.IsLetterOrDigit(c)) return char.ToUpperInvariant(c).ToString();
        return "•";
    }

    /// <summary>The window title stays as it was until a second profile exists; then every window names its profile.</summary>
    public static string WindowTitle(string baseTitle, IReadOnlyCollection<Profile> list, string id)
    {
        var p = Find(list, id);
        return list.Count > 1 && p != null ? $"{baseTitle} — {p.Name}" : baseTitle;
    }

    /// <summary>Whether reminders, the tray and the title name the profile: only once there is more than one.</summary>
    public static bool ShowsIdentity(IReadOnlyCollection<Profile> list) => list.Count > 1;

    /// <summary>"Work · second.id@gmail.com" — the line a reminder card and the tray carry.</summary>
    public static string IdentityLine(Profile p) => string.IsNullOrEmpty(p.Email) ? p.Name : $"{p.Name} · {p.Email}";

    /// <summary>
    /// Tray tooltip, cut to the 63 characters Windows allows. With one profile it reads as it always did
    /// ("Remindly 2.23.0" and the next reminder below); with more, the first line names the profile.
    /// </summary>
    public static string TrayText(string baseTitle, IReadOnlyCollection<Profile> list, string id, string? next)
    {
        var p = Find(list, id);
        var head = ShowsIdentity(list) && p != null ? $"{baseTitle} · {p.Name}" : baseTitle;
        var text = string.IsNullOrEmpty(next) ? head : $"{head}\n{next}";
        return text.Length > 63 ? text[..63] : text;
    }

    /// <summary>A balloon's title names its profile once there is more than one: "Remindly update · Work".</summary>
    public static string BalloonTitle(string title, IReadOnlyCollection<Profile> list, string id)
    {
        var p = Find(list, id);
        return ShowsIdentity(list) && p != null ? $"{title} · {p.Name}" : title;
    }

    /// <summary>How the menu describes a row.</summary>
    public static string RowStatus(Profile p, string thisId, bool open)
    {
        var mark = p.IsDefault ? " · default" : "";
        if (p.Id == thisId) return "this window" + mark;
        var account = string.IsNullOrEmpty(p.Email) ? "not signed in" : p.Email;
        return (open ? $"{account} · open" : $"{account} · closed") + mark;
    }

    // ---- desktop shortcuts ----

    /// <summary>
    /// "Remindly - Work.lnk". Characters a file name cannot hold become spaces, so two different profile names can
    /// give the same file name; <paramref name="attempt"/> 2, 3… then give "Remindly - Work (2).lnk".
    /// </summary>
    public static string ShortcutFileName(string? profileName, int attempt = 1)
    {
        const string invalid = "\\/:*?\"<>|";
        var safe = new string((profileName ?? "").Select(c => invalid.Contains(c) || char.IsControl(c) ? ' ' : c).ToArray()).Trim().TrimEnd('.');
        while (safe.Contains("  ")) safe = safe.Replace("  ", " ");
        if (safe.Length == 0) safe = "profile";
        return attempt <= 1 ? $"Remindly - {safe}.lnk" : $"Remindly - {safe} ({attempt}).lnk";
    }

    /// <summary>
    /// Does a shortcut with these arguments start the profile <paramref name="id"/>? A shortcut is only reused or
    /// deleted for the profile it really starts — never because its file name happens to fit.
    /// </summary>
    public static bool ShortcutStarts(string? arguments, string id)
    {
        var parts = (arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindIndex(parts, a => a.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        var named = at >= 0 && at + 1 < parts.Length ? parts[at + 1].Trim('"').ToLowerInvariant() : DefaultId;
        return named == (string.IsNullOrEmpty(id) ? DefaultId : id);
    }

    // ---- reminder cards of several profiles ----

    /// <summary>
    /// Where a profile's column of reminder cards starts. Each open profile gets its own column from the right edge.
    /// When the screen is too narrow for that many full columns they move closer together, so every column still has
    /// its own place and no card sits exactly on another profile's card.
    /// </summary>
    public static double AlertLeft(double workLeft, double workRight, double cardWidth, int column, int columns, double edge = 8, double gap = 4)
    {
        var first = workRight - cardWidth - edge;
        if (column <= 0 || columns <= 1) return Math.Max(workLeft, first);
        var step = cardWidth + gap;
        var room = first - workLeft;                       // how far left the last column may start
        if (room <= 0) return Math.Max(workLeft, first);   // the screen holds one card at most
        if (step * (columns - 1) > room) step = room / (columns - 1);
        return first - step * Math.Min(column, columns - 1);
    }

    /// <summary>
    /// A profile's column of reminder cards is its place in the list of profiles, not its place among the profiles
    /// that happen to be open: opening or closing another profile must never move a column onto a card that is
    /// already showing. Returns (this profile's column, the number of columns).
    /// </summary>
    public static (int Column, int Columns) AlertSlot(IReadOnlyList<Profile> list, string id)
    {
        if (!ShowsIdentity(list)) return (0, 1);
        var index = -1;
        for (var i = 0; i < list.Count; i++) if (list[i].Id == id) { index = i; break; }
        return (Math.Max(0, index), list.Count);
    }

    /// <summary>
    /// The one update lock for all profiles is held from the moment a version is chosen until nothing is being
    /// downloaded and nothing waits to be installed. Changing a setting meanwhile must not let go of it.
    /// </summary>
    public static bool MayReleaseUpdateLock(bool downloading, bool waitingToInstall) => !downloading && !waitingToInstall;

    /// <summary>
    /// A profile gives its Google ID up only when its saved sign-in is really gone. While a sign-in is under way the
    /// app is "not signed in" for a moment although the saved session is still there — that must not free the ID.
    /// </summary>
    public static bool ShouldReleaseAccount(bool hasSavedSession) => !hasSavedSession;

    // ---- folders ----

    /// <summary>The first profile lives in the folder Remindly always used; the others under profiles\&lt;id&gt;.</summary>
    public static string FolderFor(string baseRoot, string? id) =>
        string.IsNullOrEmpty(id) || id == DefaultId ? baseRoot : Path.Combine(baseRoot, "profiles", id);

    public static string RemovedRoot(string baseRoot) => Path.Combine(baseRoot, "profiles", RemovedFolder);

    /// <summary>
    /// What in the base folder belongs to every profile rather than to the profile "default", whose data sits there too:
    /// the profile list and its lock, the other profiles, downloads, the update lock and the reopen notes. Removing
    /// "default" moves everything else and never these.
    /// </summary>
    public static bool IsSharedRootEntry(string name)
    {
        var n = (name ?? "").ToLowerInvariant();
        return n is "profiles" or "updates" or "profiles.lock" or "update.lock"
            || n.StartsWith("profiles.json", StringComparison.Ordinal) || n.StartsWith("reopen.json", StringComparison.Ordinal);
    }

    /// <summary>"work-20261202-101500" — the id and when it was removed.</summary>
    public static string RemovedFolderName(string id, DateTime removedAt) => $"{id}-{removedAt:yyyyMMdd-HHmmss}";

    /// <summary>When a folder under profiles\_removed was removed, read back from its name; null when the name is not ours.</summary>
    public static DateTime? RemovedAt(string folderName)
    {
        if (folderName.Length < 16) return null;
        var stamp = folderName[^15..];
        return DateTime.TryParseExact(stamp, "yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var at) && folderName[^16] == '-' ? at : null;
    }

    public static bool RemovedExpired(string folderName, DateTime now) =>
        RemovedAt(folderName) is { } at && (now - at).TotalMilliseconds > RemovedKeepMs;

    // ---- locks ----

    /// <summary>The first profile keeps the names 2.22 used, so an old copy and a new one still see each other.</summary>
    public static string LockName(string? id) => Suffixed(@"Local\Remindly.SingleInstance", id);
    public static string ActivateName(string? id) => Suffixed(@"Local\Remindly.Activate", id);
    public static string ExitName(string? id) => Suffixed(@"Local\Remindly.Exit", id);
    public const string UpdateLockName = @"Local\Remindly.Update";

    private static string Suffixed(string name, string? id) =>
        string.IsNullOrEmpty(id) || id == DefaultId ? name : $"{name}.{id}";

    // ---- start with Windows ----

    /// <summary>
    /// The profiles the one Run entry starts, hidden in the tray. An entry written before profiles existed
    /// means "start Remindly", so with no profile marked it starts the default profile.
    /// </summary>
    public static List<string> AutostartIds(IReadOnlyCollection<Profile> list)
    {
        var ids = list.Where(p => p.StartWithWindows).Select(p => p.Id).ToList();
        return ids.Count > 0 ? ids : new List<string> { DefaultOf(list).Id };
    }

    public static bool AnyStartsWithWindows(IEnumerable<Profile> list) => list.Any(p => p.StartWithWindows);

    // ---- update: close every profile, reopen the same set ----

    /// <summary>The newest note per profile, in list order, dropping stale notes and profiles that no longer exist.</summary>
    public static List<ReopenEntry> ReopenPlan(IEnumerable<ReopenEntry?>? notes, IReadOnlyCollection<Profile> list, long now)
    {
        var newest = new Dictionary<string, ReopenEntry>(StringComparer.Ordinal);
        foreach (var n in notes ?? Array.Empty<ReopenEntry?>())
        {
            if (n == null || now - n.At > ReopenFreshMs || n.At - now > ReopenFreshMs) continue;
            var id = (n.Id ?? "").ToLowerInvariant();
            if (Find(list, id) == null) continue;
            if (!newest.TryGetValue(id, out var have) || n.At >= have.At) newest[id] = new ReopenEntry { Id = id, Hidden = n.Hidden, At = n.At };
        }
        return list.Where(p => newest.ContainsKey(p.Id)).Select(p => newest[p.Id]).ToList();
    }

    /// <summary>"Personal and Work" / "Personal, Work and Home" — the names the update dialog lists.</summary>
    public static string JoinNames(IReadOnlyList<string> names) => names.Count switch
    {
        0 => "",
        1 => names[0],
        _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1],
    };

    /// <summary>
    /// Arguments of the hand-over that removes this window's own profile once the window has closed:
    /// "--finish-remove home --new-default work".
    /// </summary>
    public static string FinishRemoveArguments(string id, string? newDefault, string? baseDirOverride = null)
    {
        var parts = new List<string> { "--finish-remove", id };
        if (!string.IsNullOrEmpty(newDefault) && IsValidId(newDefault)) { parts.Add("--new-default"); parts.Add(newDefault); }
        if (!string.IsNullOrEmpty(baseDirOverride)) { parts.Add("--data-dir"); parts.Add("\"" + baseDirOverride.TrimEnd('\\') + "\""); }
        return string.Join(" ", parts);
    }

    /// <summary>
    /// Arguments that start exactly this profile — always with --profile, the first profile too: since 2.26 a start
    /// without --profile opens whichever profile is the default (review finding, PR #46). Only the restart after an
    /// update is a plain start on purpose; it uses <see cref="PlainStartArguments"/>.
    /// </summary>
    public static string StartArguments(string id, bool tray = false, string? baseDirOverride = null, bool updated = false, bool cloudSetup = false,
        bool windowsStart = false)
    {
        var parts = new List<string> { "--profile", string.IsNullOrEmpty(id) ? DefaultId : id };
        // A profile started by the Windows start-up entry on behalf of another profile: it follows the "At Windows startup" settings too.
        if (windowsStart) parts.Add("--startup");
        return Finish(parts, tray, baseDirOverride, updated, cloudSetup);
    }

    /// <summary>A start that names no profile: it opens the default profile (the restart after an update reads the reopen notes there).</summary>
    public static string PlainStartArguments(bool tray = false, string? baseDirOverride = null, bool updated = false) =>
        Finish(new List<string>(), tray, baseDirOverride, updated, cloudSetup: false);

    private static string Finish(List<string> parts, bool tray, string? baseDirOverride, bool updated, bool cloudSetup)
    {
        if (tray) parts.Add("--tray");
        if (updated) parts.Add("--updated");
        if (cloudSetup) parts.Add("--cloud-setup");
        if (!string.IsNullOrEmpty(baseDirOverride)) { parts.Add("--data-dir"); parts.Add("\"" + baseDirOverride.TrimEnd('\\') + "\""); }
        return string.Join(" ", parts);
    }
}

/// <summary>profiles.json and reopen.json in the shared folder; every change goes through one cross-process lock.</summary>
public static class ProfileStore
{
    private static readonly JsonSerializerOptions Options = new(Json.Options) { WriteIndented = true };

    /// <summary>The list as it is on disk now. A damaged file is kept aside and the profiles are rebuilt from their folders.</summary>
    public static List<Profile> Load()
    {
        var path = AppPaths.ProfilesFile;
        try
        {
            if (!File.Exists(path)) return Profiles.Normalize(FromFolders());
            var file = JsonSerializer.Deserialize<ProfileFile>(File.ReadAllText(path, Encoding.UTF8), Options);
            if (file?.Profiles == null) throw new InvalidDataException("profiles.json holds no profile list");
            return Profiles.Normalize(file.Profiles);
        }
        catch (Exception ex)
        {
            Log.Error("profiles.json unreadable — kept aside, profiles rebuilt from their folders", ex);
            try { if (File.Exists(path)) File.Copy(path, path + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}", true); } catch { }
            return Profiles.Normalize(FromFolders());
        }
    }

    /// <summary>Profiles whose folders exist: the names are lost with a damaged list, the data is not.</summary>
    private static IEnumerable<Profile> FromFolders() =>
        new[] { Profiles.DefaultId }.Concat(FolderIds()).Select(id => new Profile { Id = id });

    /// <summary>Ids of the folders under profiles\ (never _removed), so a new profile cannot land on an old folder.</summary>
    public static List<string> FolderIds()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ProfilesDir)) return new();
            return Directory.GetDirectories(AppPaths.ProfilesDir).Select(d => Path.GetFileName(d).ToLowerInvariant())
                .Where(Profiles.IsValidId).OrderBy(x => x, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) { Log.Error("could not list the profile folders", ex); return new(); }
    }

    /// <summary>Reads, changes and writes the list under the lock, so two windows cannot overwrite each other.</summary>
    public static ProfileChange Update(Func<List<Profile>, ProfileChange> change)
    {
        using var gate = Gate();
        var before = Load();
        var result = change(before);
        if (!result.Ok) return result;
        var list = Profiles.Normalize(result.List);
        Write(AppPaths.ProfilesFile, JsonSerializer.Serialize(new ProfileFile { Profiles = list }, Options));
        return result with { List = list, Profile = result.Profile == null ? null : Profiles.Find(list, result.Profile.Id) ?? result.Profile };
    }

    // ---- reopen notes ----

    private static string ReopenFile => Path.Combine(AppPaths.BaseRoot, "reopen.json");

    /// <summary>Called by a profile that is closing for an update or Setup: "I was open, bring me back (hidden or shown)".</summary>
    public static void NoteReopen(string id, bool hidden, long now)
    {
        try
        {
            using var gate = Gate();
            var notes = ReadNotes();
            notes.RemoveAll(n => n.Id == id || now - n.At > Profiles.ReopenFreshMs);
            notes.Add(new ReopenEntry { Id = id, Hidden = hidden, At = now });
            Write(ReopenFile, JsonSerializer.Serialize(notes, Options));
        }
        catch (Exception ex) { Log.Error($"could not note profile {id} for reopening after the update", ex); }
    }

    /// <summary>Reads the notes once and removes them: the first start after an update reopens the set, later starts do not.</summary>
    public static List<ReopenEntry> TakeReopen(IReadOnlyCollection<Profile> list, long now)
    {
        try
        {
            using var gate = Gate();
            var notes = ReadNotes();
            try { File.Delete(ReopenFile); } catch { }
            return Profiles.ReopenPlan(notes, list, now);
        }
        catch (Exception ex) { Log.Error("could not read which profiles to reopen after the update", ex); return new(); }
    }

    private static List<ReopenEntry> ReadNotes()
    {
        try
        {
            if (!File.Exists(ReopenFile)) return new();
            return JsonSerializer.Deserialize<List<ReopenEntry>>(File.ReadAllText(ReopenFile, Encoding.UTF8), Options) ?? new();
        }
        catch (Exception ex) { Log.Error("reopen.json unreadable — ignored", ex); return new(); }
    }

    // ---- removing a profile's folder ----

    /// <summary>
    /// Moves a removed profile's folder to profiles\_removed\ (kept 30 days). Returns the new place, or null when there was no folder.
    /// Throws when the folder is in use, so the caller can leave the profile in the list.
    /// The profile "default" has no folder of its own: its data sits in the base folder next to what every profile shares,
    /// so its own files and folders are moved one by one (<see cref="Profiles.IsSharedRootEntry"/> stay). When one of them
    /// cannot be moved, the ones already moved go back and the error is thrown.
    /// </summary>
    public static string? MoveToRemoved(string id, DateTime now)
    {
        if (!Profiles.IsValidId(id)) throw new ArgumentException("not a removable profile", nameof(id));
        var root = Profiles.RemovedRoot(AppPaths.BaseRoot);
        string Target()
        {
            var to = Path.Combine(root, Profiles.RemovedFolderName(id, now));
            for (var n = 2; Directory.Exists(to); n++) to = Path.Combine(root, Profiles.RemovedFolderName(id, now.AddSeconds(n)));
            return to;
        }
        if (id != Profiles.DefaultId)
        {
            var from = Profiles.FolderFor(AppPaths.BaseRoot, id);
            if (!Directory.Exists(from)) return null;
            Directory.CreateDirectory(root);
            var to = Target();
            Directory.Move(from, to);
            return to;
        }
        var own = DefaultEntries();
        if (own.Count == 0) return null;
        Directory.CreateDirectory(root);
        var dest = Target();
        Directory.CreateDirectory(dest);
        var moved = new List<string>();
        try
        {
            foreach (var entry in own)
            {
                var name = Path.GetFileName(entry);
                var target = Path.Combine(dest, name);
                if (Directory.Exists(entry)) Directory.Move(entry, target); else File.Move(entry, target);
                moved.Add(name);
            }
            return dest;
        }
        catch
        {
            foreach (var name in moved) TryMove(Path.Combine(dest, name), Path.Combine(AppPaths.BaseRoot, name));
            try { if (!Directory.EnumerateFileSystemEntries(dest).Any()) Directory.Delete(dest); } catch { }
            throw;
        }
    }

    /// <summary>The files and folders of the profile "default" in the base folder (everything that is not shared).</summary>
    private static List<string> DefaultEntries()
    {
        if (!Directory.Exists(AppPaths.BaseRoot)) return new();
        return Directory.EnumerateFileSystemEntries(AppPaths.BaseRoot)
            .Where(e => !Profiles.IsSharedRootEntry(Path.GetFileName(e))).OrderBy(e => e, StringComparer.Ordinal).ToList();
    }

    private static void TryMove(string from, string to)
    {
        try { if (Directory.Exists(from)) Directory.Move(from, to); else if (File.Exists(from)) File.Move(from, to); }
        catch (Exception ex) { Log.Error($"could not move {from} back to {to}", ex); }
    }

    /// <summary>
    /// Undoes <see cref="MoveToRemoved"/> when the removal could not be completed: the folder goes back to where the
    /// profile expects it, so the profile that is still on the list still has its data.
    /// </summary>
    public static void MoveBack(string movedTo, string id)
    {
        if (!Profiles.IsValidId(id)) throw new ArgumentException("not a removable profile", nameof(id));
        if (!Directory.Exists(movedTo)) throw new DirectoryNotFoundException(movedTo);
        if (id == Profiles.DefaultId)
        {
            // Back into the base folder, entry by entry. Something written there meanwhile (a log line) is never overwritten.
            foreach (var entry in Directory.EnumerateFileSystemEntries(movedTo).ToList())
            {
                var home0 = Path.Combine(AppPaths.BaseRoot, Path.GetFileName(entry));
                if (File.Exists(home0) || Directory.Exists(home0)) throw new IOException($"{home0} was created again; the rest stays in {movedTo}.");
                if (Directory.Exists(entry)) Directory.Move(entry, home0); else File.Move(entry, home0);
            }
            Directory.Delete(movedTo);
            return;
        }
        var home = Profiles.FolderFor(AppPaths.BaseRoot, id);
        if (Directory.Exists(home))
        {
            // Nothing can have been written there meanwhile except an empty folder made by a start attempt.
            if (Directory.EnumerateFileSystemEntries(home).Any()) throw new IOException("The profile's folder was created again and is not empty.");
            Directory.Delete(home);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(home)!);
        Directory.Move(movedTo, home);
    }

    /// <summary>"Signs it out": deletes the saved Google sign-in from a removed profile's folder.</summary>
    public static void DeleteSavedSignIn(string removedFolder)
    {
        var secure = Path.Combine(removedFolder, "secure");
        if (Directory.Exists(secure)) Directory.Delete(secure, true);
    }

    /// <summary>Deletes removed-profile folders older than 30 days. Returns how many went.</summary>
    public static int PurgeRemoved(DateTime now)
    {
        var gone = 0;
        try
        {
            var root = Profiles.RemovedRoot(AppPaths.BaseRoot);
            if (!Directory.Exists(root)) return 0;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (!Profiles.RemovedExpired(Path.GetFileName(dir), now)) continue;
                try { Directory.Delete(dir, true); gone++; }
                catch (Exception ex) { Log.Error($"could not delete the removed profile folder {Path.GetFileName(dir)}", ex); }
            }
        }
        catch (Exception ex) { Log.Error("could not clean up removed profile folders", ex); }
        return gone;
    }

    // ---- plumbing ----

    private static void Write(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>A lock file opened for one process at a time; waits up to five seconds for another window to finish.</summary>
    private static IDisposable Gate()
    {
        Directory.CreateDirectory(AppPaths.BaseRoot);
        var path = Path.Combine(AppPaths.BaseRoot, "profiles.lock");
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None); }
            catch (IOException) when (attempt < 100) { Thread.Sleep(50); }
        }
    }
}
