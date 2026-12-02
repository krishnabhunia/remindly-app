using System.Windows;
using Remindly.Core;
using Remindly.Core.Sync;

namespace Remindly.App.Services;

/// <summary>What the login check found for the ID that just signed in.</summary>
public sealed record LoginCheckResult(LoginOutcome Outcome, DeviceData Device, CloudArea Cloud, string? OwnerEmail, string CountsText);

/// <summary>
/// Bridges the Firebase transport to the WPF-owned AppState. Authentication is via the user's
/// browser. Windows DPAPI protects saved sessions and manually imported client settings.
/// </summary>
public sealed class CloudAccount : IDisposable
{
    private readonly FirestoreTransport? _gateway;
    public FirebaseAuth? Auth { get; }
    public DesktopCloudSync? Sync { get; }
    public string? ConfigurationError { get; }
    public event Action? Changed;

    public bool Ready => Auth != null && Sync != null;
    public bool SignedIn => Auth?.IsSignedIn == true;
    public string? Email => Auth?.Session?.Email;

    /// <summary>Login check: this PC's data belongs to exactly the signed-in Google ID.</summary>
    public bool LinkedToSignedIn => SignedIn && LoginCheck.MayUpload(AppState.Current.Settings.CloudLinkedUid, Auth!.Uid);

    public CloudAccount()
    {
        try
        {
            var config = FirebaseConfig.Load();
            Auth = new FirebaseAuth(config, Path.Combine(AppPaths.DataRoot, "secure"));
            Auth.Log = (message, error) =>
            {
                if (error == null) Log.Info("AUTH " + message);
                else Log.Error("AUTH " + message, error);
            };
            _gateway = new FirestoreTransport(config, Auth);
            Sync = new DesktopCloudSync(_gateway, Auth,
                snapshot: () => Application.Current.Dispatcher.Invoke(() =>
                    Json.Deserialize(Json.Serialize(AppState.Current.Data))!),
                apply: incoming => Application.Current.Dispatcher.Invoke(() => AppState.Current.ApplyCloud(incoming)),
                // The gate every sync cycle passes: no link to the signed-in ID, no upload.
                linkedUid: () => Application.Current.Dispatcher.Invoke(() => AppState.Current.Settings.CloudLinkedUid));
            Auth.Changed += Notify;
            Sync.Changed += Notify;
        }
        catch (Exception ex)
        {
            ConfigurationError = "Firebase configuration is missing or invalid in this Windows build.";
            Log.Error("Cloud configuration could not start", ex);
        }
    }

    private void Notify()
    {
        if (Application.Current.Dispatcher.CheckAccess()) Changed?.Invoke();
        else Application.Current.Dispatcher.BeginInvoke(() => Changed?.Invoke());
    }

    /// <summary>Start persisted sync only after the main window has initialized its UI listeners.</summary>
    public void StartExistingAccount()
    {
        ApplyUpgradeLink();
        Sync?.SetEnabled(AppState.Current.Settings.CloudSyncEnabled && AppState.Current.Settings.CloudSyncSetupComplete);
    }

    /// <summary>
    /// Once per PC: an installation that was already signed in with sync set up before the login check existed
    /// is linked to that ID without a question. Nothing moves; from then on every sign-in is checked.
    /// </summary>
    private void ApplyUpgradeLink()
    {
        try
        {
            var settings = AppState.Current.Settings;
            if (settings.CloudLinkChecked) return;
            var uid = LoginCheck.UpgradeLink(settings, SignedIn ? Auth!.Uid : null);
            var email = Email;
            AppState.Current.UpdateSettingsQuiet(s => uid == null
                ? s with { CloudLinkChecked = true }
                : s with { CloudLinkChecked = true, CloudLinkedUid = uid, CloudLinkedEmail = email });
            if (uid != null) Log.Info("Login check: this PC was already syncing; linked to " + LoginCheck.ShortEmail(email));
        }
        catch (Exception ex) { Log.Error("Login check: the upgrade link could not be applied; sync stays off until the account is checked", ex); }
    }

    public void SaveDesktopClient(string json)
    {
        if (Auth == null) throw new InvalidOperationException(ConfigurationError);
        var client = OAuthClient.ParseJson(json) ??
            throw new ArgumentException("Select the JSON credentials for a Google OAuth Desktop app, not a Web app.");
        Auth.SaveClient(client);
        Notify();
    }

    public async Task<bool> SignInAsync(CancellationToken cancellationToken = default)
    {
        if (Auth == null) throw new InvalidOperationException(ConfigurationError);
        var success = await Auth.SignInAsync(cancellationToken);
        // Signing in never starts an upload by itself: the sync engine refuses to run until the login
        // check has linked this PC's data to the signed-in ID.
        if (success) Sync?.SetEnabled(AppState.Current.Settings.CloudSyncEnabled &&
                                       AppState.Current.Settings.CloudSyncSetupComplete);
        Notify();
        return success;
    }

    /// <summary>
    /// The login check (design D2): whose data is on this PC, and is the signed-in ID's cloud area empty?
    /// Reads only. A cloud area that cannot be read gives <see cref="LoginOutcome.CheckFailed"/>.
    /// </summary>
    public async Task<LoginCheckResult> CheckLoginAsync(CancellationToken cancellationToken = default)
    {
        if (Auth == null || _gateway == null) throw new InvalidOperationException(ConfigurationError);
        if (!SignedIn) throw new InvalidOperationException("Sign in with Google first.");
        var settings = AppState.Current.Settings;
        var device = LoginCheck.Classify(AppState.Current.Data, settings.CloudLinkedUid, Auth.Uid!);
        var cloud = LoginCheck.NeedsCloudCheck(device)
            ? await _gateway.ProbeCloudAreaAsync(cancellationToken)
            : CloudArea.Unknown;
        var outcome = LoginCheck.Decide(device, cloud);
        Log.Info($"Login check for {LoginCheck.ShortEmail(Email)}: device={device}, cloud={cloud}, outcome={outcome}");
        return new LoginCheckResult(outcome, device, cloud, settings.CloudLinkedEmail, LoginCheck.CountsText(AppState.Current.Data));
    }

    /// <summary>
    /// Carries out the choice made for a login check: optionally back up or set aside this PC's data, then
    /// link the PC to the signed-in ID and start two-way sync. Returns the backup or set-aside file, if any.
    /// </summary>
    public string? Proceed(LoginCheckResult check, LoginChoice choice)
    {
        if (!SignedIn) throw new InvalidOperationException("Sign in with Google first.");
        if (!LoginCheck.Allowed(check.Outcome).Contains(choice))
            throw new InvalidOperationException("That choice is not available for this account check.");
        // The check is only valid for the state it looked at: a different link or ID means check again.
        var now = LoginCheck.Classify(AppState.Current.Data, AppState.Current.Settings.CloudLinkedUid, Auth!.Uid!);
        if (now != check.Device) throw new InvalidOperationException("This PC's data changed since the account was checked. Check the account again.");

        string? file = null;
        if (choice == LoginChoice.SetAsideThenLink)
        {
            if (check.Device != DeviceData.Empty)
                file = AppState.Current.SetAside(check.Device == DeviceData.OtherAccount ? check.OwnerEmail : null);
        }
        else if (choice == LoginChoice.BackupAndMerge) file = BackupBeforeFirstWrite();

        var uid = Auth.Uid;
        var email = Email;
        AppState.Current.UpdateSettings(s => s with
        {
            CloudLinkedUid = uid,
            CloudLinkedEmail = email,
            CloudLinkChecked = true,
            CloudSyncSetupComplete = true,
            CloudSyncEnabled = true,
        });
        Log.Info($"Login check: this PC is now linked to {LoginCheck.ShortEmail(email)} ({choice})");
        Sync?.SetEnabled(true);
        Notify();
        return file;
    }

    /// <summary>Mandatory recoverable backup before the FIRST Firestore write of this PC's records into an account.</summary>
    private static string BackupBeforeFirstWrite()
    {
        AppState.Current.Save();
        var backup = Path.Combine(AppPaths.BackupDir,
            $"pre-cloud-sync-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        Directory.CreateDirectory(AppPaths.BackupDir);
        File.Copy(AppPaths.DataFile, backup);
        return backup;
    }

    public void Pause()
    {
        AppState.Current.UpdateSettingsQuiet(s => s with { CloudSyncEnabled = false });
        Sync?.SetEnabled(false);
        Notify();
    }

    public void Resume()
    {
        if (!SignedIn || !AppState.Current.Settings.CloudSyncSetupComplete)
            throw new InvalidOperationException("Complete first-time sign-in and safe merge setup.");
        if (!LinkedToSignedIn) throw new InvalidOperationException(LoginCheck.NotLinkedMessage);
        AppState.Current.UpdateSettingsQuiet(s => s with { CloudSyncEnabled = true });
        Sync?.SetEnabled(true);
        Notify();
    }

    public async Task SyncNowAsync()
    {
        if (Sync == null) throw new InvalidOperationException(ConfigurationError);
        await Sync.SyncNowAsync();
    }

    public void SignOut()
    {
        Pause();
        Auth?.SignOut();
        Notify();
    }

    public void Dispose()
    {
        if (Auth != null) Auth.Changed -= Notify;
        if (Sync != null) { Sync.Changed -= Notify; Sync.Dispose(); }
    }
}
