using Remindly.App.Services;
using Remindly.Core;

namespace Remindly.App;

/// <summary>Command-line switches.</summary>
public sealed class StartOptions
{
    /// <summary>Start hidden in the notification area (Windows start-up, relaunch after an update).</summary>
    public bool Tray { get; private set; }
    /// <summary>Ask the running Remindly to save and close (used by Setup before replacing files).</summary>
    public bool Exit { get; private set; }
    /// <summary>Started by Setup / the portable swap after an update: say so once.</summary>
    public bool Updated { get; private set; }
    /// <summary>CI: open every screen, save screenshots into this folder, exit 0 on success.</summary>
    public string? SmokeTest { get; private set; }
    public string? DataDir { get; private set; }
    /// <summary>Which profile this start is for (none = the default profile).</summary>
    public string? Profile { get; private set; }
    /// <summary>The Windows Run entry: start every profile marked "Start with Windows", hidden in the notification area.</summary>
    public bool Autostart { get; private set; }
    /// <summary>Another profile's Windows start-up launched this one (<c>--startup</c>).</summary>
    public bool StartupLaunch { get; private set; }
    /// <summary>This start comes from Windows starting: the "At Windows startup" reminder settings apply to its first round.</summary>
    public bool WindowsStart => Autostart || StartupLaunch;
    /// <summary>A new profile opened for a Google ID that is already signed in: go straight to the account check.</summary>
    public bool CloudSetup { get; private set; }
    /// <summary>The hand-over that removes a profile from its own window: wait for that window to close, remove it, open the default.</summary>
    public string? FinishRemove { get; private set; }
    /// <summary>With <see cref="FinishRemove"/>: the profile that becomes the default when the removed one was it.</summary>
    public string? NewDefault { get; private set; }

    public void SetTray(bool hidden) => Tray = hidden;

    public static StartOptions Parse(string[] args)
    {
        var o = new StartOptions();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--tray": o.Tray = true; break;
                case "--exit": o.Exit = true; break;
                case "--updated": o.Updated = true; break;
                case "--smoke-test": o.SmokeTest = i + 1 < args.Length ? args[++i] : Path.GetTempPath(); break;
                case "--data-dir": if (i + 1 < args.Length) o.DataDir = args[++i]; break;
                case "--profile": if (i + 1 < args.Length) o.Profile = args[++i]; break;
                case "--autostart": o.Autostart = true; break;
                case "--startup": o.StartupLaunch = true; break;
                case "--cloud-setup": o.CloudSetup = true; break;
                case "--finish-remove": if (i + 1 < args.Length) o.FinishRemove = args[++i].Trim().ToLowerInvariant(); break;
                case "--new-default": if (i + 1 < args.Length) o.NewDefault = args[++i].Trim().ToLowerInvariant(); break;
            }
        }
        return o;
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var opts = StartOptions.Parse(args);
        if (opts.DataDir != null)
        {
            AppPaths.DataRoot = Path.GetFullPath(opts.DataDir);
            ProfileHub.BaseOverride = AppPaths.BaseRoot;
        }

        // Setup (and the uninstaller) close every profile that is running, not only the first.
        if (opts.Exit)
            return SingleInstance.RequestExit(ProfileHub.KnownIds(), TimeSpan.FromSeconds(20)) ? 0 : 1;

        if (opts.FinishRemove != null)
        {
            // Runs as no profile: it takes no profile lock and logs outside every profile folder (one of them is being moved).
            AppPaths.LogDirOverride = Profiles.RemovedRoot(AppPaths.BaseRoot);
            Log.Info($"Profile hand-over: remove {opts.FinishRemove}" + (opts.NewDefault != null ? $", new default {opts.NewDefault}" : ""));
            return ProfileHub.FinishRemove(opts.FinishRemove, opts.NewDefault);
        }

        var profileId = (opts.Profile ?? Profiles.DefaultId).Trim().ToLowerInvariant();
        if (opts.SmokeTest != null) profileId = Profiles.DefaultId;
        else
        {
            var routed = Route(opts, ref profileId);
            if (routed is int code) return code;
        }
        AppPaths.SelectProfile(profileId);

        SingleInstance? instance = null;
        if (opts.SmokeTest == null)
        {
            // A profile folder that cannot be opened is said so: never a blank profile started over it.
            try { AppPaths.Ensure(); }
            catch (Exception ex)
            {
                Log.Error($"The folder of profile {profileId} could not be opened: {AppPaths.DataRoot}", ex);
                System.Windows.MessageBox.Show($"Remindly could not open the folder of this profile:\n{AppPaths.DataRoot}\n\n{ex.Message}\n\n" +
                    "Nothing was changed. Check that the folder can be read and written, then start Remindly again.",
                    "Remindly", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
                return 5;
            }

            instance = SingleInstance.TryAcquire(profileId);
            // After an update the new copy can start while the old one is still saving and closing: wait for it.
            for (int i = 0; instance == null && opts.Updated && i < 100; i++)
            {
                Thread.Sleep(200);
                instance = SingleInstance.TryAcquire(profileId);
            }
            if (instance == null)
            {
                // This profile is already running (maybe hidden in the notification area): bring it forward instead.
                ProfileHub.AllowForeground();
                SingleInstance.SignalActivate(profileId);
                return 0;
            }
        }

        try
        {
            Log.Info($"Remindly {Core.Updates.UpdateService.CurrentDisplayVersion} starting ({(InstallInfo.IsInstalledMode() ? "installed" : "portable")}) profile={profileId} {string.Join(' ', args)}");
            var app = new App(opts, instance);
            app.InitializeComponent();
            return app.Run();
        }
        catch (Exception ex)
        {
            Log.Error("Fatal", ex);
            if (opts.SmokeTest != null) return 3;
            System.Windows.MessageBox.Show("Remindly hit an unexpected error and has to close.\n\n" + ex.Message + "\n\nDetails: " + AppPaths.LogFile,
                "Remindly", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return 2;
        }
        finally
        {
            instance?.Dispose();
        }
    }

    /// <summary>
    /// Decides which profile this start becomes, and starts the others when this start stands for several
    /// (Windows start-up, the first start after an update). Returns an exit code when this process has nothing left to do.
    /// </summary>
    private static int? Route(StartOptions opts, ref string profileId)
    {
        List<Profile> list;
        try { list = ProfileStore.Load(); }
        catch (Exception ex)
        {
            Log.Error("The profile list could not be read at start-up; starting the default profile", ex);
            list = Profiles.Normalize(null);
        }

        // A plain start (Start menu, an old shortcut, Windows start-up, the restart after an update) opens the default profile.
        bool plain = opts.Profile == null;
        var plainId = Profiles.DefaultOf(list).Id;
        if (plain) profileId = plainId;

        if (!Profiles.IsValidId(profileId) || Profiles.Find(list, profileId) == null)
        {
            Log.Error($"Start refused: there is no profile \"{opts.Profile}\" on this PC");
            System.Windows.MessageBox.Show($"Remindly has no profile \"{opts.Profile}\" on this PC. It may have been removed.\n\n" +
                "Start Remindly and open the profile menu (top right) to see the profiles on this PC.",
                "Remindly", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return 4;
        }

        if (opts.Autostart)
        {
            // Windows start-up: every marked profile, hidden in the notification area.
            var ids = Profiles.AutostartIds(list);
            foreach (var id in ids.Where(i => i != plainId)) ProfileHub.Launch(id, tray: true, windowsStart: true);
            if (!ids.Contains(plainId)) return 0;
            profileId = plainId;
            opts.SetTray(true);
            return null;
        }

        if (opts.Updated && plain)
        {
            // First start after an update or Setup: wait until every old copy is gone, then reopen the same set of
            // profiles — the ones hidden in the notification area come back hidden. With no notes (an update from a
            // version without profiles) this start simply continues as the default profile.
            var known = ProfileHub.KnownIds();
            if (!SingleInstance.WaitUntilNoneRunning(known, TimeSpan.FromSeconds(20)))
                Log.Warn("After the update an older Remindly is still running; continuing anyway");
            var plan = ProfileStore.TakeReopen(list, Clock.NowMs());
            if (plan.Count > 0)
            {
                var mine = plan.FirstOrDefault(p => p.Id == plainId);
                bool announced = mine != null;   // exactly one profile says "Remindly updated"
                foreach (var other in plan.Where(p => p.Id != plainId))
                {
                    ProfileHub.Launch(other.Id, tray: other.Hidden, updated: !announced);
                    announced = true;
                }
                Log.Info("Reopened after the update: " + string.Join(", ", plan.Select(p => p.Id + (p.Hidden ? " (hidden)" : ""))));
                if (mine == null) return 0;
                opts.SetTray(mine.Hidden);
            }
        }
        return null;
    }
}
