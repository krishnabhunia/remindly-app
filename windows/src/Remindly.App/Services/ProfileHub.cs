using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using Remindly.Core;
using Remindly.Core.Sync;

namespace Remindly.App.Services;

/// <summary>
/// The profiles on this PC as this window sees them: who am I, which other profiles are open, and every action
/// the profile menu and Settings → Profiles offer. The rules live in Remindly.Core (Profiles, ProfileStore).
/// </summary>
public static class ProfileHub
{
    private static string _signature = "";
    private static DateTime _fileStamp;
    private static DispatcherTimer? _watch;

    /// <summary>Set when Remindly was started with --data-dir, so profiles it opens use the same folder.</summary>
    public static string? BaseOverride { get; set; }

    public static string Id => AppPaths.ProfileId;
    public static List<Profile> List { get; private set; } = Profiles.Normalize(null);
    public static Profile Me => Profiles.Find(List, Id) ?? new Profile { Id = Id, Name = Id, Colour = Profiles.Palette[0] };

    /// <summary>True once a second profile exists: the title, the tray and reminder cards then name their profile.</summary>
    public static bool ShowsIdentity => Profiles.ShowsIdentity(List);

    /// <summary>The list changed (here or in another window). Raised on the UI thread.</summary>
    public static event Action? Changed;

    /// <summary>Reads the list again; tells listeners only when something really changed.</summary>
    public static void Refresh()
    {
        List<Profile> list;
        try { list = ProfileStore.Load(); }
        catch (Exception ex) { Log.Error("The profile list could not be read; keeping the last one", ex); return; }
        try { _fileStamp = File.Exists(AppPaths.ProfilesFile) ? File.GetLastWriteTimeUtc(AppPaths.ProfilesFile) : default; } catch { }
        var signature = JsonSerializer.Serialize(list);
        List = list;
        if (signature == _signature) return;
        _signature = signature;
        Changed?.Invoke();
    }

    /// <summary>Notices a change another window made (a new profile, a rename) within a few seconds.</summary>
    public static void StartWatching()
    {
        if (_watch != null) return;
        _watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _watch.Tick += (_, _) =>
        {
            try
            {
                var stamp = File.Exists(AppPaths.ProfilesFile) ? File.GetLastWriteTimeUtc(AppPaths.ProfilesFile) : default;
                if (stamp != _fileStamp) Refresh();
            }
            catch (Exception ex) { Log.Warn("Profile list watch: " + ex.Message); }
        };
        _watch.Start();
    }

    public static void StopWatching() { _watch?.Stop(); _watch = null; }

    // ---- which profiles are open ----

    public static bool IsOpen(string id) => id == Id ? !App.IsSmokeTest : SingleInstance.IsRunning(id);

    /// <summary>Every profile whose window (shown or hidden in the tray) is running now, in list order.</summary>
    public static List<Profile> OpenProfiles() => List.Where(p => IsOpen(p.Id)).ToList();

    /// <summary>Every id a Remindly process could be running as: the list plus folders left on disk.</summary>
    public static List<string> KnownIds()
    {
        var ids = new List<string> { Profiles.DefaultId };
        try { ids.AddRange(ProfileStore.Load().Select(p => p.Id)); } catch (Exception ex) { Log.Error("Could not read the profile list", ex); }
        ids.AddRange(ProfileStore.FolderIds());
        return ids.Distinct().ToList();
    }

    /// <summary>
    /// Where this profile's reminder cards stack: its place in the list of profiles (a fixed slot), so a profile that is
    /// opened or closed later never lands on a card that is already showing.
    /// </summary>
    public static (int Column, int Columns) AlertColumns() => Profiles.AlertSlot(List, Id);

    // ---- opening ----

    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(int processId);
    private const int AnyProcess = -1;

    /// <summary>Lets the profile we are about to signal come to the front (Windows only allows it from the foreground app).</summary>
    public static void AllowForeground()
    {
        try { AllowSetForegroundWindow(AnyProcess); } catch { /* cosmetic */ }
    }

    /// <summary>Brings a profile's window forward, starting it when it is closed.</summary>
    public static bool Open(string id, bool cloudSetup = false)
    {
        try
        {
            if (id == Id) { App.Current.ShowMain(); return true; }
            if (SingleInstance.IsRunning(id))
            {
                AllowForeground();
                SingleInstance.SignalActivate(id);
                return true;
            }
            return Launch(id, tray: false, cloudSetup: cloudSetup);
        }
        catch (Exception ex)
        {
            Log.Error($"Profile {id} could not be opened", ex);
            return false;
        }
    }

    /// <summary>Starts a profile in its own process.</summary>
    public static bool Launch(string id, bool tray, bool updated = false, bool cloudSetup = false, bool windowsStart = false)
    {
        try
        {
            var args = Profiles.StartArguments(id, tray, BaseOverride, updated, cloudSetup, windowsStart);
            AllowForeground();
            using var p = Process.Start(new ProcessStartInfo(InstallInfo.ExePath, args) { UseShellExecute = false, WorkingDirectory = InstallInfo.ExeDirectory });
            if (p == null) throw new InvalidOperationException("the process did not start");
            Log.Info($"Started profile {id}: {args}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Profile {id} could not be started", ex);
            return false;
        }
    }

    // ---- changes ----

    private static ProfileChange Change(string what, Func<List<Profile>, ProfileChange> change)
    {
        try
        {
            var r = ProfileStore.Update(change);
            if (r.Ok) Log.Info($"Profiles: {what}");
            else Log.Warn($"Profiles: {what} refused — {r.Error}");
            Refresh();
            return r;
        }
        catch (Exception ex)
        {
            Log.Error($"Profiles: {what} failed", ex);
            return new ProfileChange(List, null, "The profile list could not be saved: " + ex.Message);
        }
    }

    public static ProfileChange Add(string name, string? colour, bool startWithWindows)
    {
        var r = Change($"add \"{Profiles.CleanName(name)}\"",
            l => Profiles.Add(l, name, colour, startWithWindows, Clock.NowMs(), ProfileStore.FolderIds()));
        if (r.Ok) ApplyRunEntry(r.List);
        return r;
    }

    /// <summary>"★ Make default": the profile the Start-menu icon, an old shortcut and a plain Windows start-up open.</summary>
    public static ProfileChange SetDefault(string id) => Change($"default profile = {id}", l => Profiles.SetDefault(l, id));

    public static ProfileChange Rename(string id, string name) => Change($"rename {id} to \"{Profiles.CleanName(name)}\"", l => Profiles.Rename(l, id, name));

    public static ProfileChange SetColour(string id, string colour) => Change($"colour of {id} = {colour}", l => Profiles.SetColour(l, id, colour));

    public static ProfileChange SetStartWithWindows(string id, bool on)
    {
        var r = Change($"start with Windows for {id} = {on}", l => Profiles.SetStartWithWindows(l, id, on));
        if (r.Ok) ApplyRunEntry(r.List);
        return r;
    }

    /// <summary>The one Run entry exists exactly while some profile is marked to start with Windows.</summary>
    private static void ApplyRunEntry(IEnumerable<Profile> list)
    {
        if (App.IsSmokeTest) return;   // the UI test adds and removes profiles in a temp folder; it must not touch Windows start-up
        InstallInfo.SetStartWithWindows(Profiles.AnyStartsWithWindows(list));
    }

    /// <summary>
    /// Start-up: the Run entry is the truth (Setup's task writes it too). An entry with no profile marked is one from
    /// before profiles existed, so the first profile is marked; marks without an entry are cleared.
    /// </summary>
    public static void SyncStartWithWindows()
    {
        try
        {
            bool entry = InstallInfo.StartsWithWindows();
            bool any = Profiles.AnyStartsWithWindows(ProfileStore.Load());
            if (entry && !any) ProfileStore.Update(l => Profiles.SetStartWithWindows(l, Profiles.DefaultOf(l).Id, true));
            else if (!entry && any)
                ProfileStore.Update(l =>
                {
                    foreach (var p in l) p.StartWithWindows = false;
                    return new ProfileChange(l, null, null);
                });
            // An existing entry is rewritten so it follows a portable exe that was moved and starts every marked profile.
            if (entry) InstallInfo.SetStartWithWindows(true);
            Refresh();
        }
        catch (Exception ex) { Log.Error("Start with Windows could not be matched to the profile list", ex); }
    }

    /// <summary>
    /// Removes a profile — any profile, the first one and this window's own too. Another profile: its window is closed,
    /// its folder moved to profiles\_removed\ (kept 30 days) without its saved Google session, and it leaves the list.
    /// This window's own profile cannot move its folder while it runs, so a short hand-over process is started that waits
    /// for this window to close, removes it the same way and opens the default profile; this window then closes.
    /// When the removed profile was the default, <paramref name="newDefault"/> (or the first other profile) becomes it.
    /// Returns why not, or null when it is gone (or, for this window, when the hand-over has started).
    /// </summary>
    public static string? Remove(string id, string? newDefault = null)
    {
        try
        {
            var p = Profiles.Find(ProfileStore.Load(), id);
            if (p == null) return "That profile no longer exists.";
            if (p.Id == Id) return HandOverRemoval(p, newDefault);
            if (!SingleInstance.RequestExit(p.Id, TimeSpan.FromSeconds(20)))
            {
                Log.Error($"Profiles: remove {p.Id} stopped — its window did not close");
                return $"{p.Name} is still open and did not close. Close it and try again.";
            }
            return RemoveClosed(p, newDefault);
        }
        catch (Exception ex)
        {
            Log.Error($"Profiles: remove {id} failed", ex);
            return "The profile could not be removed: " + ex.Message;
        }
    }

    /// <summary>Removing this window's own profile: start the hand-over, then close.</summary>
    private static string? HandOverRemoval(Profile p, string? newDefault)
    {
        if (App.IsSmokeTest) return "This window's profile cannot be removed during the UI test.";
        var args = Profiles.FinishRemoveArguments(p.Id, newDefault, BaseOverride);
        try
        {
            AllowForeground();
            using var helper = Process.Start(new ProcessStartInfo(InstallInfo.ExePath, args) { UseShellExecute = false, WorkingDirectory = InstallInfo.ExeDirectory });
            if (helper == null) throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex)
        {
            Log.Error($"Profiles: the hand-over that removes {p.Id} could not be started", ex);
            return "The profile could not be removed: " + ex.Message;
        }
        Log.Info($"Profiles: remove {p.Id} handed over ({args}); this window closes");
        App.Current.Dispatcher.BeginInvoke(() => App.Current.ExitApp($"profile {p.Id} is being removed"));
        return null;
    }

    /// <summary>
    /// The hand-over process (<c>--finish-remove</c>): waits for the profile's window to close, removes it, then opens
    /// the default profile. Shows what went wrong when it cannot, and opens the profile again so nothing is left closed.
    /// </summary>
    public static int FinishRemove(string id, string? newDefault)
    {
        try
        {
            var p = Profiles.Find(ProfileStore.Load(), id);
            if (p == null) { Log.Warn($"Profiles: hand-over — {id} is no longer on the list"); return OpenDefault(); }
            if (!SingleInstance.WaitUntilNoneRunning(new[] { p.Id }, TimeSpan.FromSeconds(30)))
            {
                Log.Error($"Profiles: hand-over — {p.Id} did not close, nothing was removed");
                Tell($"{p.Name} did not close, so it was not removed. Try again.");
                return 1;
            }
            var error = RemoveClosed(p, newDefault);
            if (error != null)
            {
                Tell(error);
                Launch(p.Id, tray: false);
                return 1;
            }
            return OpenDefault();
        }
        catch (Exception ex)
        {
            Log.Error($"Profiles: hand-over remove {id} failed", ex);
            Tell("The profile could not be removed: " + ex.Message);
            return 1;
        }
    }

    private static int OpenDefault()
    {
        var target = Profiles.DefaultOf(List);
        if (SingleInstance.IsRunning(target.Id)) { AllowForeground(); SingleInstance.SignalActivate(target.Id); return 0; }
        return Launch(target.Id, tray: false) ? 0 : 1;
    }

    private static void Tell(string message) =>
        System.Windows.MessageBox.Show(message, "Remove profile", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);

    /// <summary>Removes a profile whose window is closed. Returns why not, or null when it is gone.</summary>
    private static string? RemoveClosed(Profile p, string? newDefault)
    {
        string? moved = null;
        Exception? last = null;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try { moved = ProfileStore.MoveToRemoved(p.Id, DateTime.Now); last = null; break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { last = ex; Thread.Sleep(400); }
        }
        if (last != null)
        {
            Log.Error($"Profiles: remove {p.Id} stopped — its folder could not be moved", last);
            return $"{p.Name}'s folder is in use and could not be moved, so nothing was removed. Try again in a moment.";
        }
        var r = Change($"remove {p.Id} (folder kept 30 days in {moved ?? "— it had no folder"})", l => Profiles.Remove(l, p.Id, newDefault, Clock.NowMs()));
        if (!r.Ok)
        {
            // The list still names the profile, so its folder must be where the profile looks for it: put it back.
            // (Its saved sign-in has not been touched yet.)
            if (moved != null)
            {
                try { ProfileStore.MoveBack(moved, p.Id); Log.Error($"Profiles: remove {p.Id} was undone — the list could not be saved, the folder was put back"); }
                catch (Exception ex) { Log.Error($"Profiles: remove {p.Id} failed and its folder could not be put back; it is in {moved}", ex); return $"{p.Name} could not be removed, and its folder could not be put back. It is in {moved}."; }
            }
            return r.Error;
        }
        if (moved != null)
        {
            // "Signs it out", only now that the removal is final: the saved Google session does not stay with the removed folder.
            try { ProfileStore.DeleteSavedSignIn(moved); }
            catch (Exception ex) { Log.Error($"Profiles: the saved sign-in of removed profile {p.Id} could not be deleted", ex); }
        }
        Log.Info($"Profiles: {p.Id} removed; default profile is now {Profiles.DefaultOf(r.List).Id}");
        ApplyRunEntry(r.List);
        InstallInfo.DeleteProfileShortcut(p);
        return null;
    }

    // ---- one Google ID, one profile ----

    /// <summary>
    /// Records that this profile now holds a Google ID — unless another profile already does, in which case that
    /// profile is returned and nothing is recorded. Read and write happen under one lock.
    /// </summary>
    public static Profile? ClaimAccount(string? uid, string? email)
    {
        Profile? owner = null;
        try
        {
            ProfileStore.Update(l =>
            {
                owner = Profiles.OwnerOf(l, uid, email, Id);
                // Already recorded as this profile's ID and nobody else holds it: nothing to write.
                if (owner == null && Profiles.Find(l, Id) is { } me && me.Uid == uid && string.Equals(me.Email, email, StringComparison.OrdinalIgnoreCase))
                    return new ProfileChange(l, null, "unchanged");
                return owner != null ? new ProfileChange(l, null, "in use") : Profiles.SetAccount(l, Id, uid, email);
            });
            if (owner != null) Log.Error($"Profiles: {LoginCheck.ShortEmail(email)} is already in use in profile {owner.Id}; profile {Id} may not hold it too");
            Refresh();
        }
        catch (Exception ex)
        {
            // The list could not be read: sign-in goes ahead, because refusing every sign-in would be worse than a rare double.
            Log.Error("Profiles: the one-Google-ID check could not be done", ex);
        }
        return owner;
    }

    /// <summary>Signed out here: the Google ID is free for another profile.</summary>
    public static void ReleaseAccount()
    {
        try
        {
            if (Me.Uid == null && Me.Email == null) return;
            ProfileStore.Update(l => Profiles.SetAccount(l, Id, null, null));
            Refresh();
        }
        catch (Exception ex) { Log.Error("Profiles: the signed-out Google ID could not be cleared from the profile list", ex); }
    }
}
