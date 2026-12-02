using Remindly.Core;

namespace Remindly.App.Services;

/// <summary>
/// One Remindly per profile per Windows session. The first profile keeps the lock name Setup looks for
/// (CheckForMutexes "Remindly.SingleInstance"); every other profile adds its id. Two named events per profile let
/// a second start bring that profile's window forward, and let Setup (via "Remindly.exe --exit") ask every
/// running profile to save and close before its files are replaced.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>The first profile's lock — the name Setup checks.</summary>
    public const string MutexName = @"Local\Remindly.SingleInstance";

    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly EventWaitHandle _exit;
    private readonly CancellationTokenSource _stop = new();

    public string ProfileId { get; }

    private SingleInstance(Mutex m, string profileId)
    {
        _mutex = m;
        ProfileId = profileId;
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, Profiles.ActivateName(profileId));
        _exit = new EventWaitHandle(false, EventResetMode.AutoReset, Profiles.ExitName(profileId));
    }

    public static SingleInstance? TryAcquire(string profileId)
    {
        var m = new Mutex(false, Profiles.LockName(profileId));
        bool owned;
        try { owned = m.WaitOne(0); }
        catch (AbandonedMutexException) { owned = true; } // a previous copy crashed: the lock is ours now
        if (!owned) { m.Dispose(); return null; }
        return new SingleInstance(m, profileId);
    }

    public static bool IsRunning(string profileId)
    {
        try
        {
            if (!Mutex.TryOpenExisting(Profiles.LockName(profileId), out var m)) return false;
            m.Dispose();
            return true;
        }
        catch (Exception ex) { Log.Warn($"Could not check whether profile {profileId} is running: {ex.Message}"); return false; }
    }

    public static bool AnyRunning(IEnumerable<string> profileIds) => profileIds.Any(IsRunning);

    public static void SignalActivate(string profileId)
    {
        try { if (EventWaitHandle.TryOpenExisting(Profiles.ActivateName(profileId), out var e)) using (e) e.Set(); }
        catch (Exception ex) { Log.Warn($"Activate signal for profile {profileId} failed: {ex.Message}"); }
    }

    /// <summary>Asks one running profile to save and exit, without waiting.</summary>
    public static void SignalExit(string profileId)
    {
        try { if (EventWaitHandle.TryOpenExisting(Profiles.ExitName(profileId), out var e)) using (e) e.Set(); }
        catch (Exception ex) { Log.Warn($"Exit signal for profile {profileId} failed: {ex.Message}"); }
    }

    /// <summary>Asks one running profile to save and exit; true once its lock is gone (or it was not running).</summary>
    public static bool RequestExit(string profileId, TimeSpan timeout) => RequestExit(new[] { profileId }, timeout);

    /// <summary>Asks every listed profile that is running to save and exit; true once none of them holds its lock.</summary>
    public static bool RequestExit(IReadOnlyCollection<string> profileIds, TimeSpan timeout)
    {
        var running = profileIds.Where(IsRunning).ToList();
        if (running.Count == 0) return true;
        foreach (var id in running) SignalExit(id);
        return WaitUntilNoneRunning(running, timeout);
    }

    public static bool WaitUntilNoneRunning(IReadOnlyCollection<string> profileIds, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (!AnyRunning(profileIds)) return true;
            Thread.Sleep(200);
        }
        return !AnyRunning(profileIds);
    }

    /// <summary>Listens for the two signals on a background thread; the callbacks run on that thread.</summary>
    public void Listen(Action onActivate, Action onExit)
    {
        var t = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activate, _exit, _stop.Token.WaitHandle };
            while (true)
            {
                int i = WaitHandle.WaitAny(handles);
                if (i == 0) onActivate();
                else if (i == 1) { onExit(); }
                else return;
            }
        }) { IsBackground = true, Name = "Remindly.SingleInstance" };
        t.Start();
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _mutex.ReleaseMutex(); } catch { /* released on another thread or already gone */ }
        _mutex.Dispose();
        _activate.Dispose();
        _exit.Dispose();
    }
}
