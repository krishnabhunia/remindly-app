using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Remindly.App.Services;
using Remindly.Core;

namespace Remindly.App.Views;

/// <summary>Design D3 — the profile chip's menu and the small dialogs around profiles.</summary>
public static class ProfileUi
{
    /// <summary>The round colour dot with the profile's initial ("W" for Work).</summary>
    public static Border Dot(Profile p, double size = 22) => new()
    {
        Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = Ui.Hex(p.Colour),
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
        Child = new TextBlock
        {
            Text = Profiles.Initial(p.Name), Foreground = Brushes.White, FontWeight = FontWeights.Bold, FontSize = size * 0.5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        },
    };

    /// <summary>The menu under the profile chip: every profile on this PC, Add profile, Manage profiles.</summary>
    public static ContextMenu Menu(UIElement target)
    {
        ProfileHub.Refresh();
        var list = ProfileHub.List;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        var head = new MenuItem { Header = $"Profiles on this PC · {Profiles.CountLabel(list)}", IsEnabled = false };
        AutomationProperties.SetAutomationId(head, "profile-menu-count");
        menu.Items.Add(head);
        menu.Items.Add(new Separator());
        foreach (var p in list)
        {
            var profile = p;
            bool mine = profile.Id == ProfileHub.Id;
            bool open = ProfileHub.IsOpen(profile.Id);
            var status = Profiles.RowStatus(profile, ProfileHub.Id, open);
            var line = mine ? (string.IsNullOrEmpty(profile.Email) ? "this window ✓" : $"{profile.Email} · this window ✓") + (profile.IsDefault ? " · default" : "")
                : status + (open ? " · Bring to front" : " · Open window");
            // A context menu keeps Windows' own colours in every design, so the row uses the system menu colours too.
            var name = new TextBlock { Text = profile.IsDefault ? profile.Name + "  ★" : profile.Name, FontWeight = FontWeights.SemiBold, Foreground = SystemColors.MenuTextBrush };
            var sub = new TextBlock { Text = line, FontSize = 12, Foreground = SystemColors.GrayTextBrush };
            var item = new MenuItem { Header = Ui.Row(Dot(profile), Ui.Stack(name, sub)) };
            AutomationProperties.SetName(item, $"Profile {profile.Name}, {status}");
            if (!mine) item.Click += (_, _) =>
            {
                if (!ProfileHub.Open(profile.Id)) Ui.Info($"{profile.Name} could not be opened. Details are in the log file.");
            };
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "＋ Add profile…" };
        add.Click += (_, _) => OpenAdd();
        menu.Items.Add(add);
        var manage = new MenuItem { Header = "Manage profiles…" };
        manage.Click += (_, _) => App.Current.Main.OpenProfileSettings();
        menu.Items.Add(manage);
        return menu;
    }

    /// <summary>"＋ Add profile…": the dialog, or "5 of 5 profiles in use" when there is no room.</summary>
    public static void OpenAdd()
    {
        ProfileHub.Refresh();
        if (!Profiles.CanAdd(ProfileHub.List)) { OpenLimit(); return; }
        new AddProfileWindow().Open();
    }

    /// <summary>Dialog 3.2 — the cap.</summary>
    public static void OpenLimit()
    {
        var list = ProfileHub.List;
        var prompt = new PromptWindow("Add profile", $"{Profiles.Max} of {Profiles.Max} profiles in use",
            "This PC can hold five profiles. Remove one you no longer use to add another.\n\n" +
            string.Join("\n", list.Select(p => "•  " + Profiles.IdentityLine(p))),
            primary: "Manage profiles", secondary: "Close");
        if (prompt.Ask()) App.Current.Main.OpenProfileSettings();
    }

    /// <summary>Dialog 3.5 — an update closes and reopens every open profile; asked only when more than one is open.</summary>
    public static bool ConfirmUpdateAll()
    {
        var open = ProfileHub.OpenProfiles();
        if (open.Count < 2) return true;
        var names = Profiles.JoinNames(open.Select(p => p.Name).ToList());
        return new PromptWindow("Update Remindly", "Update with several profiles open",
            $"{names} will save, close, update and reopen. Profiles hidden in the tray come back hidden.",
            primary: "Update now", secondary: "Later").Ask();
    }

    /// <summary>The colour swatches a profile can take; the chosen one is ringed.</summary>
    public static StackPanel Swatches(string selected, Action<string> onPick)
    {
        var row = Ui.Row();
        for (int i = 0; i < Profiles.Palette.Length; i++)
        {
            var colour = Profiles.Palette[i];
            var swatch = new RadioButton
            {
                GroupName = "profile-colour", IsChecked = string.Equals(colour, selected, StringComparison.OrdinalIgnoreCase),
                Margin = new Thickness(0, 0, 14, 0), VerticalContentAlignment = VerticalAlignment.Center,
                Content = Ui.Row(new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), Background = Ui.Hex(colour), Margin = new Thickness(0, 0, 6, 0) },
                    Ui.Text(Profiles.PaletteNames[i], 13, wrap: false)),
            };
            AutomationProperties.SetName(swatch, "Colour " + Profiles.PaletteNames[i]);
            swatch.Checked += (_, _) => onPick(colour);
            row.Children.Add(swatch);
        }
        return row;
    }
}

/// <summary>Dialog 3.1 — Add profile: name, colour, "Start this profile with Windows" (off), Create and open.</summary>
public sealed class AddProfileWindow : EditorWindow
{
    private readonly TextBox _name = new() { MaxLength = Profiles.MaxNameLength };
    private readonly CheckBox _start = new() { Content = "Start this profile with Windows", Margin = new Thickness(0, 14, 0, 0) };
    private string _colour;

    public AddProfileWindow() : base("Add profile", 480)
    {
        var list = ProfileHub.List;
        _colour = Profiles.NextColour(list);
        Form.Children.Add(Ui.Sub($"Profiles on this PC · {Profiles.CountLabel(list)}. Each profile is its own window with its own Google ID and its own data."));
        Field("Name", _name);
        Field("Colour", ProfileUi.Swatches(_colour, c => _colour = c));
        _start.IsChecked = false;
        Form.Children.Add(_start);
        var note = Ui.Sub("Opens an empty window. Sign in there; the browser lets you choose the other ID.");
        note.Margin = new Thickness(0, 12, 0, 0);
        Form.Children.Add(note);
        AddButtons("Create and open");
        Loaded += (_, _) => _name.Focus();
    }

    protected override bool Save()
    {
        var r = ProfileHub.Add(_name.Text, _colour, _start.IsChecked == true);
        if (!r.Ok || r.Profile == null) { ShowWarning(r.Error ?? "The profile could not be created."); return false; }
        if (!App.IsSmokeTest && !ProfileHub.Open(r.Profile.Id))
            Ui.Info($"{r.Profile.Name} was created but its window could not be opened. Open it from the profile menu.");
        return true;
    }
}

/// <summary>Settings → Profiles → Rename.</summary>
public sealed class RenameProfileWindow : EditorWindow
{
    private readonly Profile _profile;
    private readonly TextBox _name = new() { MaxLength = Profiles.MaxNameLength };

    public RenameProfileWindow(Profile profile) : base("Rename profile", 440)
    {
        _profile = profile;
        _name.Text = profile.Name;
        Field("Name", _name);
        Form.Children.Add(Ui.Sub("Only the name changes. The profile keeps its data, its Google ID and its folder."));
        AddButtons("Save");
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
    }

    protected override bool Save()
    {
        var r = ProfileHub.Rename(_profile.Id, _name.Text);
        if (!r.Ok) { ShowWarning(r.Error); return false; }
        return true;
    }
}

/// <summary>
/// Design D1 (2.24.0) — removing a profile: any profile, the first one and this window's too. When it is the default
/// profile and others remain, the user picks the new default (the first other one pre-selected). When it is the last
/// profile, Remindly starts again with one new empty profile.
/// </summary>
public sealed class RemoveProfileWindow : EditorWindow
{
    private readonly Profile _profile;
    private readonly List<(RadioButton Button, Profile Profile)> _choices = new();

    public RemoveProfileWindow(Profile profile) : base("Remove profile", 500)
    {
        _profile = profile;
        var list = ProfileHub.List;
        bool mine = profile.Id == ProfileHub.Id;
        bool last = list.Count == 1;
        var account = string.IsNullOrEmpty(profile.Email) ? "" : $" ({profile.Email})";
        Form.Children.Add(Ui.Text($"Remove the profile {profile.Name}{account}?", 15, FontWeights.SemiBold));
        string what = last
            ? $"{profile.Name} is the only profile on this PC. Removing it signs it out and keeps its folder in profiles\\_removed\\ for 30 days."
            : (profile.IsDefault ? $"{profile.Name} is the default profile" + (mine ? " and this window" : "") + ". " : mine ? "This is the profile of this window. " : "")
              + "Its window closes, it is signed out, and its folder is kept in profiles\\_removed\\ for 30 days.";
        Form.Children.Add(Ui.Sub(what + " The Google account and its cloud data are not touched."));
        if (last)
            Form.Children.Add(Ui.Sub($"Remindly then starts again with one new empty profile called \"{Profiles.FreshName}\", not signed in."));
        else if (profile.IsDefault)
        {
            Field("New default profile", new Border());
            var next = Profiles.NextDefault(list, profile.Id);
            foreach (var other in list.Where(p => p.Id != profile.Id))
            {
                var label = string.IsNullOrEmpty(other.Email) ? other.Name : $"{other.Name} · {other.Email}";
                var rb = new RadioButton { Content = Ui.Row(ProfileUi.Dot(other, 18), Ui.Text(label, 13.5, wrap: false)), GroupName = "new-default",
                    IsChecked = other.Id == next?.Id, Margin = new Thickness(0, 4, 0, 4) };
                AutomationProperties.SetName(rb, $"Make {other.Name} the default profile");
                _choices.Add((rb, other));
                Form.Children.Add(rb);
            }
            if (mine) Form.Children.Add(Ui.Sub("After removing, the new default profile opens in place of this window."));
        }
        else if (mine)
            Form.Children.Add(Ui.Sub($"After removing, the default profile ({Profiles.DefaultOf(list).Name}) opens in place of this window."));
        AddButtons(last ? "Remove and start empty" : $"Remove {profile.Name}");
    }

    /// <summary>True once the profile is gone (or, for this window, the hand-over has started).</summary>
    public bool Removed { get; private set; }

    protected override bool Save()
    {
        var newDefault = _choices.FirstOrDefault(c => c.Button.IsChecked == true).Profile?.Id;
        var error = ProfileHub.Remove(_profile.Id, newDefault);
        if (error != null) { ShowWarning(error); return false; }
        Removed = true;
        return true;
    }
}

/// <summary>A small two-button question in Remindly's own look (the limit and the update-all dialogs).</summary>
public sealed class PromptWindow : Window
{
    private bool _accepted;

    public PromptWindow(string title, string heading, string body, string primary, string secondary)
    {
        Title = title;
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Theme.Dress(this);
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        if (Application.Current.MainWindow is { IsVisible: true } owner && owner != this) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var yes = Ui.Primary(primary, () => { _accepted = true; Close(); });
        yes.Margin = new Thickness(8, 0, 0, 0);
        AutomationProperties.SetAutomationId(yes, "prompt-primary");
        var no = Ui.Btn(secondary, Close);
        no.IsCancel = true;
        AutomationProperties.SetAutomationId(no, "prompt-secondary");
        var buttons = Ui.Row(no, yes);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Margin = new Thickness(0, 18, 0, 0);
        var text = Ui.Text(body, 14);
        text.Margin = new Thickness(0, 8, 0, 0);
        Content = new StackPanel { Margin = new Thickness(22, 18, 22, 18), Children = { Ui.Text(heading, 17, FontWeights.SemiBold), text, buttons } };
    }

    /// <summary>True when the primary button was chosen. In the smoke test the window is only shown, never waited on.</summary>
    public bool Ask()
    {
        if (App.IsSmokeTest) { Show(); return false; }
        ShowDialog();
        return _accepted;
    }
}
