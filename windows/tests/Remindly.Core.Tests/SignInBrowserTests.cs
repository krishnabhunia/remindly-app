using System.Net;
using System.Text.Json;
using Remindly.Core;
using Remindly.Core.Sync;
using Xunit;

namespace Remindly.Core.Tests;

/// <summary>Design remindly-2.24.0.D1: choose the browser for Google sign-in on Windows, or copy the sign-in link.</summary>
public class SignInBrowserTests
{
    private const string Edge = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
    private const string Brave = @"C:\Program Files\BraveSoftware\Brave-Browser\Application\brave.exe";
    private const string Chrome = @"C:\Program Files\Google\Chrome\Application\chrome.exe";

    // ── reading the registry's command lines ──

    [Theory]
    [InlineData("\"" + Brave + "\" --single-argument %1", Brave)]
    [InlineData("\"" + Edge + "\"", Edge)]
    [InlineData(@"C:\Tools\My Browser\mb.exe -url %1", @"C:\Tools\My Browser\mb.exe")]
    [InlineData(@"C:\Tools\mb.EXE", @"C:\Tools\mb.EXE")]
    public void The_program_is_read_from_a_registered_command(string command, string exe) =>
        Assert.Equal(exe, SignInBrowsers.ExeFromCommand(command));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\"\" %1")]
    public void A_command_without_a_program_gives_nothing(string? command) =>
        Assert.Null(SignInBrowsers.ExeFromCommand(command));

    // ── the list in the sign-in window ──

    [Fact]
    public void The_windows_default_comes_first_and_the_rest_by_name()
    {
        var list = SignInBrowsers.Arrange(new[]
        {
            ("Google Chrome", (string?)$"\"{Chrome}\" -- %1"),
            ("Brave", $"\"{Brave}\" --single-argument %1"),
            ("Microsoft Edge", $"\"{Edge}\" --single-argument %1"),
        }, $"\"{Edge}\" --single-argument %1");

        Assert.Equal(new[] { "Microsoft Edge", "Brave", "Google Chrome" }, list.Select(b => b.Name));
        Assert.True(list[0].IsWindowsDefault);
        Assert.False(list[1].IsWindowsDefault);
    }

    [Fact]
    public void A_browser_registered_twice_is_listed_once_and_rows_without_a_program_are_left_out()
    {
        var list = SignInBrowsers.Arrange(new[]
        {
            ("Brave", (string?)$"\"{Brave}\" %1"),
            ("Brave (per machine)", $"\"{Brave.ToUpperInvariant()}\" %1"),
            ("Broken entry", null),
        }, null);

        Assert.Single(list);
        Assert.Equal("Brave", list[0].Name);
        Assert.DoesNotContain(list, b => b.IsWindowsDefault);
    }

    [Fact]
    public void A_registered_browser_without_a_name_is_shown_by_its_program_name()
    {
        var list = SignInBrowsers.Arrange(new[] { ("", (string?)$"\"{Brave}\" %1") }, null);
        Assert.Equal("brave", list[0].Name);
    }

    [Fact]
    public void The_remembered_browser_is_selected_when_the_window_opens()
    {
        var list = SignInBrowsers.Arrange(new[]
        {
            ("Microsoft Edge", (string?)$"\"{Edge}\" %1"),
            ("Brave", $"\"{Brave}\" %1"),
        }, $"\"{Edge}\" %1");

        var (rows, selected) = SignInBrowsers.Preselect(list, Brave, "Brave");
        Assert.Equal("Brave", rows[selected].Name);
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void Without_a_remembered_browser_the_windows_default_is_selected()
    {
        var list = SignInBrowsers.Arrange(new[]
        {
            ("Brave", (string?)$"\"{Brave}\" %1"),
            ("Microsoft Edge", $"\"{Edge}\" %1"),
        }, $"\"{Edge}\" %1");

        var (rows, selected) = SignInBrowsers.Preselect(list, null, null);
        Assert.True(rows[selected].IsWindowsDefault);
    }

    [Fact]
    public void A_remembered_program_that_is_not_registered_stays_in_the_list_and_selected()
    {
        // "Other program…" picks an .exe Windows does not list; the choice must not disappear next time.
        const string custom = @"D:\Portable\MyBrowser\mybrowser.exe";
        var list = SignInBrowsers.Arrange(new[] { ("Microsoft Edge", (string?)$"\"{Edge}\" %1") }, $"\"{Edge}\" %1");

        var (rows, selected) = SignInBrowsers.Preselect(list, custom, "My Browser");
        Assert.Equal(2, rows.Count);
        Assert.Equal("My Browser", rows[selected].Name);
        Assert.Equal(custom, rows[selected].ExePath);
    }

    [Fact]
    public void An_empty_list_selects_nothing()
    {
        var (rows, selected) = SignInBrowsers.Preselect(new List<SignInBrowser>(), null, null);
        Assert.Empty(rows);
        Assert.Equal(-1, selected);
    }

    // ── starting a browser ──

    [Fact]
    public void The_link_is_passed_as_one_argument_to_the_chosen_program()
    {
        const string url = "https://accounts.google.com/o/oauth2/v2/auth?client_id=a&redirect_uri=http%3A%2F%2F127.0.0.1%3A5000%2F&state=x";
        var start = SignInBrowsers.StartFor(new SignInBrowser("Brave", Brave), url);
        Assert.Equal(Brave, start.FileName);
        Assert.Equal(new[] { url }, start.Arguments);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://accounts.google.com/o/oauth2/v2/auth")]
    [InlineData("https://accounts.google.com/x\" --load-extension=C:\\evil")]
    [InlineData("https://accounts.google.com/x --flag")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    public void Nothing_but_google_s_sign_in_address_can_reach_the_command_line(string url) =>
        Assert.Throws<ArgumentException>(() => SignInBrowsers.StartFor(new SignInBrowser("Brave", Brave), url));

    [Fact]
    public void A_browser_without_a_program_cannot_be_started() =>
        Assert.Throws<ArgumentException>(() => SignInBrowsers.StartFor(new SignInBrowser("?", " "), "https://accounts.google.com/o/oauth2/v2/auth"));

    // ── countdown, labels ──

    [Theory]
    [InlineData(300, "5:00")]
    [InlineData(272, "4:32")]
    [InlineData(9.2, "0:10")]
    [InlineData(0, "0:00")]
    [InlineData(-5, "0:00")]
    public void The_countdown_shows_minutes_and_seconds_and_never_goes_below_zero(double secondsLeft, string shown)
    {
        var now = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(shown, SignInBrowsers.Countdown(now.AddSeconds(secondsLeft), now));
    }

    [Fact]
    public void The_link_lives_five_minutes() => Assert.Equal(TimeSpan.FromMinutes(5), SignInBrowsers.LinkLifetime);

    [Fact]
    public void Settings_shows_the_choice_or_ask_every_time()
    {
        Assert.Equal("Ask every time", SignInBrowsers.ChoiceLabel(null, null));
        Assert.Equal("Ask every time", SignInBrowsers.ChoiceLabel("", "Brave"));
        Assert.Equal("Brave", SignInBrowsers.ChoiceLabel(Brave, "Brave"));
        Assert.Equal("brave", SignInBrowsers.ChoiceLabel(Brave, null));
    }

    [Fact]
    public void The_tick_box_names_the_profile_only_when_there_is_more_than_one()
    {
        Assert.Equal("Use this browser for the “Work” profile from now on", SignInBrowsers.RememberLabel("Work"));
        Assert.Equal("Use this browser for Google sign-in from now on", SignInBrowsers.RememberLabel(null));
    }

    // ── the choice is kept per profile, on this PC ──

    [Fact]
    public void The_choice_is_saved_in_the_profile_s_own_settings_and_read_back()
    {
        var s = new AppSettings() with { SignInBrowserPath = Brave, SignInBrowserName = "Brave" };
        var back = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(s, Json.Options), Json.Options)!;
        Assert.Equal(Brave, back.SignInBrowserPath);
        Assert.Equal("Brave", back.SignInBrowserName);
        Assert.Null(new AppSettings().SignInBrowserPath);   // new profiles ask
    }

    [Fact]
    public void The_choice_never_rides_the_cloud_settings_document()
    {
        // Windows only patches shared list data into the account's settings document (CloudListSettings).
        var doc = new CloudDocument("app", "{\"taskLists\":[],\"shopLists\":[],\"settingsUpdatedAt\":1}", 1, CloudWire.Schema);
        var local = new AppSettings() with
        {
            SignInBrowserPath = Brave, SignInBrowserName = "Brave",
            TaskLists = new() { new TaskList { Id = 1, Name = "Home", UpdatedAt = 50 } },
        };
        var plan = CloudListSettings.Reconcile(doc, local, 100);
        Assert.NotNull(plan.Upload);
        Assert.DoesNotContain("signInBrowser", plan.Upload!.Json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("brave", plan.Upload.Json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(plan.Incoming.SignInBrowserPath);
    }

    // ── the waiting sign-in: link handed out, any browser, first answer wins, expiry ──

    private static FirebaseAuth NewAuth(DirectoryInfo dir) =>
        new(new FirebaseConfig { ProjectId = "test-project", ApiKey = "test-only" }, dir.FullName, new OAuthClient("client-id", "secret"));

    private static Uri RedirectOf(string url)
    {
        var query = new Uri(url).Query.TrimStart('?').Split('&')
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1]));
        return new Uri(query["redirect_uri"]);
    }

    [Fact]
    public async Task The_caller_gets_the_link_and_nothing_is_opened_by_the_sign_in_itself()
    {
        var dir = Directory.CreateTempSubdirectory("remindly-signin-");
        try
        {
            var auth = NewAuth(dir);
            SignInLink? got = null;
            using var cts = new CancellationTokenSource();
            var run = auth.SignInAsync(cts.Token, linkReady: link => { got = link; cts.Cancel(); });
            Assert.False(await run);
            Assert.NotNull(got);
            Assert.True(SignInBrowsers.IsSignInLink(got!.Url));
            Assert.Equal("127.0.0.1", RedirectOf(got.Url).Host);
            Assert.InRange(got.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
            Assert.Equal(SignInFailure.Cancelled, auth.LastFailure);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task A_request_that_is_not_google_s_answer_is_refused_and_the_wait_goes_on()
    {
        // A second browser with the same link may ask for an icon first; that must not end the sign-in.
        var dir = Directory.CreateTempSubdirectory("remindly-signin-");
        try
        {
            var auth = NewAuth(dir);
            var linkSeen = new TaskCompletionSource<SignInLink>();
            var run = auth.SignInAsync(CancellationToken.None, linkReady: l => linkSeen.SetResult(l));
            var link = await linkSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var back = RedirectOf(link.Url);
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            var icon = await http.GetAsync(new Uri(back, "favicon.ico"));
            Assert.Equal(HttpStatusCode.NotFound, icon.StatusCode);
            Assert.False(run.IsCompleted);   // still waiting for Google

            // Google's answer (here: the user pressed Cancel on Google's page) ends the wait.
            var answer = await http.GetAsync(new Uri(back, "?error=access_denied&state=whatever"));
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(SignInFailure.Other, auth.LastFailure);
            Assert.Contains("access_denied", auth.LastError);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task When_google_does_not_answer_in_time_the_link_expires_and_nothing_changes()
    {
        var dir = Directory.CreateTempSubdirectory("remindly-signin-");
        try
        {
            var auth = NewAuth(dir) ;
            auth.LinkLifetimeForTests = TimeSpan.FromMilliseconds(400);
            SignInLink? got = null;
            Assert.False(await auth.SignInAsync(CancellationToken.None, linkReady: l => got = l).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(SignInFailure.Expired, auth.LastFailure);
            Assert.Equal(AuthState.SignedOut, auth.State);
            Assert.Null(auth.Session);

            // The link copied earlier no longer works: nothing listens at its address any more.
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync(new Uri(RedirectOf(got!.Url), "?code=late&state=x")));
        }
        finally { dir.Delete(recursive: true); }
    }
}
