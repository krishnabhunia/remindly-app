using System.Windows;
using System.Windows.Threading;
using Remindly.App.Views;
using Remindly.Core;

namespace Remindly.App.Services;

/// <summary>
/// Windows' stand-in for Android's AlarmManager: every 15 s it walks recurring items back into
/// Active on their day and shows every reminder that became due (once — the key is persisted).
/// After a Windows start the first round follows Settings → Alerts → At Windows startup (approved design SP1):
/// it waits the chosen time, then shows each popup, one summary card, or nothing but a note in the tray.
/// </summary>
public sealed class ReminderService
{
    private const int MaxOpenAlerts = 4;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly List<Window> _open = new();
    /// <summary>Sample cards from Settings: stacked with the rest but never counted against the room real reminders need.</summary>
    private readonly List<Window> _samples = new();
    private bool _startupPending;
    private long _startupRelease;
    /// <summary>The moment this program started: only reminders due by then are the start-up backlog.</summary>
    private long _startupCutoff;

    public ReminderService()
    {
        _timer.Tick += (_, _) => Tick();
        // A profile was added or removed: every profile's fixed column may have moved, so cards on screen follow at once.
        ProfileHub.Changed += Restack;
    }

    /// <param name="windowsStart">This program was started by Windows starting (the Run entry), not by the user.</param>
    public void Start(bool windowsStart = false)
    {
        if (windowsStart)
        {
            var st = AppState.Current;
            _startupPending = true;
            _startupCutoff = st.Now;
            _startupRelease = StartupAlerts.ReleaseAt(st.Now, st.Settings.StartupDelayMinutes);
            Log.Info($"Windows start: reminders wait until {Clock.FormatDayTime(_startupRelease)} ({StartupAlerts.NormalizeMode(st.Settings.StartupPopupMode)}, popups {(st.Settings.StartupPopups ? "on" : "off")})");
        }
        _timer.Start();
        Tick();
    }

    public void Stop()
    {
        ProfileHub.Changed -= Restack;
        _timer.Stop();
        foreach (var w in _open.Concat(_samples).ToList()) { try { w.Close(); } catch { } }
    }

    public bool AnyAlertOpen => _open.Count > 0;

    /// <summary>Login check: closes every open alert. After a set-aside they show records that are no longer on this PC.</summary>
    public void CloseAlerts()
    {
        foreach (var w in _open.Concat(_samples).ToList()) { try { w.Close(); } catch { } }
    }

    public void Tick()
    {
        try
        {
            var state = AppState.Current;
            state.Sweep();
            var muted = new List<string>();
            var due = Reminders.Due(state.Data, state.Now, state.FiredSet(), muted: muted);
            if (muted.Count > 0) { state.MarkFired(muted); Log.Info($"Alerts off on the phone for: {string.Join(", ", muted)}"); }
            if (_startupPending)
            {
                // The backlog: reminders that were already due when Windows started. During the wait it is held back
                // (not marked fired); reminders that come due after the start go through the normal path at once.
                // The backlog is worked out as of the start, so the wait cannot push a reminder past the 24-hour
                // catch-up window; it is still read from the current data, so done, deleted or moved ones drop out.
                var mutedAtStart = new List<string>();
                var backlog = Reminders.Due(state.Data, _startupCutoff, state.FiredSet(), muted: mutedAtStart);
                if (mutedAtStart.Count > 0) state.MarkFired(mutedAtStart);
                (_, due) = StartupAlerts.SplitBacklog(due, _startupCutoff);
                if (state.Now >= _startupRelease)
                {
                    _startupPending = false;
                    if (backlog.Count > 0) ShowStartup(backlog);
                }
            }
            if (due.Count > 0)
            {
                state.MarkFired(due.Select(a => a.Key));
                ShowEach(due);
                Log.Info($"Alerts shown: {string.Join(", ", due.Select(a => a.Key))}");
            }
            App.Tray?.SetTooltip(Reminders.NextFire(state.Data, state.Now));
        }
        catch (Exception ex) { Log.Error("Reminder tick failed", ex); }
    }

    /// <summary>The first round after a Windows start, split the way Settings → Alerts → At Windows startup says.</summary>
    private void ShowStartup(List<DueAlert> due)
    {
        var s = AppState.Current.Settings;
        AppState.Current.MarkFired(due.Select(a => a.Key));
        var plan = StartupAlerts.PlanStartup(s.StartupPopups, s.StartupPopupMode, s.StartupMaxPopups, due.Count);
        Log.Info($"Windows start: {due.Count} reminder(s) due → {plan.Popups} popup(s), {plan.Summarized} in a summary card, tray note {plan.TrayNote}");
        if (plan.TrayNote)
        {
            App.Tray?.SetWaiting(due.Count);
            // "Tray badge only" also says it once in a Windows notification; with popups off it stays quiet.
            if (s.StartupPopups) App.Tray?.Balloon("Remindly", StartupAlerts.DueCountText(due.Count) + " — open Remindly to see them.");
            return;
        }
        CloseSamples();
        foreach (var a in due.Take(plan.Popups)) Show(a);
        if (plan.Summarized > 0) ShowSummary(due.Skip(plan.Popups).ToList());
    }

    /// <summary>One popup per reminder, up to the open-card limit; the tray notes any that did not fit.</summary>
    public void ShowEach(IReadOnlyList<DueAlert> due)
    {
        CloseSamples();
        int room = Math.Max(0, MaxOpenAlerts - _open.Count);
        foreach (var a in due.Take(room)) Show(a);
        if (due.Count > room)
            App.Tray?.Balloon("Remindly", $"{due.Count - room} more reminder(s) are due — open Remindly to see them.");
    }

    /// <summary>
    /// Settings → Reminder popups: a sample card in the chosen layout. Its record id matches nothing, so Done and
    /// Snooze change no data; it is never marked fired and never rings.
    /// </summary>
    public void ShowSample(bool summary)
    {
        long now = AppState.Current.Now;
        DueAlert Sample(int n, string title) => new(AlertKind.ITEM, -n, now, title, "Sample · nothing is changed", "SAMPLE" + n, false);
        if (summary)
            Track(new AlertSummaryWindow(new[] { Sample(1, "Sample: review the weekly report"), Sample(2, "Sample: call the bank"), Sample(3, "Sample: buy groceries") }, UsedBelow()), sample: true);
        else Track(new AlertWindow(Sample(1, "Sample: review the weekly report"), UsedBelow()), sample: true);
    }

    /// <summary>A real reminder is about to show: sample cards make way so they never take its place.</summary>
    private void CloseSamples()
    {
        foreach (var w in _samples.ToList()) { try { w.Close(); } catch { } }
    }

    /// <summary>
    /// The summary card's Show all: opens popups for as many of <paramref name="alerts"/> as there is room for and
    /// returns the ones it opened. The rest are left to the caller (the card keeps them).
    /// </summary>
    public List<DueAlert> ShowWhatFits(IReadOnlyList<DueAlert> alerts, Window? excluding = null)
    {
        // Room among the other cards. When everything fits, the asking card closes and its place is used too;
        // when it does not, the card stays open with the rest, so it keeps one place for itself.
        // A sample card's Show all opens samples, which stay out of the real reminders' room.
        bool sample = excluding != null && _samples.Contains(excluding);
        int room = sample ? MaxOpenAlerts : Math.Max(0, MaxOpenAlerts - _open.Count(w => w != excluding));
        int take = alerts.Count <= room ? alerts.Count : Math.Max(0, room - (excluding != null ? 1 : 0));
        var shown = alerts.Take(take).ToList();
        foreach (var a in shown)
        {
            if (sample) Track(new AlertWindow(a, UsedBelow()), sample: true);
            else Show(a);
        }
        return shown;
    }

    private IEnumerable<IStackedAlert> Stacked() => _open.Concat(_samples).OfType<IStackedAlert>();

    private double UsedBelow() => Stacked().Sum(w => w.StackHeight);

    private void Show(DueAlert a) => Track(new AlertWindow(a, UsedBelow()));

    private void ShowSummary(IReadOnlyList<DueAlert> alerts) => Track(new AlertSummaryWindow(alerts, UsedBelow()));

    private void Track(Window w, bool sample = false)
    {
        var list = sample ? _samples : _open;
        list.Add(w);
        w.Loaded += (_, _) => Restack();
        w.Closed += (_, _) => { list.Remove(w); Restack(); };
        w.Show();
    }

    public void Restack()
    {
        double used = 0;
        foreach (var w in Stacked())
        {
            w.PlaceAt(used);
            used += w.StackHeight;
        }
    }
}
