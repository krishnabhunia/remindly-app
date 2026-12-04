using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Remindly.App.Services;
using Remindly.Core;

namespace Remindly.App.Views;

/// <summary>
/// The reminder card that pops up bottom-right (Android: the notification / full-screen alarm).
/// Ring and Alarm types keep sounding until an action is taken (max 2 minutes).
/// </summary>
public sealed class AlertWindow : Window, IStackedAlert
{
    private readonly DueAlert _alert;
    private SoundPlayer? _player;
    private readonly DispatcherTimer _ringStop = new() { Interval = TimeSpan.FromMinutes(2) };

    public AlertWindow(DueAlert alert, double usedBelow)
    {
        _alert = alert;
        Title = "Remindly reminder";
        Width = 400;
        SizeToContent = SizeToContent.Height;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = true;
        ShowActivated = false;
        Theme.Dress(this, ground: false);

        var state = AppState.Current;
        int snooze = state.Phone.SnoozeMinutes;
        var kindLabel = alert.Kind switch { AlertKind.CALL => "📞 Call-back", AlertKind.SHOPPING_DAY => "🛒 Shopping day", _ => "⏰ Reminder" };

        // The actions, split into the "do it" group (left in layout B) and the "look / leave" group (right in layout B).
        var main = new List<Button>();
        var side = new List<Button>();
        Action? primary = null;
        switch (alert.Kind)
        {
            case AlertKind.ITEM:
                primary = () => Act(() =>
                {
                    if (state.Item(alert.RecordId) is Item i && !i.Done) App.Current.Main.Snack(state.Complete(i));
                });
                main.Add(Ui.Primary("✓ Done", primary));
                main.Add(Ui.Btn($"Snooze {snooze} min", () => Act(() =>
                {
                    if (state.Item(alert.RecordId) is Item i) state.Snooze(i, snooze);
                })));
                side.Add(Ui.Btn("Open", () => Act(() =>
                {
                    if (state.Item(alert.RecordId) is Item i) App.Current.Main.OpenItem(i);
                })));
                break;
            case AlertKind.CALL:
                var call = state.LiveCalls().FirstOrDefault(c => c.Id == alert.RecordId);
                if (call != null)
                {
                    primary = () => Act(() => InstallInfo.OpenUrl("tel:" + CallText.NormalizePhone(call.Number)));
                    main.Add(Ui.Primary("📞 Call", primary));
                    main.Add(Ui.Btn("WhatsApp", () => Act(() => InstallInfo.OpenUrl(CallText.WhatsAppUrl(call.Number, call.Message)))));
                    // Like the item buttons above: act on the record as it is NOW, never on the copy taken when
                    // the alert opened. A call that was set aside or deleted meanwhile is not written back.
                    main.Add(Ui.Btn("✓ Done", () => Act(() =>
                    {
                        if (state.LiveCalls().FirstOrDefault(c => c.Id == alert.RecordId) is CallReminder now && !now.Done)
                            App.Current.Main.Snack(state.CompleteCall(now));
                    })));
                    main.Add(Ui.Btn($"Snooze {snooze} min", () => Act(() =>
                    {
                        if (state.LiveCalls().FirstOrDefault(c => c.Id == alert.RecordId) is CallReminder now) state.SnoozeCall(now, snooze);
                    })));
                }
                break;
            case AlertKind.SHOPPING_DAY:
                primary = () => Act(() => App.Current.Main.OpenList(alert.RecordId));
                main.Add(Ui.Primary("Open list", primary));
                break;
        }
        // Dismiss (approved SP1): closes the card like ✕ does. The reminder is not marked done and stays in the app.
        var dismiss = Ui.Btn("Dismiss", () => Act(() => { }), "Close this reminder. It is not marked done.");
        System.Windows.Automation.AutomationProperties.SetAutomationId(dismiss, "alert-dismiss");
        side.Add(dismiss);

        var layout = PopupLayouts.Normalize(state.Settings.PopupLayout);
        var buttons = AlertParts.Actions(layout, main, side);

        var close = AlertParts.CloseButton(() => Act(() => { }));

        // Keyboard (both layouts; layout B says so on the card): Esc dismisses, Enter runs the main action.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Act(() => { }); }
            // Enter on a focused button (Snooze, Open, Dismiss…) presses that button, not the main action.
            else if (e.Key == System.Windows.Input.Key.Enter && primary != null && e.OriginalSource is not Button) { e.Handled = true; primary(); }
        };

        var body = new StackPanel();
        body.Children.Add(Ui.Columns("*,Auto", Ui.Text(kindLabel, 12, FontWeights.SemiBold, Ui.Res("AccentInkBrush")), close));
        // Profiles (design D3, 3.6): once a second profile exists every reminder card names its profile — "W Work · second.id@gmail.com".
        if (AlertParts.Identity() is UIElement identity)
        {
            body.Children.Add(identity);
            Title = $"Remindly reminder — {ProfileHub.Me.Name}";
        }
        body.Children.Add(Ui.Text(alert.Title, 17, FontWeights.SemiBold));
        if (!string.IsNullOrWhiteSpace(alert.Body)) body.Children.Add(Ui.Sub(alert.Body));
        body.Children.Add(Ui.Sub("Due " + Clock.FormatDayTime(alert.FireAt)));
        body.Children.Add(buttons);
        if (layout == PopupLayouts.Split)
        {
            var keys = Ui.Text("Esc = Dismiss · Enter = " + (alert.Kind == AlertKind.CALL ? "Call" : alert.Kind == AlertKind.SHOPPING_DAY ? "Open list" : "Done"),
                11.5, color: Ui.Res("InkSubtleBrush"));
            keys.HorizontalAlignment = HorizontalAlignment.Right;
            keys.Margin = new Thickness(0, 6, 0, 0);
            body.Children.Add(keys);
        }

        Content = AlertParts.Frame(body);

        Loaded += (_, _) => { PlaceAt(usedBelow); StartSound(); };
        Closed += (_, _) => StopSound();
        _ringStop.Tick += (_, _) => StopSound();
    }

    public double StackHeight { get { UpdateLayout(); return (ActualHeight > 0 ? ActualHeight : 190) + 4; } }

    public void PlaceAt(double usedBelow) => AlertParts.Place(this, usedBelow, 190);

    private void Act(Action a)
    {
        StopSound();
        try { a(); } catch (Exception ex) { Log.Error("Alert action failed", ex); }
        Close();
    }

    private void StartSound()
    {
        if (App.IsSmokeTest) return;
        try
        {
            if (_alert.Ring)
            {
                var wav = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", "Alarm01.wav");
                if (File.Exists(wav))
                {
                    _player = new SoundPlayer(wav);
                    _player.PlayLooping();
                    _ringStop.Start();
                    return;
                }
            }
            SystemSounds.Asterisk.Play();
        }
        catch (Exception ex) { Log.Warn("Alert sound: " + ex.Message); }
    }

    private void StopSound()
    {
        _ringStop.Stop();
        try { _player?.Stop(); _player?.Dispose(); } catch { }
        _player = null;
    }
}
