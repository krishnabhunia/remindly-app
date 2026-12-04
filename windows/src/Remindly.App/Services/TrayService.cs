using System.Windows;
using Remindly.Core;
using Remindly.Core.Updates;
using WinForms = System.Windows.Forms;

namespace Remindly.App.Services;

/// <summary>The notification-area icon: open, quick add, check for updates, exit; balloon messages.</summary>
public sealed class TrayService : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ToolStripItem _openItem;
    private bool _hintShown;
    private long? _nextFire;
    private int _waiting;
    private string _iconKey = "";

    public TrayService()
    {
        _icon = new WinForms.NotifyIcon
        {
            Icon = LoadIcon(),
            Visible = true,
            Text = $"Remindly {UpdateService.CurrentDisplayVersion}",
        };
        var menu = new WinForms.ContextMenuStrip();
        _openItem = menu.Items.Add("Open Remindly", null, (_, _) => App.Current.ShowMain());
        menu.Items.Add("New task…", null, (_, _) => App.Current.Dispatcher.BeginInvoke(() =>
        {
            App.Current.ShowMain();
            App.Current.Main.NewItemFromTray();
        }));
        menu.Items.Add("Check for updates", null, (_, _) => App.Current.Dispatcher.BeginInvoke(async () =>
        {
            var r = await (App.Updates?.CheckNowAsync(interactive: true) ?? Task.FromResult<UpdateCheckResult?>(null));
            if (r != null && r.Status != UpdateStatus.UpdateAvailable) Balloon("Remindly", r.Message);
        }));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => App.Current.Dispatcher.BeginInvoke(() => App.Current.ExitApp("tray Exit")));
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => App.Current.ShowMain();
        _icon.BalloonTipClicked += (_, _) => App.Current.ShowMain();
        ProfileHub.Changed += ShowProfile;
        ShowProfile();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>
    /// One icon per open profile. Once a second profile exists each icon carries its profile's colour dot,
    /// and the tooltip and the menu name the profile.
    /// </summary>
    private void ShowProfile()
    {
        try
        {
            var me = ProfileHub.Me;
            var key = ProfileHub.ShowsIdentity ? me.Colour : "";
            if (key != _iconKey)
            {
                var old = _icon.Icon;
                _icon.Icon = key.Length == 0 ? LoadIcon() : WithDot(LoadIcon(), key);
                _iconKey = key;
                try { old?.Dispose(); } catch { }
            }
            _openItem.Text = ProfileHub.ShowsIdentity ? $"Open Remindly — {me.Name}" : "Open Remindly";
            SetTooltip(_nextFire);
        }
        catch (Exception ex) { Log.Error("The tray icon could not show its profile", ex); }
    }

    private static System.Drawing.Icon WithDot(System.Drawing.Icon plain, string colour)
    {
        try
        {
            using var bmp = new System.Drawing.Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var sized = new System.Drawing.Icon(plain, 32, 32)) g.DrawIcon(sized, new System.Drawing.Rectangle(0, 0, 32, 32));
                using var fill = new System.Drawing.SolidBrush(System.Drawing.ColorTranslator.FromHtml(colour));
                using var ring = new System.Drawing.Pen(System.Drawing.Color.White, 2f);
                g.FillEllipse(fill, 16, 16, 14, 14);
                g.DrawEllipse(ring, 16, 16, 14, 14);
            }
            var handle = bmp.GetHicon();
            System.Drawing.Icon dotted;
            try
            {
                using var borrowed = System.Drawing.Icon.FromHandle(handle);
                dotted = (System.Drawing.Icon)borrowed.Clone();
            }
            finally { DestroyIcon(handle); }
            plain.Dispose();
            return dotted;
        }
        catch (Exception ex)
        {
            Log.Warn("Tray icon colour dot: " + ex.Message);
            return plain;
        }
    }

    private static System.Drawing.Icon LoadIcon()
    {
        try
        {
            var s = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))?.Stream;
            if (s != null) return new System.Drawing.Icon(s);
        }
        catch (Exception ex) { Log.Warn("Tray icon: " + ex.Message); }
        return System.Drawing.SystemIcons.Application;
    }

    public void Balloon(string title, string text, bool warning = false)
    {
        try
        {
            _icon.BalloonTipTitle = Profiles.BalloonTitle(title, ProfileHub.List, ProfileHub.Id);
            _icon.BalloonTipText = string.IsNullOrWhiteSpace(text) ? " " : text;
            _icon.BalloonTipIcon = warning ? WinForms.ToolTipIcon.Warning : WinForms.ToolTipIcon.Info;
            _icon.ShowBalloonTip(5000);
        }
        catch (Exception ex) { Log.Warn("Balloon: " + ex.Message); }
    }

    /// <summary>Said once per run when the window is closed to the notification area.</summary>
    public void HintStillRunning()
    {
        if (_hintShown) return;
        _hintShown = true;
        Balloon("Remindly is still running", "Reminders keep working here. Right-click the icon to exit.");
    }

    public void SetTooltip(long? nextFire)
    {
        _nextFire = nextFire;
        var next = nextFire is long n ? $"Next: {Clock.FormatDayTime(n)}" : null;
        // Reminders held back at Windows start-up (popups off, or "Tray badge only") are named until Remindly is opened.
        if (_waiting > 0) next = StartupAlerts.DueCountText(_waiting) + (next == null ? "" : " · " + next);
        _icon.Text = Profiles.TrayText($"Remindly {UpdateService.CurrentDisplayVersion}", ProfileHub.List, ProfileHub.Id, next);
    }

    /// <summary>Start-up reminders that did not pop up: the tray tooltip says "3 reminders due" until the window opens.</summary>
    public void SetWaiting(int count)
    {
        _waiting = Math.Max(0, count);
        SetTooltip(_nextFire);
    }

    public void Dispose()
    {
        ProfileHub.Changed -= ShowProfile;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
