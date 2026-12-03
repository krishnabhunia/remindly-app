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
            // The live listener: every cloud change arrives, whatever timestamp the phone gave it (issue #23).
            var feed = new FirestoreLiveFeed(config, Auth, DesktopCloudSync.Collections)
            {
                Log = (message, error) =>
                {
                    if (error == null) Log.Info("SYNC " + message);
                    else Log.Error("SYNC " + message, error);
                },
            };
            Sync = new DesktopCloudSync(_gateway, Auth,
                snapshot: () => Application.Current.Dispatcher.Invoke(() =>
                    Json.Deserialize(Json.Serialize(AppState.Current.Data))!),
                apply: incoming => Application.Current.Dispatcher.Invoke(() => AppState.Current.ApplyCloud(incoming)),
                // The gate every sync cycle passes: no link to the signed-in ID, no upload.
                linkedUid: () => Application.Current.Dispatcher.Invoke(() => AppState.Current.Settings.CloudLinkedUid),
                feed: feed);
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

    /// <param name="linkReady">Design remindly-2.24.0.D1: the caller gets the sign-in link and opens or copies it
    /// itself. Null keeps the old behaviour (the Windows default browser).</param>
    public async Task<bool> SignInAsync(CancellationToken cancellationToken = default, Action<SignInLink>? linkReady = null)
    {
        if (Auth == null) throw new InvalidOperationException(ConfigurationError);
        var success = await Auth.SignInAsync(cancellationToken, linkReady: linkReady);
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
        // Profiles: a signed-out profile no longer holds its Google ID, so another profile may sign in to it.
        ProfileHub.ReleaseAccount();
        Notify();
    }

    /// <summary>
    /// Profiles (design D3, dialog 3.4): moves the Google sign-in that was just made in this profile into a new profile,
    /// so this profile stays exactly as it is. The saved session is copied into the new profile's folder, this profile
    /// is signed out again, and the new profile is recorded as holding the ID. Returns the new profile.
    /// </summary>
    public Profile MoveSignInToNewProfile()
    {
        if (Auth == null || !SignedIn) throw new InvalidOperationException("Sign in with Google first.");
        var uid = Auth.Uid;
        var email = Email;
        var name = Profiles.NameFromEmail(email, ProfileStore.Load());
        var added = ProfileStore.Update(l => Profiles.Add(l, name, null, false, Clock.NowMs(), ProfileStore.FolderIds()));
        if (!added.Ok || added.Profile == null) throw new InvalidOperationException(added.Error ?? "The new profile could not be created.");
        var created = added.Profile;
        try
        {
            var from = Path.Combine(AppPaths.DataRoot, "secure");
            var to = Path.Combine(Profiles.FolderFor(AppPaths.BaseRoot, created.Id), "secure");
            Directory.CreateDirectory(to);
            int copied = 0;
            foreach (var file in Directory.GetFiles(from))
            {
                File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
                copied++;
            }
            if (!File.Exists(Path.Combine(to, "session.bin"))) throw new IOException("The saved sign-in was not found, so it could not be moved.");
            Log.Info($"Profiles: sign-in of {LoginCheck.ShortEmail(email)} copied to new profile {created.Id} ({copied} file(s))");
        }
        catch (Exception ex)
        {
            // Nothing half-made stays behind: the new profile and its folder go again, this profile is untouched.
            Log.Error($"Profiles: the sign-in could not be moved to new profile {created.Id}; the profile is removed again", ex);
            try { ProfileStore.Update(l => Profiles.Remove(l, created.Id)); } catch (Exception undo) { Log.Error("Profiles: the half-made profile could not be taken off the list", undo); }
            try { var dir = Profiles.FolderFor(AppPaths.BaseRoot, created.Id); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception undo) { Log.Error("Profiles: the half-made profile folder could not be deleted", undo); }
            ProfileHub.Refresh();
            throw;
        }
        // Sign out here first (this clears this profile's hold on the ID), then record the new profile as its holder.
        SignOut();
        try { ProfileStore.Update(l => Profiles.SetAccount(l, created.Id, uid, email)); }
        catch (Exception ex) { Log.Error($"Profiles: new profile {created.Id} could not be recorded as holding its Google ID; it records itself when it starts", ex); }
        ProfileHub.Refresh();
        return Profiles.Find(ProfileHub.List, created.Id) ?? created;
    }

    public void Dispose()
    {
        if (Auth != null) Auth.Changed -= Notify;
        if (Sync != null) { Sync.Changed -= Notify; Sync.Dispose(); }
    }
}
