using System.Windows;
using System.Windows.Controls;
using Remindly.App.Services;
using Remindly.Core;

namespace Remindly.App.Views;

/// <summary>
/// One reading of what a share can hold: the name for the optional heading, the shareable tasks already in the
/// page's order, and how many Personal tasks were left out. Taken when the menu or window opens; never written back.
/// </summary>
internal sealed record TaskShareSource(string Name, List<Item> Items, int Hidden)
{
    public static TaskShareSource From(string name, IEnumerable<Item> scoped, Tab tab, bool insideTaskList)
    {
        var all = scoped.ToList();
        var ordered = TaskShare.Order(TaskShare.Shareable(all), AppState.Current.Phone.Sort(tab), tab, insideTaskList);
        return new(name, ordered, TaskShare.Hidden(all));
    }

    /// <summary>A task list by id (0 = Unsorted), for the Lists page where the list is not open.</summary>
    public static TaskShareSource ForList(long listId)
    {
        var state = AppState.Current;
        var lists = state.Settings.TaskLists;
        var name = listId == TaskLists.UnsortedId ? "Unsorted"
            : TaskLists.Live(lists).FirstOrDefault(l => l.Id == listId)?.Name ?? "List";
        return From(name, TaskLists.Members(state.Data.Items, listId, lists), Tab.TASKS, insideTaskList: true);
    }

    public int Count(bool done) => Items.Count(i => i.Done == done);
}

/// <summary>
/// Copy, WhatsApp and e-mail for a task list's text. Every path is guarded: when an app cannot be opened or the
/// list is too long for a link, the text is copied instead and the message says so. Failures are logged.
/// </summary>
internal static class TaskShareActions
{
    /// <summary>The last text handed to the clipboard and the last link handed to Windows (read by the UI smoke test).</summary>
    internal static string? LastText { get; private set; }
    internal static string? LastUrl { get; private set; }

    private static void Snack(string message) => App.Current.Main.Snack(message);

    public static bool Copy(string text)
    {
        LastText = text;
        try { Clipboard.SetText(text.Replace("\r\n", "\n").Replace("\n", "\r\n")); return true; }
        catch (Exception ex) { Log.Error("Share: the clipboard could not be written", ex); return false; }
    }

    /// <summary>The one-click Copy lines and Ctrl+Shift+C: the Settings switches decide the line format.</summary>
    public static void QuickCopy(TaskShareSource source, TaskShareScope scope, bool namesOnly = false) => QuickCopy(() => source, scope, namesOnly);

    /// <summary>Reads the list inside the guard, so a failure while reading it is reported and logged too.</summary>
    public static void QuickCopy(Func<TaskShareSource> read, TaskShareScope scope, bool namesOnly = false)
    {
        try
        {
            var source = read();
            var opts = TaskShare.OptsOf(AppState.Current.Settings);
            if (namesOnly) opts = opts with { Status = false };
            var rows = TaskShare.Pick(source.Items, scope);
            if (rows.Count == 0) { Snack(TaskShare.NothingMessage(scope, source.Hidden)); return; }
            Snack(Copy(TaskShare.Text(source.Name, rows, opts))
                ? TaskShare.CopiedMessage(rows.Count, source.Hidden)
                : "The clipboard is busy, so nothing was copied. Try again in a moment.");
        }
        catch (Exception ex)
        {
            Log.Error("Share: quick copy failed", ex);
            Snack("The list could not be copied. Nothing was changed.");
        }
    }

    private static bool Open(string url)
    {
        LastUrl = url;
        return App.IsSmokeTest || InstallInfo.TryOpenUrl(url);   // the UI test never starts a browser or a mail app
    }

    /// <param name="app">The app's name at the start of a sentence.</param>
    /// <param name="inText">The same name inside a sentence.</param>
    private static void Send(string app, string inText, string? url, string text)
    {
        if (url != null && Open(url)) { Snack($"{app} is opening with the list."); return; }
        bool copied = Copy(text);
        Log.Warn(url == null ? $"Share: the list is too long for a link to {inText}; copied instead ({copied})"
            : $"Share: {inText} could not be opened; copied instead ({copied})");
        Snack(!copied ? $"{app} could not be opened and the clipboard is busy. Use Copy and paste the list yourself."
            : url == null ? $"This list is too long to hand to {inText} directly, so it was copied. Open {inText} and paste it (Ctrl+V)."
            : $"{app} could not be opened, so the list was copied. Paste it where you need it (Ctrl+V).");
    }

    public static void WhatsApp(string text) => Send("WhatsApp", "WhatsApp", TaskShare.WhatsAppUrl(text), text);

    public static void Mail(string subject, string text) => Send("Your mail app", "your mail app", TaskShare.MailUrl(subject, text), text);
}

/// <summary>
/// The Share window for a task list (design remindly-2.22.0.D1, screen W2): what to share (Full list, Active, Done,
/// Choose items), three line switches, a live preview of the exact text, then Copy, WhatsApp and E-mail.
/// It only reads the list.
/// </summary>
public sealed class TaskShareWindow : EditorWindow
{
    private readonly TaskShareSource _source;
    private TaskShareScope _scope;
    private readonly HashSet<long> _picked;
    private readonly Dictionary<TaskShareScope, RadioButton> _chips = new();
    private readonly Dictionary<long, CheckBox> _boxes = new();
    private readonly StackPanel _pickArea = new() { Visibility = Visibility.Collapsed };
    private readonly CheckBox _status = new() { Content = "Show status (\" - Done\" / \" - Active\")", Margin = new Thickness(0, 2, 18, 2) };
    private readonly CheckBox _heading = new() { Content = "List name on top", Margin = new Thickness(0, 2, 18, 2) };
    private readonly CheckBox _numbers = new() { Content = "Number the lines", Margin = new Thickness(0, 2, 0, 2) };
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 190,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
    };
    private readonly TextBlock _note = Ui.Sub("");
    private readonly Button _copy, _whatsApp, _mail;

    internal static void OpenFor(TaskShareSource source, TaskShareScope scope) => OpenFor(() => source, scope);

    internal static void OpenFor(Func<TaskShareSource> read, TaskShareScope scope)
    {
        try { new TaskShareWindow(read(), scope).Open(); }
        catch (Exception ex)
        {
            Log.Error("Share: the Share window could not be opened", ex);
            App.Current.Main.Snack("The Share window could not be opened. Nothing was changed.");
        }
    }

    private TaskShareWindow(TaskShareSource source, TaskShareScope scope) : base("Share the list · " + source.Name, 600)
    {
        _source = source;
        _scope = scope;
        _picked = source.Items.Select(i => i.Id).ToHashSet();   // Choose items starts with every item ticked
        MinWidth = 520;
        MaxHeight = Math.Min(MaxHeight, TaskShare.MaxWindowHeight(SystemParameters.WorkArea.Height));

        var chips = new WrapPanel();
        string group = "taskShareScope" + Guid.NewGuid().ToString("N");
        foreach (var (kind, id, label) in new[] { (TaskShareScope.All, "all", "Full list"), (TaskShareScope.Active, "active", "Active only"),
                     (TaskShareScope.Done, "done", "Done only"), (TaskShareScope.Custom, "custom", "Choose items") })
        {
            var chip = WorkspaceUi.Identify(Ui.Chip("", group, kind == scope, () => Choose(kind)), "task-share-scope-" + id, label);
            chip.Margin = new Thickness(0, 0, 6, 6);
            _chips[kind] = chip;
            chips.Children.Add(chip);
        }
        Field("What to share", chips);

        var list = new StackPanel();
        foreach (var item in source.Items)
        {
            var status = item.Done
                ? Ui.Pill(TaskShare.DoneWord, Ui.Res("SuccessBrush"), Ui.Res("SuccessSoftBrush"), 11.5, FontWeights.Bold)
                : Ui.Pill(TaskShare.ActiveWord, Ui.Res("AccentInkBrush"), Ui.Res("AccentSoftBrush"), 11.5, FontWeights.Bold);
            status.Margin = new Thickness(8, 0, 0, 0);
            var title = TaskShare.Title(item);
            var box = WorkspaceUi.Identify(new CheckBox
            {
                IsChecked = true, Margin = new Thickness(4, 3, 4, 3),
                Content = Ui.Row(Ui.Text(title, 14, wrap: false), status),
            }, $"task-share-pick-{item.Id}", "Include " + title);
            long id = item.Id;
            box.Click += (_, _) => { if (box.IsChecked == true) _picked.Add(id); else _picked.Remove(id); Render(); };
            _boxes[id] = box;
            list.Children.Add(box);
        }
        var picker = new Border
        {
            BorderBrush = Ui.Res("BorderBrush"), BorderThickness = new Thickness(1), CornerRadius = Ui.ControlRadius, Padding = new Thickness(4),
            Child = new ScrollViewer { Content = list, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
        var quick = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        quick.Children.Add(Ui.Sub("Tick: "));
        foreach (var (label, id, keep) in new (string, string, Func<Item, bool>)[]
                 { ("All", "all", _ => true), ("None", "none", _ => false), ("Active", "active", i => !i.Done), ("Done", "done", i => i.Done) })
        {
            if (quick.Children.Count > 1) quick.Children.Add(Ui.Sub(" · "));
            var link = WorkspaceUi.Link("task-share-pick-" + id, "Tick " + label, label, () => Tick(keep), 12.5);
            link.Foreground = Ui.Res("AccentBrush");
            quick.Children.Add(link);
        }
        _pickArea.Children.Add(new TextBlock { Text = "Tick the items to include", Style = (Style)Application.Current.Resources["FieldLabel"] });
        _pickArea.Children.Add(picker);
        _pickArea.Children.Add(quick);
        Form.Children.Add(_pickArea);

        var opts = TaskShare.OptsOf(AppState.Current.Settings);
        _status.IsChecked = opts.Status; _heading.IsChecked = opts.Heading; _numbers.IsChecked = opts.Numbers;
        var lines = new WrapPanel();
        foreach (var (box, id) in new[] { (_status, "status"), (_heading, "heading"), (_numbers, "numbers") })
        {
            WorkspaceUi.Identify(box, "task-share-" + id, box.Content.ToString()!);
            box.Click += (_, _) => Render();
            lines.Children.Add(box);
        }
        Field("Each line", lines);

        _preview.SetResourceReference(FontFamilyProperty, "MonoFont");
        WorkspaceUi.Identify(_preview, "task-share-preview", "Preview of the shared text");
        Field("Preview · exactly what is shared or copied", _preview);
        WorkspaceUi.Identify(_note, "task-share-note", "Share summary");
        _note.Margin = new Thickness(0, 5, 0, 0);
        Form.Children.Add(_note);

        _mail = WorkspaceUi.Identify(Ui.Btn("✉ E-mail", () => Act(text => TaskShareActions.Mail(_source.Name, text)),
            "Opens your mail app with the list as the message"), "task-share-mail", "Share by e-mail");
        _whatsApp = WorkspaceUi.Identify(Ui.Btn("💬 WhatsApp", () => Act(TaskShareActions.WhatsApp),
            "Opens WhatsApp with the list filled in; you pick the chat"), "task-share-whatsapp", "Share to WhatsApp");
        _copy = AddButtonsCancelLeft("Copy", "Copy the text, then paste it anywhere (Ctrl+Enter)", _mail, _whatsApp);

        Loaded += (_, _) => { ShowPicker(); Render(); KeepLowerQuarterClear(); };
        // Without a visible owner (Remindly in the tray) Windows picks the position itself, and WPF only reports it
        // after Loaded. Apply the rule when the window first lands; after the first draw a move is the user's own.
        LocationChanged += (_, _) => { if (!_settled) KeepLowerQuarterClear(); };
        ContentRendered += (_, _) => { _renderedOnce = true; KeepLowerQuarterClear(); _settled = true; };
        SizeChanged += (_, _) => KeepLowerQuarterClear();
    }

    private TaskShareOpts Opts() => TaskShare.OptsOf(AppState.Current.Settings) with
    {
        Status = _status.IsChecked == true, Heading = _heading.IsChecked == true, Numbers = _numbers.IsChecked == true,
    };

    private List<Item> Rows() => TaskShare.Pick(_source.Items, _scope, _picked);

    private void Choose(TaskShareScope scope)
    {
        _scope = scope;
        ShowPicker();
        Render();
    }

    private void ShowPicker()
    {
        bool custom = _scope == TaskShareScope.Custom;
        _pickArea.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        _preview.Height = custom ? 120 : 190;   // the picker takes the room; the preview scrolls
    }

    private void Tick(Func<Item, bool> keep)
    {
        _picked.Clear();
        foreach (var item in _source.Items)
        {
            bool on = keep(item);
            if (on) _picked.Add(item.Id);
            if (_boxes.TryGetValue(item.Id, out var box)) box.IsChecked = on;
        }
        Render();
    }

    private void Render()
    {
        try
        {
            int total = _source.Items.Count;
            _chips[TaskShareScope.All].Content = $"Full list · {total}";
            _chips[TaskShareScope.Active].Content = $"Active · {_source.Count(done: false)}";
            _chips[TaskShareScope.Done].Content = $"Done · {_source.Count(done: true)}";
            _chips[TaskShareScope.Custom].Content = $"Choose items · {_picked.Count} of {total}";
            var rows = Rows();
            bool empty = rows.Count == 0;
            _preview.Text = TaskShare.Text(_source.Name, rows, Opts());
            _copy.IsEnabled = _whatsApp.IsEnabled = _mail.IsEnabled = !empty;
            _note.Text = empty ? TaskShare.NothingMessage(_scope, _source.Hidden) : TaskShare.Summary(rows, _source.Hidden);
            _note.Foreground = Ui.Res(empty ? "DangerBrush" : "InkSubtleBrush");
            ShowWarning(null);
        }
        catch (Exception ex)
        {
            Log.Error("Share: the preview could not be built", ex);
            _preview.Text = "";
            _copy.IsEnabled = _whatsApp.IsEnabled = _mail.IsEnabled = false;
            _note.Text = "The preview could not be built. Close this window and try again.";
        }
    }

    /// <summary>WhatsApp and E-mail: hand over the previewed text, then close. An empty result does nothing.</summary>
    private void Act(Action<string> send)
    {
        if (Rows().Count == 0) return;
        try { send(_preview.Text); }
        catch (Exception ex)
        {
            Log.Error("Share: sending the list failed", ex);
            ShowWarning("That did not work. Use Copy and paste the list instead.");
            return;
        }
        AcceptAndClose();
    }

    /// <summary>The primary action: Copy. The window closes and the main window confirms how many lines were copied.</summary>
    protected override bool Save()
    {
        var rows = Rows();
        if (rows.Count == 0) { ShowWarning(TaskShare.NothingMessage(_scope, _source.Hidden)); return false; }
        if (!TaskShareActions.Copy(_preview.Text))
        {
            ShowWarning("The clipboard is busy, so nothing was copied. Try again in a moment.");
            return false;
        }
        App.Current.Main.Snack(TaskShare.CopiedMessage(rows.Count, _source.Hidden));
        return true;
    }

    // _settled: the first draw is done, so later moves are the user's. _renderedOnce: the window has been drawn.
    private bool _settled, _renderedOnce;

    /// <summary>
    /// The 25% rule: the window ends above the lower quarter of the screen. Only applied on the main display,
    /// whose work area Windows reports here; on another display the window stays where Windows centred it.
    /// </summary>
    private void KeepLowerQuarterClear()
    {
        try
        {
            var work = SystemParameters.WorkArea;
            if (ActualHeight <= 0) return;
            if (double.IsNaN(Top) || double.IsNaN(Left))
            {
                // Position not known yet: once drawn, place it ourselves (centred across, clear of the lower quarter).
                if (!IsVisible || !_renderedOnce) return;
                Left = work.Left + Math.Max(0, (work.Width - ActualWidth) / 2);
                Top = TaskShare.ClearTop(work.Top + Math.Max(0, (work.Height - ActualHeight) / 2), ActualHeight, work.Top, work.Height);
                return;
            }
            if (Left < work.Left - 1 || Left >= work.Right || Top < work.Top - 1 || Top >= work.Bottom) return;
            double top = TaskShare.ClearTop(Top, ActualHeight, work.Top, work.Height);
            if (Math.Abs(top - Top) >= 1) Top = top;
        }
        catch (Exception ex) { Log.Warn("Share: window placement skipped: " + ex.Message); }
    }
}
