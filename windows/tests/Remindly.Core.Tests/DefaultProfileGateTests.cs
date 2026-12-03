using Xunit;

namespace Remindly.Core.Tests;

/// <summary>
/// D1 (2.24.0) class-wide gate: since any profile can be the default and the profile "default" can be removed,
/// <c>Profiles.DefaultId</c> only names the profile whose data sits in the base folder. It must never again be used to
/// mean "the profile to open" — that is <c>Profiles.DefaultOf(list)</c>. Every place in the app that still names
/// <c>Profiles.DefaultId</c> is listed here with the reason it means the base folder; a new one fails this test until
/// it is checked and added.
/// </summary>
public class DefaultProfileGateTests
{
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        // Program.cs: the start before the list is read (replaced by the default for a plain start) and the UI test's own folder.
        ["Program.cs"] = 2,
        // UpdateCoordinator.cs: a rollback to a build without profiles writes where that build reads (the base folder);
        // the restart after an update is a plain start, which opens the default profile.
        ["UpdateCoordinator.cs"] = 2,
        // SettingsView.cs: the rollback warnings talk about the base-folder profile that older builds always open.
        ["SettingsView.cs"] = 3,
        // ProfileHub.cs: KnownIds — a process may still run as the base-folder profile when Setup closes everything.
        ["ProfileHub.cs"] = 1,
    };

    private const string Pattern = "Profiles.DefaultId";

    internal static int Count(string text, string pattern)
    {
        int n = 0;
        for (int i = text.IndexOf(pattern, StringComparison.Ordinal); i >= 0; i = text.IndexOf(pattern, i + pattern.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static string AppSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var app = Path.Combine(dir.FullName, "src", "Remindly.App");
            if (Directory.Exists(app)) return app;
        }
        throw new DirectoryNotFoundException("src/Remindly.App was not found above the test folder");
    }

    [Fact]
    public void DefaultId_IsOnlyUsedWhereItMeansTheBaseFolder()
    {
        var found = Directory.GetFiles(AppSource(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Select(f => (Name: Path.GetFileName(f), N: Count(File.ReadAllText(f), Pattern)))
            .Where(x => x.N > 0)
            .GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.Sum(x => x.N));
        var problems = found.Where(kv => !Allowed.TryGetValue(kv.Key, out var n) || kv.Value > n)
            .Select(kv => $"{kv.Key}: {kv.Value} use(s) of {Pattern}").ToList();
        Assert.True(problems.Count == 0,
            "Profiles.DefaultId names the base-folder profile, not the profile to open — use Profiles.DefaultOf(list). " +
            "If the new use really means the base folder, add it to the gate with its reason. " + string.Join("; ", problems));
    }

    [Fact]
    public void NegativeControl_TheCounterFindsEveryUse()
    {
        Assert.Equal(2, Count("var a = Profiles.DefaultId; if (x == Profiles.DefaultId) {}", Pattern));
        Assert.Equal(0, Count("Profiles.DefaultOf(list).Id", Pattern));
    }

    [Fact]
    public void NoScreenSaysTheFirstProfileCannotBeRemoved()
    {
        var src = Directory.GetParent(AppSource())!.FullName;
        var hits = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("first profile cannot be removed", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileName).ToList();
        Assert.Empty(hits);
    }
}
