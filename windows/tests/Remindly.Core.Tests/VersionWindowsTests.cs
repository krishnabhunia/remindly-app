using Remindly.Core.Updates;
using Xunit;

namespace Remindly.Core.Tests;

public class VersionWindowsTests
{
    private static ReleaseInfo R(string version)
    {
        var v = UpdateLogic.ParseVersion(version)!;
        var zip = new ReleaseAsset(UpdateLogic.ZipName(v), "https://example.invalid/" + version + ".zip", 1);
        var sha = new ReleaseAsset(zip.Name + ".sha256", "https://example.invalid/" + version + ".zip.sha256", 1);
        return new ReleaseInfo(v, "v" + version, "Remindly " + version, "https://example.invalid", null, version.Contains("-beta"), [zip, sha]);
    }

    private static readonly ReleaseInfo[] Feed =
    [
        R("2.24.0"), R("2.24.0-beta007"), R("2.24.0-beta006"), R("2.23.0"), R("2.23.0-beta009"),
        R("2.22.0"), R("2.22.0-beta013"), R("2.22.0-beta012"), R("2.21.0"),
    ];

    private static string[] V(IEnumerable<ReleaseInfo> list) => list.Select(r => r.DisplayVersion).ToArray();

    [Fact]
    public void Filters_have_the_approved_names()
    {
        Assert.Equal(["All", "New Release", "Beta Updates"], VersionWindows.Filters(false));
        Assert.Equal(["All Older Version", "Old Beta Version", "Old Release Version"], VersionWindows.Filters(true));
    }

    [Fact]
    public void Update_holds_only_newer_and_downgrade_only_older()
    {
        Assert.Equal(["2.24.0", "2.24.0-beta007", "2.24.0-beta006"], V(VersionWindows.Side(Feed, "2.23.0", older: false)));
        Assert.Equal(["2.23.0-beta009", "2.22.0", "2.22.0-beta013", "2.22.0-beta012", "2.21.0"], V(VersionWindows.Side(Feed, "2.23.0", older: true)));
    }

    [Fact]
    public void Filters_split_releases_and_betas_in_each_window_order()
    {
        var up = VersionWindows.Side(Feed, "2.22.0", false);
        Assert.Equal(["2.24.0", "2.23.0"], V(VersionWindows.Apply(up, false, 1)));
        Assert.Equal(["2.24.0-beta007", "2.24.0-beta006", "2.23.0-beta009"], V(VersionWindows.Apply(up, false, 2)));
        var down = VersionWindows.Side(Feed, "2.24.0", true);
        Assert.Equal(8, VersionWindows.Apply(down, true, 0).Count); // the betas of 2.24.0 are older than 2.24.0
        Assert.All(VersionWindows.Apply(down, true, 1), r => Assert.True(r.IsBeta));
        Assert.Equal(["2.23.0", "2.22.0", "2.21.0"], V(VersionWindows.Apply(down, true, 2)));
    }

    [Fact]
    public void Newest_release_is_selected_and_latest_only_in_update()
    {
        var up = VersionWindows.Side(Feed, "2.22.0", false);
        Assert.Equal("2.24.0", VersionWindows.Preselect(up)!.DisplayVersion);
        Assert.True(VersionWindows.IsLatest(up, up[0], false));
        Assert.False(VersionWindows.IsLatest(up, up[3], false));
        var down = VersionWindows.Side(Feed, "2.24.0", true);
        Assert.Equal("2.23.0", VersionWindows.Preselect(down)!.DisplayVersion);
        Assert.Equal("2.24.0-beta007", VersionWindows.Preselect(VersionWindows.Apply(down, true, 1))!.DisplayVersion);
        Assert.Equal("2.22.0", VersionWindows.Preselect(down, "2.22.0")!.DisplayVersion);
        Assert.DoesNotContain(down, r => VersionWindows.IsLatest(down, r, true));
        Assert.Null(VersionWindows.Preselect([]));
    }

    [Fact]
    public void Questions_and_texts()
    {
        Assert.Null(VersionWindows.Question("2.23.0", R("2.24.0"), false));
        Assert.StartsWith("Install test version v2.24.0-beta007?", VersionWindows.Question("2.23.0", R("2.24.0-beta007"), false));
        Assert.StartsWith("Downgrade Remindly from v2.24.0 to v2.22.0?", VersionWindows.Question("2.24.0", R("2.22.0"), true));
        Assert.Equal("Update to v2.24.0", VersionWindows.Action(R("2.24.0"), false));
        Assert.Equal("Downgrade to v2.22.0", VersionWindows.Action(R("2.22.0"), true));
        Assert.Equal("Choose a version", VersionWindows.Action(null, false));
        Assert.Equal("Remindly is up to date. There is no newer version.", VersionWindows.Empty(false, 0));
        Assert.Equal("There is no older release to go back to.", VersionWindows.Empty(true, 2));
        Assert.Equal("", VersionWindows.Status(0, true));
        Assert.Equal("3 newer versions listed. Each download is checked against its SHA-256 before it is installed.", VersionWindows.Status(3, false));
        Assert.Equal("v2.24.0  ·  Release  ·  Latest", VersionWindows.Line(R("2.24.0"), true));
    }
}
