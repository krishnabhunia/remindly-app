using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Remindly.App.Views;
using Remindly.Core;

namespace Remindly.App.Services;

/// <summary>Existing isolated Windows UI smoke test, including the approved R1 interaction checks.</summary>
public static class SmokeTest
{
    private static string _dir = "";
    private static readonly List<string> Report = new();
    private static int _failures;
    public static void Fail(Exception ex) { _failures++; Report.Add("FAIL " + ex); }
    public static void Run(MainWindow main, string dir)
    {
        _dir = Path.GetFullPath(dir); Directory.CreateDirectory(_dir);
        main.Dispatcher.BeginInvoke(async () =>
        {
            try { await RunAsync(main); }
            catch (Exception ex) { Fail(ex); }
            Finish();
        });
    }
    private static async Task RunAsync(MainWindow main)
    {
        if (Environment.GetEnvironmentVariable("REMINDLY_REQUIRE_BUNDLED_GOOGLE_CLIENT") == "1")
        {
            using var cloud = new CloudAccount();
            Check(cloud.Ready && cloud.Auth is { HasBundledClient: true, HasClient: true, HasSavedClient: false },
                "Google sign-in is configured for a new Windows profile in this package");
        }
        var state = AppState.Current;
        Seed(state);
        main.WindowStartupLocation = WindowStartupLocation.Manual;
        main.Left = 0; main.Top = 0; main.Width = 1200; main.Height = 820;
        main.Show(); await Idle();
        var groceries = state.Lists.First(l => l.Name == "Groceries");
        Check(state.Settings.Design == Designs.Fluent, "design A is the default");
        foreach (var design in Designs.All)
        {
            main.ChooseDesign(design.Code); await Idle();
            Check(main.Design == design.Code && state.Settings.Design == design.Code, $"design {design.Letter} applied and remembered");
            var prefix = $"design-{design.Letter.ToLowerInvariant()}-";
            foreach (var tab in main.AllTabs)
            {
                main.Go(tab); await Idle();
                Check(ReferenceEquals(main.SelectedTab, tab), $"{design.Name}: {tab.Header} opens");
                Capture(main, prefix + "tab-" + ((string)tab.Header).ToLowerInvariant());
            }
            Check(Named(main, "Info") is System.Windows.Controls.Button, $"{design.Name}: Info button next to version");
            Check(Named(main, "Profile Default") is System.Windows.Controls.Button, $"{design.Name}: profile chip beside the sync chip");
            Check(main.IsBetaBuild == (Named(main, "Beta build") != null), $"{design.Name}: Beta chip only on a test build");
            foreach (var (code, _) in InfoWindow.Tabs)
                await ShowAndCapture(() => Check(main.OpenInfo(code).CurrentTab == code, $"{design.Name}: Info → {code} opens"), prefix + "info-" + code);
            main.Go(main.BuyTab); main.Buy.OpenList(groceries.Id); await Idle();
            Capture(main, prefix + "buy-list-groceries"); main.Buy.BackToLists();
            if (design.Code == Designs.Command)
            {
                foreach (var view in ItemsView.QuickViews)
                {
                    ItemsView.CommandView = view.Code; main.Go(main.TasksTab); await Idle();
                    Capture(main, prefix + "view-" + view.Code.ToLowerInvariant());
                }
                ItemsView.CommandView = ItemsView.AllView; main.Go(main.TasksTab);
                // Quick add must use an explicit open task list, not silently create an Unsorted task.
                var projects = TaskLists.Live(state.Settings.TaskLists).First(l => l.Name == "Projects");
                ((ItemsView)main.Page.Content).OpenTaskList(projects.Id);
                Shells.CommandAdd(main, "Added from the command bar");
                Check(state.LiveItems(Tab.TASKS).Any(i => i.Title == "Added from the command bar" && i.ListId == projects.Id), "command bar adds to the open task list");
            }
        }
        main.ChooseDesign(Designs.Fluent); await Idle();
        Check(main.Design == Designs.Fluent, "back to design A");

        await ProfileChecks(main);

        main.Activate();
        var infoBefore = Application.Current.Windows.OfType<InfoWindow>().Count();
        main.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(main), 0, System.Windows.Input.Key.F1)
            { RoutedEvent = UIElement.PreviewKeyDownEvent });
        await Idle();
        var opened = Application.Current.Windows.OfType<InfoWindow>().ToList();
        Check(opened.Count == infoBefore + 1, "F1 opens the Info window");
        foreach (var window in opened) window.Close();
        var buildInfo = InfoWindow.BuildInfoText();
        Check(buildInfo.StartsWith("Remindly ") && buildInfo.Split('\n').Length == 2, "copy build info: " + buildInfo.Replace(Environment.NewLine, " / "));

        main.Go(main.TabFor(Tab.SHOP)); main.Buy.OpenList(groceries.Id); await Idle();
        Capture(main, "buy-list-groceries"); state.UpdateSettings(s => s with { ListInnerGroup = "SHOP" }); await Idle();
        Capture(main, "buy-list-by-shop"); main.Buy.OpenList(ShopLists.BuyNowListId); await Idle();
        Capture(main, "buy-now"); main.Buy.BackToLists();
        var milk = state.ItemsIn(groceries.Id).First(i => i.Title == "Milk");
        Check(state.Complete(milk).StartsWith("Bought"), "complete a Buy item");
        var text = ShareWindow.TextFor(groceries.Id).Text;
        Check(text.StartsWith("Groceries:-\n\n1. "), "share text format: " + text.Replace("\n", "\\n"));
        var snapshot = state.TakeSnapshot();
        state.DeleteList(state.Lists.First(l => l.Name == "Party"), ListDeleteMode.KEEP_UNSORTED, null);
        Check(state.ItemsIn(ShopLists.UnsortedListId).Any(i => i.Title == "Balloons"), "delete list keeps items in Unsorted");
        state.Restore(snapshot); Check(state.Lists.Any(l => l.Name == "Party"), "undo delete list");
        Check(state.RestartList(groceries.Id) >= 1, "restart list");
        var gym = state.LiveItems(Tab.TASKS).First(i => i.RepeatMode == "DAILY");
        Check(state.Complete(gym).StartsWith("Done · returns"), "complete a recurring task");

        await ShowAndCapture(() => ItemEditor.New(Tab.TASKS), "editor-task-new");
        await ShowAndCapture(() => ItemEditor.Edit(state.LiveItems(Tab.SHOP).First()), "editor-buy-item");
        await ShowAndCapture(() => ItemEditor.Edit(state.LiveItems(Tab.LEARN).First()), "editor-learn-item");
        await ShowAndCapture(() => CallEditor.OpenFor(state.LiveCalls().First()), "editor-call");
        await ShowAndCapture(() => ListEditor.OpenFor(groceries), "editor-list");
        await ShowAndCapture(() => ShareWindow.OpenFor(groceries.Id), "share-preview");
        await ShowAndCapture(() => DeleteListWindow.OpenFor(groceries, () => { }), "delete-list");
        await ShowAndCapture(() => ShopEditor.OpenFor(state.Shops.First()), "editor-shop");
        await ShowAndCapture(() => ProductEditor.OpenFor(state.Products.First()), "editor-product");
        var alert = new AlertWindow(new DueAlert(AlertKind.ITEM, gym.Id, state.Now, "Gym", "Tasks · leg day", "smoke", Ring: true), 0);
        alert.Show(); await Idle(); Capture(alert, "alert-card"); alert.Close();
        // Approved design SP1: Dismiss + 32 px ✕ in both popup layouts, and the Windows start-up summary card.
        Check(HasId(alert, "alert-dismiss") && HasId(alert, "alert-close"), "popup layout B: Dismiss and the large close button");
        var layoutBefore = state.Settings.PopupLayout;
        state.UpdateSettingsQuiet(x => x with { PopupLayout = PopupLayouts.Row });
        var rowCard = new AlertWindow(new DueAlert(AlertKind.ITEM, gym.Id, state.Now, "Gym", "Tasks · leg day", "smoke-row", Ring: false), 0);
        rowCard.Show(); await Idle(); Capture(rowCard, "alert-card-layout-a");
        Check(HasId(rowCard, "alert-dismiss") && HasId(rowCard, "alert-close"), "popup layout A: Dismiss and the large close button");
        rowCard.Close();
        state.UpdateSettingsQuiet(x => x with { PopupLayout = layoutBefore });
        var summary = new AlertSummaryWindow(new[]
        {
            new DueAlert(AlertKind.ITEM, gym.Id, state.Now, "Gym", "Tasks · leg day", "smoke-s1", false),
            new DueAlert(AlertKind.ITEM, -2, state.Now, "Review codes", "Work TA", "smoke-s2", false),
            new DueAlert(AlertKind.ITEM, -3, state.Now, "Simulation data", "Work TA", "smoke-s3", false),
        }, 0);
        summary.Show(); await Idle(); Capture(summary, "alert-startup-summary");
        Check(HasId(summary, "alert-dismiss-all") && HasId(summary, "alert-close"), "start-up summary card: Dismiss all and close");
        summary.Close();
        Check(Reminders.Due(state.Data, state.Now, new HashSet<string>()).Count >= 1, "due alerts computed");
        Check(File.Exists(AppPaths.DataFile), "data saved");

        await TaskWorkspaceSmoke.Run(main, Check, Capture);
    }

    /// <summary>Design D3 — Windows profiles: chip, title, Settings → Profiles (once), the dialogs, the cap, the reminder card.</summary>
    private static async Task ProfileChecks(MainWindow main)
    {
        var plainTitle = $"Remindly {Core.Updates.UpdateService.CurrentDisplayVersion}";
        Check(ProfileHub.List.Count == 1 && ProfileHub.Me.Name == "Default", "profiles: one profile called Default to begin with");
        Check(main.Title == plainTitle, "profiles: with one profile the window title is unchanged: " + main.Title);
        Check(!ProfileHub.ShowsIdentity, "profiles: no profile identity (stripe, tray dot, card label) with one profile");
        await ShowAndCapture(ProfileUi.OpenAdd, "profile-add");

        var work = ProfileHub.Add("Work", null, startWithWindows: false);
        await Idle();
        Check(work.Ok && work.Profile is { Id: "work", StartWithWindows: false }, "profiles: Work added, not starting with Windows");
        Check(main.Title == plainTitle + " — Default", "profiles: with two profiles the title names the profile: " + main.Title);
        Check(!ProfileHub.Add("work", null, false).Ok, "profiles: a second profile called Work is refused");

        main.OpenProfileSettings(); await Idle();
        Check(CountId(main, "settings-profiles") == 1, "profiles: Settings has exactly one Profiles section");
        Check(Named(main, "Remove Work") is System.Windows.Controls.Button { IsEnabled: true }, "profiles: Work can be removed from another profile");
        // D1 (2.24.0): any profile can be removed, the first one and this window's own too; any other can be made the default.
        Check(Named(main, "Remove Default") is System.Windows.Controls.Button { IsEnabled: true }, "profiles: the first profile (this window) can be removed too");
        Check(Named(main, "Make Work the default profile") is System.Windows.Controls.Button, "profiles: Work offers Make default");
        Check(Named(main, "Make Default the default profile") == null, "profiles: the default profile does not offer Make default");
        Check(Named(main, "Start Work with Windows") is System.Windows.Controls.CheckBox { IsChecked: false }, "profiles: Start with Windows is per profile and off for a new one");
        Capture(main, "settings-profiles");

        Check(ProfileHub.Rename("default", "Personal").Ok, "profiles: the first profile can be renamed");
        await Idle();
        Check(main.Title == plainTitle + " — Personal" && Named(main, "Profile Personal") is System.Windows.Controls.Button, "profiles: chip and title follow a rename");
        await ShowAndCapture(() => new RenameProfileWindow(ProfileHub.Me).Open(), "profile-rename");

        var card = new AlertWindow(new DueAlert(AlertKind.ITEM, 1, AppState.Current.Now, "Gym", "Tasks · leg day", "smoke-profile", Ring: false), 0);
        card.Show(); await Idle();
        Check(Named(card, "Profile Personal") != null, "profiles: a reminder card names its profile once a second one exists");
        Capture(card, "alert-card-profile"); card.Close();

        foreach (var name in new[] { "Home", "Side", "Club" }) ProfileHub.Add(name, null, false);
        await Idle();
        Check(ProfileHub.List.Count == 5 && !Profiles.CanAdd(ProfileHub.List), "profiles: five profiles is the cap");
        Check(!ProfileHub.Add("Sixth", null, false).Ok && ProfileHub.List.Count == 5, "profiles: a sixth profile is refused");
        await ShowAndCapture(ProfileUi.OpenLimit, "profile-limit");
        await ShowAndCapture(() => new PromptWindow("Update Remindly", "Update with several profiles open",
            "Personal and Work will save, close, update and reopen. Profiles hidden in the tray come back hidden.", "Update now", "Later").Ask(), "profile-update-all");

        Check(ProfileHub.SetDefault("work").Ok && Profiles.DefaultOf(ProfileHub.List).Id == "work", "profiles: Work made the default");
        main.OpenProfileSettings(); await Idle();
        Check(Named(main, "Make Personal the default profile") is System.Windows.Controls.Button, "profiles: Personal offers Make default once Work is the default");
        Capture(main, "settings-profiles-default-work");
        await ShowAndCapture(() => new RemoveProfileWindow(Profiles.Find(ProfileHub.List, "work")!).Open(), "profile-remove-default");
        Check(ProfileHub.Remove("default") != null, "profiles: this window's own profile is handed over, never removed inside the UI test");
        foreach (var id in new[] { "club", "side", "home" }) Check(ProfileHub.Remove(id) == null, $"profiles: {id} removed");
        Check(ProfileHub.Remove("work", newDefault: "default") == null && Profiles.DefaultOf(ProfileHub.List).Id == "default",
            "profiles: removing the default profile (Work) makes the chosen one (Personal) the default");
        Check(ProfileHub.Rename("default", "Default").Ok, "profiles: name put back");
        await Idle();
        Check(ProfileHub.List.Count == 1 && main.Title == plainTitle, "profiles: back to one profile, title unchanged again");
    }

    private static int CountId(DependencyObject root, string id)
    {
        int n = System.Windows.Automation.AutomationProperties.GetAutomationId(root) == id ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) n += CountId(VisualTreeHelper.GetChild(root, i), id);
        return n;
    }

    private static void Seed(AppState state)
    {
        long now = state.Now;
        var groceries = state.CreateList(new ShopList { Name = "Groceries", Icon = "🥦", Pinned = true, ShoppingDay = now });
        var party = state.CreateList(new ShopList { Name = "Party", Icon = "🎉" });
        state.CreateList(new ShopList { Name = "Monthly stock", Icon = "📦", Personal = true });
        var projects = new TaskList { Id = Ids.Next(), Name = "Projects", CreatedAt = now, UpdatedAt = now };
        state.UpdateSettings(s => TaskLists.Mirror(s with { TaskLists = s.TaskLists.Append(projects).ToList() }));
        var dmart = new Shop { Id = Ids.Next(), Name = "D-Mart", CityId = state.CityNamed("Kolkata").Id, ChainId = state.ChainNamed("D-Mart").Id, IsDefault = true };
        state.UpsertShop(dmart); state.UpsertShop(new Shop { Id = Ids.Next(), Name = "Local kirana", CityId = state.CityNamed("Kolkata").Id });
        var milkProduct = new Product { Id = Ids.Next(), Name = "Milk", Category = "Dairy", DefaultUnit = "L" };
        state.UpsertProduct(milkProduct); state.UpsertProduct(new Product { Id = Ids.Next(), Name = "Basmati rice", Category = "Grains", DefaultUnit = "kg" });
        Item Buy(string title, ShopList list, string? qty = null, string? unit = null, string? price = null, Priority? priority = null, string? shop = null) =>
            state.NewItem(Tab.SHOP, title) with { ListId = list.Id, Group = list.Name, Quantity = qty, Unit = unit, Price = price, Priority = priority ?? Priority.MEDIUM, ShopName = shop, Personal = list.Personal };
        state.UpsertMany(new[]
        {
            Buy("Milk", groceries, "2", "L", "60", Priority.URGENT, "D-Mart") with { ProductId = milkProduct.Id },
            Buy("Basmati rice", groceries, "5", "kg", "450", shop: "D-Mart") with
            {
                PriceHistory = new()
                {
                    new PricePoint { At = now - 20 * 86_400_000L, Shop = "Local kirana", Qty = 5, Unit = "kg", UnitPrice = 96, Price = 480, Paid = 480 },
                    new PricePoint { At = now - 5 * 86_400_000L, Shop = "D-Mart", Qty = 5, Unit = "kg", UnitPrice = 90, Price = 450, Paid = 450 },
                },
            },
            Buy("Eggs", groceries, "12", shop: "Local kirana"), Buy("Balloons", party, "30"),
            Buy("Cake", party, price: "900", priority: Priority.HIGH), state.NewItem(Tab.SHOP, "Batteries"),
        });
        Item TaskItem(string title) => state.NewItem(Tab.TASKS, title) with { ListId = projects.Id, Group = projects.Name };
        state.UpsertMany(new[]
        {
            TaskItem("Pay electricity bill") with { DueAt = now - 3_600_000L, Priority = Priority.URGENT, Notes = "CESC portal" },
            TaskItem("Gym") with { DueAt = now + 3_600_000L, RepeatMode = "DAILY", AlertType = "R" },
            TaskItem("Call the plumber") with { DueAt = now + 26 * 3_600_000L }, TaskItem("Plan the weekend trip"),
            state.NewItem(Tab.LEARN, "LangGraph agents course") with { Platform = "Udemy", Progress = 40, HoursSpent = 6.5, Url = "https://www.udemy.com", RepeatMode = "SPACED", DueAt = now + 86_400_000L },
            state.NewItem(Tab.LEARN, "Neo4j Cypher tuning") with { Topic = "Graphs" },
        });
        state.UpsertCall(new CallReminder { Id = Ids.Next(), FirstName = "Asha", LastName = "Rao", Name = "Asha Rao", Number = "+91 98300 12345", Source = CallSource.MANUAL, CreatedAt = now, RecurAt = now - 60_000L, Message = "Calling you back shortly" });
        state.UpsertCall(new CallReminder { Id = Ids.Next(), Name = "Bank", Number = "1800 123 456", Source = CallSource.MANUAL, CreatedAt = now, RecurAt = now + 86_400_000L, RepeatMode = "WEEKLY", RepeatDays = new() { 1 } });
    }

    private static async Task ShowAndCapture(Action open, string name)
    {
        var before = Application.Current.Windows.Cast<Window>().ToHashSet();
        open(); await Idle();
        var window = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => !before.Contains(w));
        if (window == null) { Report.Add($"FAIL {name}: no window opened"); _failures++; return; }
        Capture(window, name); window.Close(); await Idle();
    }
    private static DependencyObject? Named(DependencyObject root, string name)
    {
        if (System.Windows.Automation.AutomationProperties.GetName(root) == name) return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Named(VisualTreeHelper.GetChild(root, i), name) is DependencyObject found) return found;
        return null;
    }
    private static async Task Idle() { await Task.Delay(250); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle); }
    private static bool HasId(DependencyObject root, string id)
    {
        if (root is FrameworkElement fe && System.Windows.Automation.AutomationProperties.GetAutomationId(fe) == id) return true;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            if (HasId(child, id)) return true;
        return false;
    }

    private static void Check(bool ok, string what) { Report.Add((ok ? "ok   " : "FAIL ") + what); if (!ok) _failures++; }
    private static void Capture(Window window, string name)
    {
        try
        {
            if (window.Content is not FrameworkElement root) { Report.Add($"FAIL {name}: no content"); _failures++; return; }
            root.UpdateLayout();
            int width = (int)Math.Ceiling(root.ActualWidth), height = (int)Math.Ceiling(root.ActualHeight);
            if (width <= 0 || height <= 0) { Report.Add($"FAIL {name}: empty layout"); _failures++; return; }
            var drawing = new DrawingVisual();
            using (var context = drawing.RenderOpen())
            {
                context.DrawRectangle(window.Background is SolidColorBrush brush && brush.Color.A > 0 ? brush : Brushes.White, null, new Rect(0, 0, width, height));
                context.DrawRectangle(new VisualBrush(root), null, new Rect(0, 0, width, height));
            }
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(drawing);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(_dir, name + ".png")); encoder.Save(stream);
            Report.Add($"ok   screenshot {name} ({width}x{height})");
        }
        catch (Exception ex) { Fail(ex); }
    }
    private static void Finish()
    {
        Report.Insert(0, $"Remindly {Core.Updates.UpdateService.CurrentDisplayVersion} smoke test — {(_failures == 0 ? "PASSED" : _failures + " FAILURE(S)")}");
        File.WriteAllLines(Path.Combine(_dir, "smoke-result.txt"), Report);
        Application.Current.Shutdown(_failures == 0 ? 0 : 1);
    }
}
