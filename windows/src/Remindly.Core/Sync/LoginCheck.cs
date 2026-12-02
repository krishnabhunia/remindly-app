using System.Text;

namespace Remindly.Core.Sync;

/// <summary>Whose data is on this PC, compared with the Google ID that just signed in.</summary>
public enum DeviceData { Empty, Unlinked, SameAccount, OtherAccount }

/// <summary>What the signed-in ID's cloud area holds. Unknown = the check could not be done.</summary>
public enum CloudArea { Empty, HasData, Unknown }

/// <summary>The seven outcomes of the login check (approved design D2, cases A to G).</summary>
public enum LoginOutcome
{
    /// <summary>A — new account, empty PC: no question.</summary>
    StartFresh,
    /// <summary>B — new account, the PC has unlinked data: ask (no choice pre-selected).</summary>
    AskCopyOrBlank,
    /// <summary>C — existing account, empty PC: download, no question.</summary>
    Download,
    /// <summary>D — existing account, the PC has unlinked data: ask (merge pre-selected).</summary>
    AskMergeOrCloudOnly,
    /// <summary>E — the PC's data already belongs to this ID: sync as before.</summary>
    NormalSync,
    /// <summary>F — the PC's data belongs to another ID: stop and ask (keep separate pre-selected).</summary>
    StopOtherAccount,
    /// <summary>G — the cloud area could not be read: nothing is uploaded, sync stays off.</summary>
    CheckFailed,
}

/// <summary>What the person chose in B, D or F (or what A and C do without asking).</summary>
public enum LoginChoice
{
    /// <summary>A, C: link the empty PC to the account.</summary>
    LinkOnly,
    /// <summary>B "copy in", D "merge both", F "merge": back up, then link and sync both ways.</summary>
    BackupAndMerge,
    /// <summary>B "start blank", D "account's data only", F "keep separate": set the PC's data aside, then link.</summary>
    SetAsideThenLink,
}

/// <summary>
/// The login check: after Google confirms who signed in and BEFORE anything is uploaded, decide from two
/// facts (whose data is on this PC, is the ID's cloud area empty) what may happen. Pure logic, no WPF and
/// no network, so the same rules can serve a later macOS app.
/// </summary>
public static class LoginCheck
{
    public const string NotLinkedMessage =
        "This PC's data is not linked to the signed-in Google ID. Open Account / Setup to check the account; nothing was uploaded.";

    /// <summary>Any record at all counts, tombstones included: an upload must never happen by assumption.</summary>
    public static bool HasData(RemindlyData d) =>
        d.Items.Count > 0 || (d.Calls?.Count ?? 0) > 0 || d.Places.Count > 0 || d.Shops.Count > 0 ||
        d.Products.Count > 0 || d.Cities.Count > 0 || d.Chains.Count > 0 ||
        d.Settings.ShopLists.Count > 0 || d.Settings.TaskLists.Count > 0;

    public static DeviceData Classify(RemindlyData data, string? linkedUid, string signedInUid)
    {
        if (!string.IsNullOrEmpty(linkedUid))
            return string.Equals(linkedUid, signedInUid, StringComparison.Ordinal) ? DeviceData.SameAccount : DeviceData.OtherAccount;
        return HasData(data) ? DeviceData.Unlinked : DeviceData.Empty;
    }

    /// <summary>The cloud area is only consulted for an empty or unlinked PC; a linked PC never needs it.</summary>
    public static bool NeedsCloudCheck(DeviceData device) => device is DeviceData.Empty or DeviceData.Unlinked;

    public static LoginOutcome Decide(DeviceData device, CloudArea cloud) => device switch
    {
        DeviceData.SameAccount => LoginOutcome.NormalSync,
        DeviceData.OtherAccount => LoginOutcome.StopOtherAccount,
        _ when cloud == CloudArea.Unknown => LoginOutcome.CheckFailed,
        DeviceData.Empty => cloud == CloudArea.Empty ? LoginOutcome.StartFresh : LoginOutcome.Download,
        _ => cloud == CloudArea.Empty ? LoginOutcome.AskCopyOrBlank : LoginOutcome.AskMergeOrCloudOnly,
    };

    /// <summary>The choice that is pre-selected in the dialog; null = the person must pick (case B).</summary>
    public static LoginChoice? Preselected(LoginOutcome outcome) => outcome switch
    {
        LoginOutcome.StartFresh or LoginOutcome.Download => LoginChoice.LinkOnly,
        LoginOutcome.AskMergeOrCloudOnly => LoginChoice.BackupAndMerge,
        LoginOutcome.StopOtherAccount => LoginChoice.SetAsideThenLink,
        _ => null,
    };

    /// <summary>The choices a person may make for an outcome. E and G offer none.</summary>
    public static IReadOnlyList<LoginChoice> Allowed(LoginOutcome outcome) => outcome switch
    {
        LoginOutcome.StartFresh or LoginOutcome.Download => new[] { LoginChoice.LinkOnly },
        LoginOutcome.AskCopyOrBlank or LoginOutcome.AskMergeOrCloudOnly or LoginOutcome.StopOtherAccount =>
            new[] { LoginChoice.BackupAndMerge, LoginChoice.SetAsideThenLink },
        _ => Array.Empty<LoginChoice>(),
    };

    /// <summary>
    /// The gate every upload passes: the PC's data must be linked to exactly the signed-in ID. An unlinked
    /// PC, a different ID or a signed-out session never uploads.
    /// </summary>
    public static bool MayUpload(string? linkedUid, string? signedInUid) =>
        !string.IsNullOrEmpty(linkedUid) && !string.IsNullOrEmpty(signedInUid) &&
        string.Equals(linkedUid, signedInUid, StringComparison.Ordinal);

    /// <summary>
    /// Upgrade, once: a PC that was already signed in with sync set up before this check existed is linked
    /// to that ID without a question. Returns the uid to link, or null when nothing is to be linked.
    /// </summary>
    public static string? UpgradeLink(AppSettings settings, string? signedInUid) =>
        !settings.CloudLinkChecked && string.IsNullOrEmpty(settings.CloudLinkedUid) &&
        settings.CloudSyncSetupComplete && !string.IsNullOrEmpty(signedInUid) ? signedInUid : null;

    /// <summary>Live tasks (every tab), call-backs and lists, for the "This PC has …" line.</summary>
    public static (int Items, int Calls, int Lists) Counts(RemindlyData d) => (
        d.Items.Count(i => i.DeletedAt == null),
        (d.Calls ?? new()).Count(c => c.DeletedAt == null),
        ShopLists.Live(d.Settings.ShopLists).Count + TaskLists.Live(d.Settings.TaskLists).Count);

    public static string CountsText(RemindlyData d)
    {
        var (items, calls, lists) = Counts(d);
        return $"{items} item{(items == 1 ? "" : "s")}, {calls} call-back{(calls == 1 ? "" : "s")} and {lists} list{(lists == 1 ? "" : "s")}";
    }

    public const string SetAsidePrefix = "set-aside-";

    /// <summary>set-aside-&lt;email&gt;-yyyyMMdd-HHmmss.json; the e-mail is reduced to file-safe characters.</summary>
    public static string SetAsideFileName(string? ownerEmail, DateTime localNow)
    {
        var owner = new StringBuilder();
        foreach (var ch in (string.IsNullOrWhiteSpace(ownerEmail) ? "no-account" : ownerEmail.Trim().ToLowerInvariant()))
            owner.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : ch == '@' ? '_' : '-');
        if (owner.Length > 60) owner.Length = 60;
        return $"{SetAsidePrefix}{owner}-{localNow:yyyyMMdd-HHmmss}.json";
    }

    public static bool IsSetAsideFile(string path) =>
        Path.GetFileName(path).StartsWith(SetAsidePrefix, StringComparison.OrdinalIgnoreCase) &&
        path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    /// <summary>"a…e@gmail.com": enough to recognise an address in a log without recording it in full.</summary>
    public static string ShortEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return "(no e-mail)";
        int at = email.IndexOf('@');
        if (at <= 0) return "…";
        var name = email[..at];
        return (name.Length <= 2 ? name[..1] + "…" : name[..1] + "…" + name[^1..]) + email[at..];
    }

    /// <summary>
    /// The PC's data after a set-aside: every record and list is gone, the account link is cleared, and the
    /// PC's own preferences (appearance, updates, tray, sharing text) stay. The copy the phone's settings
    /// were followed from belonged to the other account, so it is reset too.
    /// </summary>
    public static RemindlyData Cleared(RemindlyData d)
    {
        var s = d.Settings;
        return new RemindlyData
        {
            Version = d.Version,
            App = d.App,
            Settings = s with
            {
                TaskLists = new(),
                TasksGroups = new(),
                ShopLists = new(),
                ShopDefaultListId = null,
                ShopGroups = new(),
                ShopGroupOrder = new(),
                GroupIcons = new(),
                ShopDefaultGroup = "",
                CloudHiddenDeletedItemIds = new(),
                CloudHiddenDeletedCallIds = new(),
                CloudLinkedUid = null,
                CloudLinkedEmail = null,
                Phone = new PhonePrefs(),
            },
        };
    }
}
