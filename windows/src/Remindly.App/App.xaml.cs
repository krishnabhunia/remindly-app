using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Remindly.App.Services;
using Remindly.Core;
using Remindly.Core.Updates;

namespace Remindly.App;

public partial class App : Application
{
    private readonly StartOptions _opts;
    private readonly SingleInstance? _instance;
    public static TrayService? Tray { get; private set; }
    public static ReminderService? Reminders { get; private set; }
    public static UpdateCoordinator? Updates { get; private set; }
    public static CloudAccount? Cloud { get; private set; }
    public static bool IsSmokeTest { get; private set; }
    public static bool Exiting { get; private set; }

    public App(StartOptions opts, SingleInstance? instance)
    {
        _opts = opts;
        _instance = instance;
        IsSmokeTest = opts.SmokeTest != null;
        DispatcherUnhandledException += OnUnhandled;
    }

    public static new App Current => (App)Application.Current;
    public MainWindow Main => (MainWindow)MainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ProfileHub.Refresh();
        AppState.Load();
        Clock.TimePattern = () => AppState.Current.Phone.TimePattern(Clock.WindowsIs24Hour);
        if (!IsSmokeTest) Cloud = new CloudAccount();
        Theme.Apply(AppState.Current.Settings.Design, AppState.Current.Settings.LastMode);

        if (!IsSmokeTest)
        {
            Tray = new TrayService();
            Reminders = new ReminderService();
            Updates = new UpdateCoordinator();
        }

        var main = new MainWindow();
        MainWindow = main;
        if (!IsSmokeTest) Cloud?.StartExistingAccount();

        if (IsSmokeTest)
        {
            SmokeTest.Run(main, _opts.SmokeTest!);
            return;
        }

        _instance?.Listen(
            onActivate: () => Dispatcher.BeginInvoke(() => ShowMain()),
            onExit: () => Dispatcher.BeginInvoke(() =>
            {
                // Setup or an update in another profile is closing every window: note that this profile was open
                // (and whether it was hidden), so the same set comes back afterwards.
                NoteForReopen();
                ExitApp("asked to exit (Setup / --exit / another profile)");
            }));

        // The registry Run entry is the truth for "Start with Windows" (Setup's task writes it too); it starts every
        // profile marked for it. An existing entry is rewritten so it follows a portable exe that was moved.
        ProfileHub.SyncStartWithWindows();
        bool autostart = ProfileHub.Me.StartWithWindows;
        if (autostart != AppState.Current.Settings.StartWithWindows)
            AppState.Current.UpdateSettingsQuiet(s => s with { StartWithWindows = autostart });

        // The profile list knows which Google ID each profile holds, so the same ID is refused in a second profile.
        SyncProfileAccount();
        // The ID is given up only when the saved sign-in is really gone (sign-out). While a sign-in is under way the
        // app is "not signed in" for a moment with the session still saved; a cancelled attempt must not free the ID.
        if (Cloud != null) Cloud.Changed += () => { if (Profiles.ShouldReleaseAccount(Cloud.Auth?.Session != null)) ProfileHub.ReleaseAccount(); };
        ProfileHub.StartWatching();
        _ = Task.Run(() => ProfileStore.PurgeRemoved(DateTime.Now));

        if (!_opts.Tray) ShowMain();
        if (_opts.Updated)
        {
            UpdateService.CleanDownloads();
            Tray!.Balloon("Remindly updated", $"You are now on version {UpdateService.CurrentDisplayVersion}.");
        }

        Reminders!.Start(windowsStart: _opts.WindowsStart && !IsSmokeTest);
        Updates!.Start();
        if (_opts.CloudSetup) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Main.OpenAccountSetup(checkNow: true));
    }

    /// <summary>Writes "this profile was open" for the start that follows an update or Setup.</summary>
    public void NoteForReopen()
    {
        try { ProfileStore.NoteReopen(ProfileHub.Id, hidden: MainWindow is not { IsVisible: true }, Clock.NowMs()); }
        catch (Exception ex) { Log.Error("This profile could not be noted for reopening after the update", ex); }
    }

    /// <summary>
    /// Start-up: a profile that is signed in is recorded as holding its Google ID (an installation from before
    /// profiles existed is recorded here for the first time); one that is signed out holds none.
    /// </summary>
    private static void SyncProfileAccount()
    {
        try
        {
            var cloud = Cloud;
            if (cloud?.Auth?.Session != null)
            {
                var owner = ProfileHub.ClaimAccount(cloud.Auth?.Uid, cloud.Email);
                if (owner != null)
                    Log.Error($"Profile {ProfileHub.Id} and profile {owner.Id} are both signed in to the same Google ID; reminders may show twice until one signs out");
            }
            else ProfileHub.ReleaseAccount();
        }
        catch (Exception ex) { Log.Error("The profile's Google ID could not be recorded", ex); }
    }

    public void ShowMain()
    {
        Tray?.SetWaiting(0);
        var w = Main;
        if (!w.IsVisible) w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
        w.Activate();
        w.Topmost = true;
        w.Topmost = false;
        w.Focus();
    }

    /// <summary>Saves and closes everything (tray Exit, Setup's --exit, an update about to be applied).</summary>
    public void ExitApp(string why)
    {
        if (Exiting) return;
        Exiting = true;
        Log.Info("Exit: " + why);
        try { AppState.Current?.Save(); } catch { }
        try { Reminders?.Stop(); } catch { }
        try { Updates?.Stop(); } catch { }
        try { ProfileHub.StopWatching(); } catch { }
        try { Cloud?.Dispose(); } catch { }
        try { Tray?.Dispose(); } catch { }
        foreach (Window w in Windows) { try { w.Close(); } catch { } }
        Shutdown(0);
    }

    /// <summary>Task or Shop mode within the current design — the accent follows, like the Android app.</summary>
    public static void ApplyMode(string mode) => Theme.Apply(Theme.Design, mode);

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Unhandled UI exception", e.Exception);
        if (IsSmokeTest)
        {
            SmokeTest.Fail(e.Exception);
            e.Handled = true;
            return;
        }
        MessageBox.Show("Something went wrong: " + e.Exception.Message + "\n\nRemindly keeps running. Details are in " + AppPaths.LogFile,
            "Remindly", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
