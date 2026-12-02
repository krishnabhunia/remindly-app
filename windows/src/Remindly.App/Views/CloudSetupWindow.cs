using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Remindly.App.Services;
using Remindly.Core;
using Remindly.Core.Sync;

namespace Remindly.App.Views;

/// <summary>
/// Sign in, then the login check (approved design D2): before anything is uploaded Remindly looks at whose data
/// is on this PC and whether the Google ID's cloud area is empty, and either continues without a question
/// (cases A, C, E) or asks (B, D, F). A check that cannot be done (G) uploads nothing.
/// </summary>
public sealed class CloudSetupWindow : Window
{
    private readonly CloudAccount _cloud;
    private readonly StackPanel _body = new() { Margin = new Thickness(22, 18, 22, 18) };
    private int _step = 1;
    private string? _keptFile;
    private bool _setAside;
    private string? _message;
    private string? _readyLine;
    private CancellationTokenSource? _signIn;
    private CancellationTokenSource? _checkRun;
    private LoginCheckResult? _check;
    private LoginChoice? _choice;
    /// <summary>Dialog 3.4: "Open this ID in a new profile" is chosen instead of a login-check choice.</summary>
    private bool _toNewProfile;
    /// <summary>Dialog 3.3: the profile that already holds the Google ID that just signed in here.</summary>
    private Profile? _clash;
    private string? _clashEmail;

    public CloudSetupWindow(CloudAccount cloud, bool checkNow = false)
    {
        _cloud = cloud;
        Title = "Remindly · Connect your devices";
        Width = 625;
        Height = 560;
        MinWidth = 500;
        MinHeight = 430;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _body };
        Theme.Dress(this);
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        Render();
        if (cloud.Ready && cloud.Auth?.HasClient == true && !cloud.SignedIn)
            ContentRendered += StartBrowserSignIn;
        // A new profile opened for an ID that is already signed in (dialog 3.4): go straight to its account check.
        else if (checkNow && cloud.SignedIn)
            ContentRendered += StartAccountCheck;
        Closed += (_, _) => { _signIn?.Cancel(); _checkRun?.Cancel(); };
    }

    private async void StartBrowserSignIn(object? sender, EventArgs e)
    {
        ContentRendered -= StartBrowserSignIn;
        await SignIn();
    }

    private async void StartAccountCheck(object? sender, EventArgs e)
    {
        ContentRendered -= StartAccountCheck;
        await RunCheck();
    }

    private static Button Action(string name, Action action, bool primary = false)
    {
        var button = primary ? Ui.Primary(name, action) : Ui.Btn(name, action);
        button.Margin = new Thickness(0, 6, 9, 6);
        return button;
    }

    /// <summary>The heading of step 2 names what the check found, in the words of the approved design.</summary>
    private string CheckHeading() => _check?.Outcome switch
    {
        null => "Checking this Google ID",
        LoginOutcome.AskCopyOrBlank => "This Google ID has no Remindly data yet",
        LoginOutcome.AskMergeOrCloudOnly => "This Google ID already has Remindly data",
        // With several profiles the heading names this one: "Personal belongs to first.id@gmail.com".
        LoginOutcome.StopOtherAccount => (ProfileHub.ShowsIdentity ? ProfileHub.Me.Name : "This PC's data") + " belongs to " + Owner(),
        LoginOutcome.NormalSync => "This PC already belongs to this Google ID",
        LoginOutcome.CheckFailed => "Could not check this account",
        _ => "Checking this Google ID",
    };

    private string Owner() => string.IsNullOrWhiteSpace(_check?.OwnerEmail) ? "another Google ID" : _check!.OwnerEmail!;

    private void Render()
    {
        _body.Children.Clear();
        _body.Children.Add(Ui.Sub($"GOOGLE ACCOUNT  /  ACCOUNT CHECK  /  READY      Step {_step} of 3"));
        _body.Children.Add(Ui.H1(_step switch
        {
            1 when _clash != null => "This Google ID is already in use",
            1 => "Your reminders, everywhere",
            2 => CheckHeading(),
            _ => "Account & Sync ready",
        }));
        if (_step == 1 && _clash != null) RenderClash();
        else if (_step == 1)
        {
            _body.Children.Add(Ui.Sub("Sign in with the SAME Google account used by Remindly on your Android phone. " +
                "Google opens in your system browser; Remindly never asks for your Google password."));
            var auth = _cloud.Auth;
            if (_cloud.Ready && auth?.HasBundledClient == false && _signIn == null)
            {
                _body.Children.Add(Ui.Sub(auth.HasClient
                    ? "This PC has saved Google sign-in settings."
                    : "For this build, select a Google Desktop client from your Remindly Firebase project."));
                _body.Children.Add(Action("Select Google Desktop client JSON…", SelectClient));
            }
            if (_signIn != null)
            {
                _body.Children.Add(Action("Cancel sign-in", () => _signIn?.Cancel()));
            }
            else
            {
                var signIn = Action("Continue with Google", async () => await SignIn(), primary: true);
                signIn.IsEnabled = _cloud.Ready && auth?.HasClient == true;
                _body.Children.Add(signIn);
                if (!_cloud.SignedIn && auth is { HasBundledClient: true, HasSavedClient: true })
                    _body.Children.Add(Action("Use Remindly’s built-in sign-in settings", () =>
                    {
                        auth.ClearClient();
                        _message = "Built-in settings selected. Continue with Google to sign in.";
                        Render();
                    }));
            }
            if (_cloud.SignedIn)
            {
                _body.Children.Add(Ui.Sub("Signed in as " + _cloud.Email));
                _body.Children.Add(Action("Next: Check this account →", async () => await RunCheck(), primary: true));
            }
            if (_cloud.ConfigurationError != null) _body.Children.Add(Ui.Sub(_cloud.ConfigurationError));
        }
        else if (_step == 2) RenderCheck();
        else
        {
            if (_readyLine != null) _body.Children.Add(Ui.Text(_readyLine, 14));
            _body.Children.Add(Ui.Sub("Your Windows device is configured to synchronize automatically. " +
                "Android must also have Google Account → Cloud sync (beta) enabled with the same account."));
            if (_keptFile != null)
                _body.Children.Add(Ui.Sub((_setAside ? "This PC's earlier data was set aside in: " : "Pre-sync recovery backup: ") + _keptFile));
            if (_setAside)
                _body.Children.Add(Ui.Sub("Set-aside data stays until you delete it. Bring it back from Settings → Backup and your phone."));
            _body.Children.Add(Ui.Sub("This step confirms local setup, not that remote sync succeeded. " +
                "Check the Account & Sync status on the Settings page for a successful cloud round-trip."));
            _body.Children.Add(Action("Open Account & Sync", Close, primary: true));
        }
        if (!string.IsNullOrEmpty(_message))
        {
            var hint = Ui.Sub(_message);
            hint.Margin = new Thickness(0, 16, 0, 0);
            _body.Children.Add(hint);
        }
    }

    private void RenderCheck()
    {
        var email = _cloud.Email ?? "this Google ID";
        if (_check == null)
        {
            _body.Children.Add(Ui.Sub("Looking at this PC's data and the account's cloud area. Nothing is uploaded during the check."));
            _body.Children.Add(Action("Cancel", () => { _checkRun?.Cancel(); _step = 1; Render(); }));
            return;
        }
        switch (_check.Outcome)
        {
            case LoginOutcome.AskCopyOrBlank:
                _body.Children.Add(Ui.Sub($"Signed in as {email}. This PC has {_check.CountsText} that are not linked to any Google ID."));
                _body.Children.Add(Option(LoginChoice.BackupAndMerge, "Copy this PC's data into this account",
                    "A backup of this PC is saved first. Lists reach the cloud after Remindly on your phone has signed in to this Google ID with Cloud sync on."));
                _body.Children.Add(Option(LoginChoice.SetAsideThenLink, "Start blank",
                    "This PC's data is set aside in a backup. Nothing is uploaded."));
                RenderChoiceButtons();
                break;
            case LoginOutcome.AskMergeOrCloudOnly:
                _body.Children.Add(Ui.Sub($"Signed in as {email}. This PC also has {_check.CountsText} that are not linked to any Google ID."));
                _body.Children.Add(Option(LoginChoice.BackupAndMerge, "Merge both (recommended)",
                    "A backup is saved first. Per record, the newer change wins; neither side is replaced."));
                _body.Children.Add(Option(LoginChoice.SetAsideThenLink, "Use the account's data only",
                    "This PC's data is set aside in a backup."));
                RenderChoiceButtons();
                break;
            case LoginOutcome.StopOtherAccount:
                _body.Children.Add(Ui.Sub($"You signed in as {email}."));
                // Dialog 3.4: a different ID inside a profile is best opened in a profile of its own.
                bool room = Profiles.CanAdd(ProfileHub.List);
                var mine = ProfileHub.ShowsIdentity ? ProfileHub.Me.Name : "This profile";
                var toNew = NewProfileOption($"Open {email} in a new profile" + (room ? " (recommended)" : ""),
                    room ? $"{mine} stays exactly as it is." : $"{Profiles.Max} of {Profiles.Max} profiles are in use. Remove one in Settings → Profiles to use this.");
                toNew.IsEnabled = room;
                _body.Children.Add(toNew);
                _body.Children.Add(Option(LoginChoice.SetAsideThenLink, "Keep separate here" + (room ? "" : " (recommended)"),
                    $"{Owner()}'s data is set aside in a backup. This PC then shows {email}'s data."));
                _body.Children.Add(Option(LoginChoice.BackupAndMerge, $"Merge into {email}…",
                    "Asks once more. Cannot be undone after upload."));
                RenderChoiceButtons();
                break;
            case LoginOutcome.NormalSync:
                _body.Children.Add(Ui.Sub($"Signed in as {email}. This PC's data already belongs to this account, so nothing needs to be merged."));
                _body.Children.Add(Ui.Row(Action("← Back", () => { _step = 1; Render(); }),
                    Action("Turn sync on", ResumeLinked, primary: true)));
                break;
            case LoginOutcome.CheckFailed:
                _body.Children.Add(Ui.Sub("Remindly could not read this Google ID's cloud area (no connection, or the read was refused). " +
                    "Nothing was uploaded and sync stays off."));
                _body.Children.Add(Ui.Row(Action("Sign out", CancelSignIn),
                    Action("Try again", async () => await RunCheck(), primary: true)));
                break;
            default:
                _body.Children.Add(Ui.Sub("Finishing…"));
                break;
        }
    }

    private RadioButton Option(LoginChoice value, string title, string hint)
    {
        var option = new RadioButton
        {
            GroupName = "login-check",
            IsChecked = _choice == value && !_toNewProfile,
            Margin = new Thickness(0, 9, 0, 3),
            Content = Ui.Stack(Ui.Text(title, 14, FontWeights.SemiBold), Ui.Sub(hint)),
            Tag = value,
        };
        System.Windows.Automation.AutomationProperties.SetName(option, title);
        option.Checked += (_, _) => { if (_choice != value || _toNewProfile) { _choice = value; _toNewProfile = false; Render(); } };
        return option;
    }

    private RadioButton NewProfileOption(string title, string hint)
    {
        var option = new RadioButton
        {
            GroupName = "login-check",
            IsChecked = _toNewProfile,
            Margin = new Thickness(0, 9, 0, 3),
            Content = Ui.Stack(Ui.Text(title, 14, FontWeights.SemiBold), Ui.Sub(hint)),
        };
        System.Windows.Automation.AutomationProperties.SetName(option, title);
        option.Checked += (_, _) => { if (!_toNewProfile) { _toNewProfile = true; Render(); } };
        return option;
    }

    /// <summary>Dialog 3.3 — the same Google ID twice: this window is already signed out again.</summary>
    private void RenderClash()
    {
        var other = _clash!;
        _body.Children.Add(Ui.Text($"{_clashEmail ?? "This Google ID"} is signed in to the {other.Name} profile on this PC.", 14));
        _body.Children.Add(Ui.Sub("Two profiles on one ID would ring every reminder twice, so this window is signed out again."));
        _body.Children.Add(Ui.Row(
            Action("Choose another ID", async () => { _clash = null; _clashEmail = null; await SignIn(); }),
            Action($"Go to {other.Name}", () =>
            {
                if (!ProfileHub.Open(other.Id)) { _message = $"{other.Name} could not be opened. Details are in the log file."; Render(); return; }
                Close();
            }, primary: true)));
    }

    private void RenderChoiceButtons()
    {
        var go = Action("Continue", Continue, primary: true);
        // Case B has no pre-selected choice: Continue stays disabled until the person picks one.
        go.IsEnabled = _choice != null || _toNewProfile;
        var row = Ui.Row(Action("Cancel sign-in", CancelSignIn), go);
        row.Margin = new Thickness(0, 10, 0, 0);
        _body.Children.Add(row);
        if (_choice == null && !_toNewProfile) _body.Children.Add(Ui.Sub("Choose one to continue."));
    }

    private void SelectClient()
    {
        var d = new OpenFileDialog
        {
            Title = "Google OAuth Desktop client (from the same Firebase project)",
            Filter = "Google OAuth client (*.json)|*.json",
        };
        if (d.ShowDialog(this) != true) return;
        try { _cloud.SaveDesktopClient(File.ReadAllText(d.FileName)); _message = "Desktop OAuth client saved securely."; }
        catch (Exception ex) { _message = "Client configuration failed: " + ex.Message; }
        Render();
    }

    private async Task SignIn()
    {
        if (_signIn != null) return;
        using var attempt = new CancellationTokenSource();
        _signIn = attempt;
        _message = "Choose your Google account in the browser, then return to Remindly.";
        Render();
        bool signedIn = false;
        try
        {
            signedIn = await _cloud.SignInAsync(attempt.Token);
            _message = signedIn ? "Signed in as " + _cloud.Email : _cloud.Auth?.LastError ?? "Sign-in was not completed.";
        }
        catch (Exception ex) { _message = ex.Message; }
        finally { _signIn = null; }
        if (!IsVisible) return;
        if (signedIn && SameIdInAnotherProfile()) { _step = 1; Render(); return; }
        if (signedIn) await RunCheck();
        else Render();
    }

    /// <summary>
    /// Dialog 3.3: one Google ID lives in one profile. When another profile (open or closed) already holds the ID that
    /// just signed in, this window is signed out again before anything is checked or linked.
    /// </summary>
    private bool SameIdInAnotherProfile()
    {
        var email = _cloud.Email;
        var owner = ProfileHub.ClaimAccount(_cloud.Auth?.Uid, email);
        if (owner == null) return false;
        try { _cloud.SignOut(); }
        catch (Exception ex) { Log.Error("Profiles: signing out after the same-ID check failed", ex); }
        _clash = owner;
        _clashEmail = email;
        _check = null;
        _choice = null;
        _message = null;
        return true;
    }

    /// <summary>Runs the login check; cases A and C continue by themselves, the others are shown.</summary>
    private async Task RunCheck()
    {
        _checkRun?.Cancel();
        using var run = new CancellationTokenSource();
        _checkRun = run;
        _step = 2;
        _check = null;
        _choice = null;
        _toNewProfile = false;
        _message = null;
        Render();
        try
        {
            var result = await _cloud.CheckLoginAsync(run.Token);
            if (run.IsCancellationRequested || !IsVisible) return;
            _check = result;
            _choice = LoginCheck.Preselected(result.Outcome);
            // Dialog 3.4: with room for another profile, "Open this ID in a new profile" is the pre-selected choice.
            _toNewProfile = result.Outcome == LoginOutcome.StopOtherAccount && Profiles.CanAdd(ProfileHub.List);
            if (result.Outcome is LoginOutcome.StartFresh or LoginOutcome.Download)
            {
                Finish(LoginChoice.LinkOnly);
                return;
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Log.Error("Login check failed", ex);
            _check = new LoginCheckResult(LoginOutcome.CheckFailed, DeviceData.Empty, CloudArea.Unknown, null, "");
            _message = ex.Message;
        }
        finally { if (ReferenceEquals(_checkRun, run)) _checkRun = null; }
        if (IsVisible) Render();
    }

    private void Continue()
    {
        if (_check != null && _toNewProfile) { OpenInNewProfile(); return; }
        if (_check == null || _choice is not LoginChoice choice) return;
        // Merging another account's data into this one is the only step that cannot be taken back: ask once more.
        if (_check.Outcome == LoginOutcome.StopOtherAccount && choice == LoginChoice.BackupAndMerge &&
            MessageBox.Show(this, $"Merge {Owner()}'s data on this PC into {_cloud.Email}?\n\n" +
                "Both accounts' records will be uploaded to this Google ID. A backup of this PC is saved first, " +
                "but the upload cannot be undone.", "Merge two accounts", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;
        Finish(choice);
    }

    /// <summary>Dialog 3.4, first choice: the ID that just signed in gets a profile of its own; this one is left as it was.</summary>
    private void OpenInNewProfile()
    {
        var email = _cloud.Email;
        try
        {
            var created = _cloud.MoveSignInToNewProfile();
            if (!ProfileHub.Open(created.Id, cloudSetup: true))
            {
                Ui.Info($"The profile {created.Name} was created for {email}, but its window could not be opened. Open it from the profile menu.");
            }
            else App.Current.Main.Snack($"{email} now opens in its own profile, {created.Name}. {ProfileHub.Me.Name} was not changed.");
            Close();
        }
        catch (Exception ex)
        {
            Log.Error("Profiles: opening the signed-in ID in a new profile failed; nothing was changed", ex);
            _message = "The new profile could not be created: " + ex.Message;
            ProfileHub.Refresh();
            _toNewProfile = false;
            Render();
        }
    }

    private void Finish(LoginChoice choice)
    {
        if (_check == null) return;
        try
        {
            var outcome = _check.Outcome;
            _keptFile = _cloud.Proceed(_check, choice);
            _setAside = choice == LoginChoice.SetAsideThenLink && _keptFile != null;
            _readyLine = outcome switch
            {
                LoginOutcome.StartFresh => "New account. Starting fresh; sync is on.",
                LoginOutcome.Download => "Found your data. Downloading it to this PC.",
                _ when choice == LoginChoice.SetAsideThenLink => "This PC now shows this account's data; sync is on.",
                _ => "Backup created; cloud synchronization has started.",
            };
            _message = null;
            _step = 3;
        }
        catch (Exception ex)
        {
            Log.Error("Login check: the chosen step could not be completed; sync stays off", ex);
            _message = "Sync was not enabled: " + ex.Message;
        }
        Render();
    }

    private void ResumeLinked()
    {
        try
        {
            _cloud.Resume();
            _readyLine = "Sync is on for this account.";
            _message = null;
            _step = 3;
        }
        catch (Exception ex)
        {
            Log.Error("Sync could not be resumed", ex);
            _message = "Sync was not enabled: " + ex.Message;
        }
        Render();
    }

    /// <summary>"Cancel sign-in" / "Sign out": the session that was just opened is closed; this PC's data and link stay as they were.</summary>
    private void CancelSignIn()
    {
        try { _cloud.SignOut(); }
        catch (Exception ex) { Log.Error("Sign-out after a cancelled account check failed", ex); }
        _check = null;
        _choice = null;
        _toNewProfile = false;
        _step = 1;
        _message = "Signed out. Nothing was uploaded and this PC's data was not changed.";
        Render();
    }
}
