using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Remindly.App.Services;
using Remindly.Core;

namespace Remindly.App.Views;

/// <summary>A reminder card that the reminder service stacks in the bottom-right corner.</summary>
public interface IStackedAlert
{
    /// <summary>Moves the card so its bottom sits <paramref name="usedBelow"/> pixels above the work area's bottom edge.</summary>
    void PlaceAt(double usedBelow);

    /// <summary>The card's height plus the gap to the next card.</summary>
    double StackHeight { get; }
}

/// <summary>Pieces shared by the reminder popup and the start-up summary card (approved design SP1).</summary>
public static class AlertParts
{
    /// <summary>
    /// The card's ✕: a 32 × 32 target (was a small glyph) that turns red under the mouse, so it is easy to find and hit.
    /// </summary>
    public static Button CloseButton(Action onClick)
    {
        var b = Ui.IconBtn("✕", onClick, "Dismiss");
        b.Width = 32;
        b.Height = 32;
        b.Padding = new Thickness(0);
        b.FontSize = 16;
        b.HorizontalAlignment = HorizontalAlignment.Right;
        b.VerticalAlignment = VerticalAlignment.Top;
        b.Background = Ui.Res("HoverBrush");
        b.MouseEnter += (_, _) => { b.Background = Ui.Res("DangerBrush"); b.Foreground = Brushes.White; };
        b.MouseLeave += (_, _) => { b.Background = Ui.Res("HoverBrush"); b.ClearValue(Control.ForegroundProperty); };
        System.Windows.Automation.AutomationProperties.SetAutomationId(b, "alert-close");
        System.Windows.Automation.AutomationProperties.SetName(b, "Close");
        return b;
    }

    /// <summary>
    /// Layout A (<see cref="PopupLayouts.Row"/>): every button in one row, Dismiss last.
    /// Layout B (<see cref="PopupLayouts.Split"/>): the main actions on the left, Open and Dismiss on the right, under a divider.
    /// </summary>
    public static FrameworkElement Actions(string layout, IReadOnlyList<Button> main, IReadOnlyList<Button> side)
    {
        if (PopupLayouts.Normalize(layout) == PopupLayouts.Row)
        {
            var row = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            foreach (var b in main.Concat(side)) { b.Margin = new Thickness(0, 0, 6, 6); row.Children.Add(b); }
            return row;
        }
        var left = new WrapPanel();
        foreach (var b in main) { b.Margin = new Thickness(0, 0, 6, 6); left.Children.Add(b); }
        var right = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var b in side) { b.Margin = new Thickness(6, 0, 0, 6); right.Children.Add(b); }
        var dock = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(right, Dock.Right);
        dock.Children.Add(right);
        dock.Children.Add(left);
        return new Border
        {
            BorderBrush = Ui.Res("BorderBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 12, 0, 0),
            Padding = new Thickness(0, 10, 0, 0),
            Child = dock,
        };
    }

    /// <summary>
    /// Stacks a card upwards from the bottom-right corner of the work area. Each open profile is its own program, so
    /// each gets its own column (the first on the right, the next to its left) and two profiles never cover each other.
    /// The column is the profile's fixed place in the list of profiles, so opening or closing another profile never
    /// moves a column onto a card that is showing.
    /// </summary>
    public static void Place(Window w, double usedBelow, double fallbackHeight)
    {
        var wa = SystemParameters.WorkArea;
        w.UpdateLayout();
        double h = w.ActualHeight > 0 ? w.ActualHeight : fallbackHeight;
        var (column, columns) = ProfileHub.AlertColumns();
        w.Left = Profiles.AlertLeft(wa.Left, wa.Right, w.Width, column, columns);
        w.Top = Math.Max(wa.Top, wa.Bottom - usedBelow - h - 12);
    }

    /// <summary>The card frame every reminder window uses.</summary>
    public static Border Frame(UIElement body) => new()
    {
        Background = Ui.Res("CardBrush"),
        BorderBrush = Ui.Res("AccentBrush"),
        BorderThickness = new Thickness(2),
        CornerRadius = new CornerRadius(12),
        Padding = new Thickness(16, 10, 12, 14),
        Margin = new Thickness(8),
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.25 },
        Child = body,
    };

    /// <summary>The "W Work · second.id@gmail.com" line once a second profile exists (design D3).</summary>
    public static UIElement? Identity()
    {
        if (!ProfileHub.ShowsIdentity) return null;
        var me = ProfileHub.Me;
        var line = Ui.Text(Profiles.IdentityLine(me), 12.5, FontWeights.SemiBold, wrap: false);
        var identity = Ui.Row(ProfileUi.Dot(me, 18), line);
        identity.Margin = new Thickness(0, 0, 0, 6);
        System.Windows.Automation.AutomationProperties.SetAutomationId(identity, "alert-profile");
        System.Windows.Automation.AutomationProperties.SetName(identity, "Profile " + Profiles.IdentityLine(me));
        return identity;
    }

    /// <summary>
    /// Marks one reminder done, acting on the record as it is NOW (never the copy taken when the card opened).
    /// A shopping day has nothing to complete: its list opens instead. Returns false when nothing was there.
    /// </summary>
    public static bool Complete(DueAlert a)
    {
        var state = AppState.Current;
        switch (a.Kind)
        {
            case AlertKind.ITEM:
                if (state.Item(a.RecordId) is Item i && !i.Done) { App.Current.Main.Snack(state.Complete(i)); return true; }
                return false;
            case AlertKind.CALL:
                if (state.LiveCalls().FirstOrDefault(c => c.Id == a.RecordId) is CallReminder now && !now.Done)
                { App.Current.Main.Snack(state.CompleteCall(now)); return true; }
                return false;
            default:
                App.Current.Main.OpenList(a.RecordId);
                return true;
        }
    }

    public static bool CanSnooze(DueAlert a) => a.Kind is AlertKind.ITEM or AlertKind.CALL;

    public static void Snooze(DueAlert a, int minutes)
    {
        var state = AppState.Current;
        if (a.Kind == AlertKind.ITEM && state.Item(a.RecordId) is Item i) state.Snooze(i, minutes);
        else if (a.Kind == AlertKind.CALL && state.LiveCalls().FirstOrDefault(c => c.Id == a.RecordId) is CallReminder c) state.SnoozeCall(c, minutes);
    }
}

/// <summary>
/// Windows start-up (approved design SP1, "One summary card"): one card listing the reminders that were due when
/// Windows started, each with its own Done, plus Show all, Snooze all and Dismiss all. Dismissing leaves every
/// reminder as it is (not done), exactly like ✕ on a single popup.
/// </summary>
public sealed class AlertSummaryWindow : Window, IStackedAlert
{
    private const int MaxRows = 8;
    private readonly List<DueAlert> _left;
    private readonly StackPanel _rows = new();
    private readonly TextBlock _heading;

    public AlertSummaryWindow(IReadOnlyList<DueAlert> alerts, double usedBelow)
    {
        _left = alerts.ToList();
        Title = "Remindly reminders";
        Width = 440;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = true;
        ShowActivated = false;
        Theme.Dress(this, ground: false);
        System.Windows.Automation.AutomationProperties.SetAutomationId(this, "alert-summary");

        var state = AppState.Current;
        int snooze = state.Phone.SnoozeMinutes;
        _heading = Ui.Text("", 16, FontWeights.SemiBold);
        var body = new StackPanel();
        body.Children.Add(Ui.Columns("*,Auto", Ui.Row(Ui.Text("🔔", 15), _heading), AlertParts.CloseButton(Close)));
        if (AlertParts.Identity() is UIElement id) body.Children.Add(id);
        if (_left.Count > 0)
            body.Children.Add(Ui.Sub("Due since " + Clock.FormatDayTime(_left.Min(a => a.FireAt)) + " · waiting since Windows started"));
        _rows.Margin = new Thickness(0, 6, 0, 0);
        // Long titles or notes can make the rows taller than the screen: they scroll, and the buttons below always show.
        body.Children.Add(new ScrollViewer
        {
            Content = _rows,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(160, SystemParameters.WorkArea.Height - 240),
        });

        var showAll = Ui.Primary("Show all", () =>
        {
            // As many popups as there is room for; any that do not fit stay on this card (they were already marked
            // shown, so this card is the only place they can still be acted on).
            var shown = App.Reminders?.ShowWhatFits(_left, excluding: this) ?? new List<DueAlert>();
            foreach (var a in shown) _left.Remove(a);
            if (_left.Count == 0) Close(); else { Rebuild(); App.Reminders?.Restack(); }
        }, "Open each reminder as its own popup");
        var snoozeAll = Ui.Btn($"Snooze all {snooze} min", () =>
        {
            // A shopping day cannot be snoozed: it stays on the card instead of being lost.
            foreach (var a in _left.Where(AlertParts.CanSnooze).ToList())
            {
                Try(() => AlertParts.Snooze(a, snooze));
                _left.Remove(a);
            }
            if (_left.Count == 0) Close(); else { Rebuild(); App.Reminders?.Restack(); }
        }, "Snoozes tasks and call-backs. Shopping days stay on the card.");
        var dismissAll = Ui.Btn("Dismiss all", Close, "Close this card. Nothing is marked done.");
        System.Windows.Automation.AutomationProperties.SetAutomationId(dismissAll, "alert-dismiss-all");
        body.Children.Add(AlertParts.Actions(PopupLayouts.Split, new[] { showAll }, new[] { snoozeAll, dismissAll }));

        Content = AlertParts.Frame(body);
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
        Rebuild();
        Loaded += (_, _) =>
        {
            PlaceAt(usedBelow);
            if (!App.IsSmokeTest) try { SystemSounds.Asterisk.Play(); } catch { }
        };
    }

    private void Rebuild()
    {
        _heading.Text = StartupAlerts.DueCountText(_left.Count);
        _rows.Children.Clear();
        foreach (var a in _left.Take(MaxRows))
        {
            var alert = a;
            var text = new StackPanel();
            text.Children.Add(Ui.Text(alert.Title, 13.5, FontWeights.SemiBold));
            if (!string.IsNullOrWhiteSpace(alert.Body)) text.Children.Add(Ui.Sub(alert.Body));
            var btn = Ui.Btn(alert.Kind == AlertKind.SHOPPING_DAY ? "Open" : "✓ Done", () =>
            {
                Try(() => AlertParts.Complete(alert));
                _left.Remove(alert);
                if (_left.Count == 0) Close(); else { Rebuild(); App.Reminders?.Restack(); }
            });
            btn.Margin = new Thickness(8, 0, 0, 0);
            var row = new Border
            {
                BorderBrush = Ui.Res("BorderBrush"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 7, 0, 7),
                Child = Ui.Columns("*,Auto", text, btn),
            };
            _rows.Children.Add(row);
        }
        if (_left.Count > MaxRows)
            _rows.Children.Add(Ui.Sub($"+{_left.Count - MaxRows} more — Show all opens them."));
    }

    private static void Try(Action a)
    {
        try { a(); } catch (Exception ex) { Log.Error("Summary card action failed", ex); }
    }

    public double StackHeight { get { UpdateLayout(); return (ActualHeight > 0 ? ActualHeight : 260) + 4; } }

    public void PlaceAt(double usedBelow) => AlertParts.Place(this, usedBelow, 260);
}
