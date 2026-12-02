package com.krishna.remindly

import android.content.Context
import com.google.firebase.firestore.FirebaseFirestore
import com.google.firebase.firestore.Source
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.tasks.await
import kotlinx.coroutines.withTimeout
import java.io.File

/*
 * v2.22 — the login check (approved design D2, issue #32).
 *
 * After Google confirms who signed in and BEFORE anything is uploaded, Remindly looks at two facts:
 * whose data is on this phone, and is the Google ID's cloud area empty? It then continues without a
 * question (cases A, C, E), asks (B, D, F) or uploads nothing because the check could not be done (G).
 *
 * The first half of this file is pure (no Android, no Firebase) and unit-tested for every cell of the
 * table. The second half is the phone-side plumbing: the account link (device prefs, never synced or
 * backed up), the cloud probe, the set-aside copy and the gate SyncRepo passes before every upload.
 *
 * HONESTY: a live sign-in with two real Google IDs cannot be run in the build environment. The
 * decision table, the gate, the set-aside file and the alarm clean-up are automated; the Google
 * account chooser and two-ID behaviour are a device checklist.
 */

/** Whose data is on this phone, compared with the Google ID that just signed in. */
enum class DeviceData { EMPTY, UNLINKED, SAME_ACCOUNT, OTHER_ACCOUNT }

/** What the signed-in ID's cloud area holds. UNKNOWN = the check could not be done. */
enum class CloudArea { EMPTY, HAS_DATA, UNKNOWN }

/** The seven outcomes, cases A to G of the approved design. */
enum class LoginOutcome {
    START_FRESH,              // A — new account, empty phone: no question
    ASK_COPY_OR_BLANK,        // B — new account, phone has unlinked data: ask, nothing pre-selected
    DOWNLOAD,                 // C — existing account, empty phone: no question
    ASK_MERGE_OR_CLOUD_ONLY,  // D — existing account, phone has unlinked data: ask, merge pre-selected
    NORMAL_SYNC,              // E — the phone's data already belongs to this ID
    STOP_OTHER_ACCOUNT,       // F — the phone's data belongs to another ID: keep separate pre-selected
    CHECK_FAILED              // G — the cloud area could not be read: nothing uploaded
}

enum class LoginChoice {
    LINK_ONLY,           // A, C
    BACKUP_AND_MERGE,    // B "copy in", D "merge both", F "merge"
    SET_ASIDE_THEN_LINK  // B "start blank", D "account's data only", F "keep separate"
}

fun classifyDevice(hasData: Boolean, linkedUid: String?, signedInUid: String): DeviceData = when {
    !linkedUid.isNullOrEmpty() -> if (linkedUid == signedInUid) DeviceData.SAME_ACCOUNT else DeviceData.OTHER_ACCOUNT
    hasData -> DeviceData.UNLINKED
    else -> DeviceData.EMPTY
}

/** The cloud area is only consulted for an empty or unlinked phone; a linked phone never needs it. */
fun needsCloudCheck(device: DeviceData): Boolean = device == DeviceData.EMPTY || device == DeviceData.UNLINKED

fun decideLogin(device: DeviceData, cloud: CloudArea): LoginOutcome = when {
    device == DeviceData.SAME_ACCOUNT -> LoginOutcome.NORMAL_SYNC
    device == DeviceData.OTHER_ACCOUNT -> LoginOutcome.STOP_OTHER_ACCOUNT
    cloud == CloudArea.UNKNOWN -> LoginOutcome.CHECK_FAILED
    device == DeviceData.EMPTY -> if (cloud == CloudArea.EMPTY) LoginOutcome.START_FRESH else LoginOutcome.DOWNLOAD
    else -> if (cloud == CloudArea.EMPTY) LoginOutcome.ASK_COPY_OR_BLANK else LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY
}

/** The choice that is pre-selected in the sheet; null = the person must pick (case B). */
fun preselectedChoice(outcome: LoginOutcome): LoginChoice? = when (outcome) {
    LoginOutcome.START_FRESH, LoginOutcome.DOWNLOAD -> LoginChoice.LINK_ONLY
    LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY -> LoginChoice.BACKUP_AND_MERGE
    LoginOutcome.STOP_OTHER_ACCOUNT -> LoginChoice.SET_ASIDE_THEN_LINK
    else -> null
}

fun allowedChoices(outcome: LoginOutcome): List<LoginChoice> = when (outcome) {
    LoginOutcome.START_FRESH, LoginOutcome.DOWNLOAD -> listOf(LoginChoice.LINK_ONLY)
    LoginOutcome.ASK_COPY_OR_BLANK, LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, LoginOutcome.STOP_OTHER_ACCOUNT ->
        listOf(LoginChoice.BACKUP_AND_MERGE, LoginChoice.SET_ASIDE_THEN_LINK)
    else -> emptyList()
}

/**
 * The gate every upload passes: the phone's data must be linked to exactly the signed-in ID. An
 * unlinked phone, a different ID or a signed-out session never uploads.
 */
fun mayUpload(linkedUid: String?, signedInUid: String?): Boolean =
    !linkedUid.isNullOrEmpty() && !signedInUid.isNullOrEmpty() && linkedUid == signedInUid

/**
 * Upgrade, once per phone: an install that was already signed in with Cloud sync on before this check
 * existed is linked to that ID without a question. Returns the uid to link, or null.
 */
fun upgradeLink(linkChecked: Boolean, linkedUid: String?, cloudSyncOn: Boolean, signedInUid: String?): String? =
    if (!linkChecked && linkedUid.isNullOrEmpty() && cloudSyncOn && !signedInUid.isNullOrEmpty()) signedInUid else null

/**
 * What the cloud read found: the area, and whether the account already has a settings document this
 * phone would adopt. An account can hold records and still have no such document (the Windows app
 * uploads records but never creates it), so "has data" alone must not be read as "has settings".
 */
data class CloudProbe(val area: CloudArea, val settingsDoc: Boolean = area == CloudArea.HAS_DATA)

/**
 * When the account already has a settings document (which carries the lists), that document must win
 * the first exchange: the phone's own stamp is reset so nothing local is pushed over it. A new account,
 * and an account that has records but no settings document yet, keep the phone's stamp, because then
 * the phone is the one that creates the document. Resetting the stamp there would leave the document
 * uncreated until the next settings edit, and the Windows app waiting for it.
 */
fun firstSyncSettingsStamp(cloud: CloudArea, localStamp: Long, settingsDoc: Boolean = cloud == CloudArea.HAS_DATA): Long =
    if (accountSettingsWinFirst(cloud, settingsDoc)) 0L else localStamp

/** True when the account's settings document must arrive before this phone sends its own. */
fun accountSettingsWinFirst(cloud: CloudArea, settingsDoc: Boolean = cloud == CloudArea.HAS_DATA): Boolean =
    cloud == CloudArea.HAS_DATA && settingsDoc

const val SET_ASIDE_PREFIX = "set-aside-"

/** set-aside-<email>-yyyyMMdd-HHmmss.json; the e-mail is reduced to file-safe characters. */
fun setAsideFileName(ownerEmail: String?, nowMs: Long, zone: java.time.ZoneId = java.time.ZoneId.systemDefault()): String {
    val raw = ownerEmail?.trim()?.lowercase(java.util.Locale.US).takeUnless { it.isNullOrEmpty() } ?: "no-account"
    val owner = buildString {
        for (ch in raw) append(
            when {
                ch in 'a'..'z' || ch in '0'..'9' || ch == '.' || ch == '-' || ch == '_' -> ch
                ch == '@' -> '_'
                else -> '-'
            }
        )
    }.take(60)
    val stamp = java.time.format.DateTimeFormatter.ofPattern("yyyyMMdd-HHmmss", java.util.Locale.US)
        .format(java.time.Instant.ofEpochMilli(nowMs).atZone(zone))
    return "$SET_ASIDE_PREFIX$owner-$stamp.json"
}

fun isSetAsideFile(name: String): Boolean = name.startsWith(SET_ASIDE_PREFIX) && name.endsWith(".json")

/** "f…d@gmail.com": enough to recognise an address in Error Logs without recording it in full. */
fun shortEmail(email: String?): String {
    if (email.isNullOrBlank()) return "(no e-mail)"
    val at = email.indexOf('@')
    if (at <= 0) return "…"
    val name = email.substring(0, at)
    val short = if (name.length <= 2) name.take(1) + "…" else name.take(1) + "…" + name.takeLast(1)
    return short + email.substring(at)
}

/** Everything a set-aside copy holds: every record the phone clears, catalogue included. */
data class SetAsideBlob(
    val kind: String = "remindly-set-aside",
    val version: Int = 1,
    val ownerEmail: String? = null,
    val createdAt: Long = 0L,
    val items: List<Item> = emptyList(),
    val calls: List<CallReminder> = emptyList(),
    val places: List<GeoPlace> = emptyList(),
    val shops: List<Shop> = emptyList(),
    val cities: List<City> = emptyList(),
    val chains: List<Chain> = emptyList(),
    val products: List<Product> = emptyList(),
    val productLinks: List<ProductLink> = emptyList(),
    val tasksGroups: List<String> = emptyList(),
    val shopGroups: List<String> = emptyList(),
    val learnTopics: List<String> = emptyList(),
    val shopLists: List<ShopList> = emptyList(),
    val taskLists: List<TaskList> = emptyList(),
    // The settings that name the lists and groups above (icons per name, list order, default list).
    val groupIcons: Map<String, String> = emptyMap(),
    val shopGroupOrder: List<String> = emptyList(),
    val shopDefaultGroup: String = "",
    val shopDefaultListId: Long? = null,
    // Untracked spend per month ("yyyy-MM" → amount) entered at "Trip done": the person's data, not a preference.
    val shopUntracked: Map<String, Double> = emptyMap()
)

/**
 * The settings fields that carry the names of a person's lists and groups. They ride the settings
 * document, so a set-aside must clear them together with the lists; left behind, the first account's
 * list names would be uploaded into the second account's settings.
 */
fun withoutListNames(s: AppSettings): AppSettings = s.copy(
    tasksGroups = emptyList(), shopGroups = emptyList(), learnTopics = emptyList(),
    shopLists = emptyList(), taskLists = emptyList(),
    groupIcons = emptyMap(), shopGroupOrder = emptyList(), shopDefaultGroup = "", shopDefaultListId = null
)

/**
 * Everything in the settings that belongs to the person rather than to the phone: the lists and their
 * names, and the untracked spend per month. A set-aside clears all of it (the copy keeps it), so none
 * of the first account's data rides the settings document into the second account.
 */
fun withoutAccountData(s: AppSettings): AppSettings = withoutListNames(s).copy(shopUntracked = emptyMap())

/** One record as the account holds it: the wire json and the sync schema it was written with. */
data class RemoteDoc(val json: String?, val ver: Int)

/** The account's records, read from the server before a merge (see SyncRepo.readAccountRecords). */
data class AccountRecords(
    /** The account's settings document: its lists must be on the phone before its tasks are merged in. */
    val settings: RemoteDoc? = null,
    val items: List<RemoteDoc> = emptyList(),
    val calls: List<RemoteDoc> = emptyList(),
    val places: List<RemoteDoc> = emptyList(),
    val shops: List<RemoteDoc> = emptyList()
)

/**
 * Product–shop links have no id of their own; the pair is the key and the newer of "last price at" and
 * "deleted at" decides. A link from a restored copy replaces the phone's only when it is strictly newer,
 * so restoring an older copy never rolls back a newer price or brings back a link deleted since.
 */
fun mergeLinks(current: List<ProductLink>, incoming: List<ProductLink>): List<ProductLink> {
    fun stamp(l: ProductLink) = maxOf(l.lastAt, l.deletedAt ?: 0L)
    val out = LinkedHashMap<Pair<Long, Long>, ProductLink>()
    current.forEach { out[it.productId to it.shopId] = it }
    incoming.forEach { inc ->
        val ex = out[inc.productId to inc.shopId]
        if (ex == null || stamp(inc) > stamp(ex)) out[inc.productId to inc.shopId] = inc
    }
    return out.values.toList()
}

/**
 * The alarms a call reminder owns that are still ahead of [now]: its next occurrence (a recurring
 * reminder that is not done) and a running snooze. A set-aside cancels every call alarm, so a restore
 * must arm these again; nothing in the past is armed, so a restore never rings at once.
 */
fun callRearms(r: CallReminder, now: Long): List<Pair<Int, Long>> {
    if (r.deletedAt != null || r.done) return emptyList()
    val out = ArrayList<Pair<Int, Long>>()
    r.recurAt?.let { if (r.repeatMode != "OFF" && it > now) out += AlarmScheduler.TYPE_CRECUR to it }
    r.snoozedUntil?.let { if (it > now) out += AlarmScheduler.TYPE_CSNOOZE to it }
    return out
}

/**
 * An open Settings page keeps a snapshot to offer "Discard". After an account boundary that snapshot
 * describes the previous state, so it is replaced by the current settings (null stays null: no page open).
 */
fun snapshotAfterAccountChange(snapshot: AppSettings?, current: AppSettings): AppSettings? =
    if (snapshot == null) null else current

/** A settings document is adopted only at the current sync schema and when it carries the settings. */
fun settingsDocUsable(schemaVer: Int, json: String?): Boolean = schemaVer >= SyncRepo.SYNC_SCHEMA && !json.isNullOrBlank()

/** Any record at all counts, tombstones included: an upload must never happen by assumption. */
fun blobHasData(b: SetAsideBlob): Boolean =
    b.items.isNotEmpty() || b.calls.isNotEmpty() || b.places.isNotEmpty() || b.shops.isNotEmpty() ||
        b.cities.isNotEmpty() || b.chains.isNotEmpty() || b.products.isNotEmpty() || b.productLinks.isNotEmpty() ||
        b.shopLists.isNotEmpty() || b.taskLists.isNotEmpty() || b.shopUntracked.isNotEmpty()

/** "42 items, 6 call reminders and 3 lists" for the sheet, counting what is live. */
fun countsText(b: SetAsideBlob): String {
    val items = b.items.count { it.deletedAt == null }
    val calls = b.calls.count { it.deletedAt == null }
    val lists = b.shopLists.count { it.deletedAt == null } + b.taskLists.count { it.deletedAt == null }
    fun n(count: Int, one: String, many: String) = "$count ${if (count == 1) one else many}"
    return "${n(items, "item", "items")}, ${n(calls, "call reminder", "call reminders")} and ${n(lists, "list", "lists")}"
}

/** Latest-wins merge by id for restoring a set-aside copy; nothing existing is removed. */
fun <T> mergeLatest(current: List<T>, incoming: List<T>, id: (T) -> Long, stamp: (T) -> Long): List<T> {
    val out = LinkedHashMap<Long, T>()
    current.forEach { out[id(it)] = it }
    incoming.forEach { inc ->
        val ex = out[id(inc)]
        if (ex == null || stamp(inc) >= stamp(ex)) out[id(inc)] = inc
    }
    return out.values.toList()
}

// ------------------------------------------------------------------------------------------------
// Phone-side plumbing
// ------------------------------------------------------------------------------------------------

/** What a check found, kept for the sheet. */
data class LoginCheckResult(
    val outcome: LoginOutcome,
    val device: DeviceData,
    val cloud: CloudArea,
    val email: String?,
    val ownerEmail: String?,
    val counts: String,
    /** False when the account has records but no settings document: the phone then creates it. */
    val settingsDoc: Boolean = cloud == CloudArea.HAS_DATA
)

object LoginGate {
    private const val PREFS = "remindly_device"          // device-only: never synced, never in a backup
    private const val K_UID = "linkedUid"
    private const val K_EMAIL = "linkedEmail"
    private const val K_CHECKED = "linkChecked"
    private const val K_AWAIT_SETTINGS = "awaitSettings" // the uid whose settings document must arrive before the phone sends its own

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    /** The sheet (B, D, F, G) is shown while this is non-null. */
    val pending = MutableStateFlow<LoginCheckResult?>(null)
    val busy = MutableStateFlow(false)
    /** A one-line message for cases that need no question (A, C) and for results of a choice. */
    val notice = MutableStateFlow<String?>(null)
    /** True while sync is waiting for the account to be checked (Settings shows "Check this account"). */
    val waiting = MutableStateFlow(false)
    /**
     * Counts account boundaries: data set aside, the phone linked to a Google ID, the account's settings
     * downloaded. A Settings page that is open took its "before" snapshot on the other side of the
     * boundary; the main screen follows this and rebases the snapshot, so "Discard" cannot bring the
     * previous state (another ID's topics, icons or spend) back.
     */
    val accountEpoch = MutableStateFlow(0)
    fun accountBoundary() { accountEpoch.value = accountEpoch.value + 1 }
    /**
     * Counts set-asides. Every open editor, dialog and Undo on screen holds a copy of a record that was
     * just removed, and "Save" would write it back into the newly linked account. The main screen is
     * rebuilt from scratch when this changes, so nothing that was open survives a set-aside.
     */
    val setAsideEpoch = MutableStateFlow(0)
    /** Counts sign-outs done from the failed-check sheet, so an open Settings page can follow. */
    val signedOut = MutableStateFlow(0)

    @Volatile private var autoCheckedFor: String? = null
    /**
     * Counts every time the open question is withdrawn (Cancel, Sign out, the sheet dismissed, a sign-out
     * elsewhere, a new check). A chosen step that was still reading the cloud compares it before it
     * changes anything, so a withdrawn question can never link or upload afterwards.
     */
    @Volatile private var questionEpoch = 0
    private fun withdrawQuestion() { questionEpoch++ }
    /** Set by a set-aside so the message of the check that follows still says where the data went. */
    @Volatile private var justSetAside = false

    /** What [finish] did: linked and syncing, nothing done, or the phone changed and must be checked again. */
    internal enum class Done { LINKED, NOTHING, RECHECK }

    private fun prefs(context: Context) = context.applicationContext.getSharedPreferences(PREFS, Context.MODE_PRIVATE)

    fun linkedUid(context: Context): String? =
        runCatching { prefs(context).getString(K_UID, null)?.takeIf { it.isNotEmpty() } }.getOrNull()

    fun linkedEmail(context: Context): String? =
        runCatching { prefs(context).getString(K_EMAIL, null)?.takeIf { it.isNotEmpty() } }.getOrNull()

    fun linkChecked(context: Context): Boolean = runCatching { prefs(context).getBoolean(K_CHECKED, false) }.getOrDefault(false)

    fun link(context: Context, uid: String?, email: String?) {
        runCatching {
            prefs(context).edit().apply {
                if (uid.isNullOrEmpty()) { remove(K_UID); remove(K_EMAIL) } else { putString(K_UID, uid); putString(K_EMAIL, email ?: "") }
                remove(K_AWAIT_SETTINGS)       // a wait belongs to one link too
                putBoolean(K_CHECKED, true)
            }.commit()
        }.onFailure { Logger.e(context, "LOGIN", it, "account link could not be saved; sync stays off") }
        if (!uid.isNullOrEmpty()) waiting.value = false
        // Account switcher (design D4): the data on screen now belongs to this ID; remember it as a saved account.
        if (!uid.isNullOrEmpty()) runCatching { Accounts.onLinked(context.applicationContext, uid, email) }
            .onFailure { Logger.e(context, "ACCOUNT", it, "the linked Google ID could not be saved as an account") }
    }

    /**
     * Account switcher (design D4): the active folder changed, so the link follows it — the data now on screen
     * belongs to [uid] (null = to no Google ID yet). Unlike [link] this is not a login-check result: it records
     * no account and leaves a pending wait for that ID's settings alone.
     */
    fun restoreLink(context: Context, uid: String?, email: String?) {
        runCatching {
            prefs(context).edit().apply {
                if (uid.isNullOrEmpty()) { remove(K_UID); remove(K_EMAIL) } else { putString(K_UID, uid); putString(K_EMAIL, email ?: "") }
                putBoolean(K_CHECKED, true)
            }.commit()
        }.onFailure { Logger.e(context, "ACCOUNT", it, "the account link could not follow the switch; sync stays off") }
        withdrawQuestion()
        pending.value = null
        waiting.value = false
        autoCheckedFor = null
    }

    private fun currentUid(): String? = SyncAuth.current()
    private fun currentEmail(context: Context): String? = SyncAuth.currentEmail(context)

    /**
     * Linked to an account whose settings must win the first exchange: remembered on the phone, because
     * "wait for the account's settings" kept only in memory is lost when the app is closed before they
     * arrive, and a new process would then send the phone's settings over the account's.
     */
    private fun awaitAccountSettings(context: Context, uid: String) {
        runCatching { prefs(context).edit().putString(K_AWAIT_SETTINGS, uid).commit() }
            .onFailure { Logger.e(context, "LOGIN", it, "the wait for the account's settings could not be saved") }
    }

    /** Account switcher: after the cloud read on switching back, the account's own settings win the first exchange. */
    fun expectAccountSettingsFirst(context: Context, uid: String) = awaitAccountSettings(context, uid)

    fun awaitingAccountSettings(context: Context, uid: String?): Boolean =
        !uid.isNullOrEmpty() && runCatching { prefs(context).getString(K_AWAIT_SETTINGS, null) }.getOrNull() == uid

    /** The account's settings arrived (or the server says it has none to adopt): the wait is over. */
    fun accountSettingsArrived(context: Context) {
        val p = prefs(context)
        if (p.contains(K_AWAIT_SETTINGS)) p.edit().remove(K_AWAIT_SETTINGS).commit()
    }

    /** The account's records for a merge; tests replace it (there is no Firestore in unit tests). */
    @Volatile internal var readAccount: suspend (Context, String) -> AccountRecords? = SyncRepo::readAccountRecords

    /** The cloud probe; tests replace it (there is no Firestore in unit tests). */
    @Volatile internal var probe: suspend (Context, String) -> CloudProbe = ::probeCloud

    /**
     * Once per phone, at app start and before sync may start: a phone that was already signed in with
     * Cloud sync on is linked to that ID silently. Marking the link "checked" here is what stops a
     * LATER first sign-in (with the sync switch still on) from being mistaken for an upgrade.
     */
    fun applyUpgradeLink(context: Context) {
        runCatching {
            if (linkChecked(context)) return
            val on = runCatching { SettingsStore.s.value.cloudSync }.getOrDefault(false)
            val uid = upgradeLink(false, linkedUid(context), on, currentUid())
            if (uid != null) {
                link(context, uid, currentEmail(context))
                Logger.e(context, "LOGIN", null, "this phone was already syncing; linked to ${shortEmail(currentEmail(context))}")
            } else prefs(context).edit().putBoolean(K_CHECKED, true).commit()
        }.onFailure { Logger.e(context, "LOGIN", it, "upgrade link failed; sync stays off until the account is checked") }
    }

    /** The gate. False = nothing may be uploaded or downloaded for this uid yet. */
    fun allows(context: Context, uid: String?): Boolean = mayUpload(linkedUid(context), uid)

    /** Called by SyncRepo when the gate refused: run the check by itself, once per sign-in. */
    fun onBlocked(context: Context, uid: String) {
        waiting.value = true
        if (autoCheckedFor == uid) return
        autoCheckedFor = uid
        runCheck(context)
    }

    fun snapshot(ownerEmail: String? = null, now: Long = System.currentTimeMillis()): SetAsideBlob {
        val s = SettingsStore.s.value
        return SetAsideBlob(
            ownerEmail = ownerEmail, createdAt = now,
            items = ItemStore.items.value, calls = CallStore.calls.value, places = PlaceStore.places.value,
            shops = ShopStore.shops.value, cities = CityStore.cities.value, chains = ChainStore.chains.value,
            products = ProductStore.products.value, productLinks = ProductStore.links.value,
            tasksGroups = s.tasksGroups, shopGroups = s.shopGroups, learnTopics = s.learnTopics,
            shopLists = s.shopLists, taskLists = s.taskLists,
            groupIcons = s.groupIcons, shopGroupOrder = s.shopGroupOrder,
            shopDefaultGroup = s.shopDefaultGroup, shopDefaultListId = s.shopDefaultListId,
            shopUntracked = s.shopUntracked
        )
    }

    fun deviceHasData(): Boolean = blobHasData(snapshot())

    /**
     * Is the ID's cloud area empty? Server reads only (never the offline cache, which would call an
     * unread account "empty"). Any failure or a slow network answers UNKNOWN, so nothing is uploaded.
     */
    suspend fun probeCloud(context: Context, uid: String): CloudProbe = runCatching {
        withTimeout(20_000) {
            val root = FirebaseFirestore.getInstance().collection("users").document(uid)
            val settings = root.collection("settings").document("app").get(Source.SERVER).await()
            if (settings.exists()) {
                // Sync adopts a settings document only when its schema is current and it carries the
                // settings; any other document is treated as "none yet", so the phone writes its own.
                val usable = settingsDocUsable(
                    runCatching { settings.getLong("schemaVer")?.toInt() ?: 0 }.getOrDefault(0),
                    runCatching { settings.getString("json") }.getOrNull()
                )
                if (!usable) Logger.e(context, "LOGIN", null, "the account's settings document cannot be adopted; this phone will write its own")
                return@withTimeout CloudProbe(CloudArea.HAS_DATA, usable)
            }
            for (name in listOf("items", "calls", "places", "shops")) {
                if (!root.collection(name).limit(1).get(Source.SERVER).await().isEmpty) {
                    Logger.e(context, "LOGIN", null, "the account has records but no settings document; this phone will create it")
                    return@withTimeout CloudProbe(CloudArea.HAS_DATA, settingsDoc = false)
                }
            }
            CloudProbe(CloudArea.EMPTY)
        }
    }.getOrElse {
        Logger.e(context, "LOGIN", it, "the cloud area could not be read; nothing is uploaded")
        CloudProbe(CloudArea.UNKNOWN)
    }

    /** Runs the check. A and C continue by themselves; B, D, F and G open the sheet. */
    fun runCheck(context: Context) {
        val app = context.applicationContext
        val uid = currentUid() ?: return
        if (busy.value) return
        busy.value = true
        scope.launch {
            var recheck = false
            try {
                val device = classifyDevice(deviceHasData(), linkedUid(app), uid)
                val probed = if (needsCloudCheck(device)) probe(app, uid) else CloudProbe(CloudArea.UNKNOWN)
                val cloud = probed.area
                // The session changed while the check ran (an account switch, a sign-out): this result belongs to
                // nobody on screen. The ID that is signed in now may have been refused its own check because this
                // one was still busy, so the gate is asked again once this one has ended.
                if (currentUid() != uid) { recheck = currentUid() != null; return@launch }
                val outcome = decideLogin(device, cloud)
                val result = LoginCheckResult(
                    outcome, device, cloud, currentEmail(app), linkedEmail(app), countsText(snapshot()), probed.settingsDoc
                )
                Logger.e(app, "LOGIN", null, "check for ${shortEmail(result.email)}: device=$device cloud=$cloud outcome=$outcome")
                when (outcome) {
                    LoginOutcome.NORMAL_SYNC -> { waiting.value = false; SyncRepo.startIfEnabled(app) }
                    LoginOutcome.START_FRESH, LoginOutcome.DOWNLOAD -> recheck = finish(app, result, LoginChoice.LINK_ONLY) == Done.RECHECK
                    else -> pending.value = result
                }
            } catch (t: Throwable) {
                Logger.e(app, "LOGIN", t, "login check failed; nothing was uploaded")
                pending.value = LoginCheckResult(LoginOutcome.CHECK_FAILED, DeviceData.EMPTY, CloudArea.UNKNOWN, currentEmail(app), null, "")
            } finally {
                busy.value = false
                if (recheck) recheckNow(app)
            }
        }
    }

    /** The phone's state changed under a check (or was just set aside): let the gate start a fresh one. */
    private fun recheckNow(context: Context) {
        autoCheckedFor = null
        runCatching { SyncRepo.startIfEnabled(context) }
            .onFailure { Logger.e(context, "LOGIN", it, "the follow-up check could not start; sync stays off") }
    }

    /** The person's choice in the sheet. */
    fun choose(context: Context, check: LoginCheckResult, choice: LoginChoice) {
        val app = context.applicationContext
        if (busy.value) return
        busy.value = true
        scope.launch {
            var recheck = false
            try {
                var result = check
                var account: AccountRecords? = null
                val uid = currentUid() ?: return@launch
                val epoch = questionEpoch
                // A read takes time. Cancel, Sign out, a dismissed sheet or a different Google ID in the
                // meantime withdraws the choice: nothing is backed up, linked or uploaded.
                fun withdrawn(): Boolean {
                    if (questionEpoch == epoch && currentUid() == uid) return false
                    Logger.e(app, "LOGIN", null, "the question was withdrawn while the cloud was read; $choice was not carried out")
                    return true
                }
                // F "merge" was decided without reading the cloud: read it now, so the account's own
                // settings can win the first exchange. No answer = nothing is uploaded.
                if (choice == LoginChoice.BACKUP_AND_MERGE && result.cloud == CloudArea.UNKNOWN) {
                    val probed = probe(app, uid)
                    if (withdrawn()) return@launch
                    if (probed.area == CloudArea.UNKNOWN) {
                        pending.value = result.copy(outcome = LoginOutcome.CHECK_FAILED)
                        return@launch
                    }
                    result = result.copy(cloud = probed.area, settingsDoc = probed.settingsDoc)
                }
                // Merging into an account that has data: read its records first, so the phone's records are
                // reconciled with them before any is sent. No answer = nothing is uploaded.
                if (choice == LoginChoice.BACKUP_AND_MERGE && result.cloud == CloudArea.HAS_DATA) {
                    account = readAccount(app, uid)
                    if (withdrawn()) return@launch
                    if (account == null) {
                        pending.value = result.copy(outcome = LoginOutcome.CHECK_FAILED)
                        return@launch
                    }
                }
                recheck = finish(app, result, choice, account) == Done.RECHECK
            } catch (t: Throwable) {
                Logger.e(app, "LOGIN", t, "the chosen step could not be completed; sync stays off")
                notice.value = "Cloud sync was not started: ${t.message ?: "unexpected error"}"
            } finally { busy.value = false }
            if (recheck) recheckNow(app)
        }
    }

    /**
     * Carries out a choice. NOTHING (and no upload) when the choice is not offered for the outcome or
     * the backup / set-aside copy could not be written; RECHECK when the phone's state is no longer the
     * one the check looked at, or was just set aside; LINKED when the phone now belongs to the ID.
     */
    internal fun finish(context: Context, check: LoginCheckResult, choice: LoginChoice, account: AccountRecords? = null): Done {
        val uid = currentUid()
        if (uid == null || choice !in allowedChoices(check.outcome)) { pending.value = null; return Done.NOTHING }
        val mergeIntoData = choice == LoginChoice.BACKUP_AND_MERGE && check.cloud == CloudArea.HAS_DATA
        if (mergeIntoData && account == null) {
            // Never replay the phone's records over an account whose records were not read.
            Logger.e(context, "LOGIN", null, "merge refused: the account's records were not read")
            notice.value = "The account's data could not be read, so nothing was uploaded."
            return Done.NOTHING
        }
        if (classifyDevice(deviceHasData(), linkedUid(context), uid) != check.device) {
            // Only valid for the state it looked at: check again instead of acting on stale facts.
            pending.value = null
            return Done.RECHECK
        }
        when (choice) {
            LoginChoice.SET_ASIDE_THEN_LINK -> {
                val owner = if (check.device == DeviceData.OTHER_ACCOUNT) check.ownerEmail else null
                val file = SetAside.write(context, snapshot(owner))
                if (file == null) {
                    notice.value = "The set-aside copy could not be written, so nothing was changed."
                    return Done.NOTHING
                }
                SetAside.clearDevice(context)
                link(context, null, null)
                pending.value = null
                justSetAside = true
                notice.value = SET_ASIDE_NOTE
                // The phone is now empty and unlinked: the same check decides A (new) or C (existing).
                return Done.RECHECK
            }
            LoginChoice.BACKUP_AND_MERGE -> {
                val name = "pre-cloud-sync-" + setAsideFileName(null, System.currentTimeMillis()).removePrefix(SET_ASIDE_PREFIX + "no-account-")
                if (!Backup.writeNamedBackup(context, name, Backup.exportDataJson())) {
                    notice.value = "The backup could not be written, so nothing was uploaded."
                    return Done.NOTHING
                }
                // With the backup safe: take the account's records into the phone first (the newer change
                // wins per record), so what is sent afterwards can never be older than what the account has.
                if (account != null) {
                    val merged = runCatching { SyncRepo.applyAccountRecords(context, account) }
                        .onFailure { Logger.e(context, "LOGIN", it, "the account's records could not be merged into the phone; nothing is uploaded") }
                    if (merged.isFailure) {
                        notice.value = "The account's data could not be merged, so nothing was uploaded. The backup was saved."
                        return Done.NOTHING
                    }
                }
            }
            LoginChoice.LINK_ONLY -> Unit
        }
        // The account already has data: its settings (and the lists they carry) win the first exchange.
        val accountWins = accountSettingsWinFirst(check.cloud, check.settingsDoc)
        SyncRepo.primeFirstSync(accountWins)
        link(context, uid, currentEmail(context))
        // Saved on the phone: until the account's settings arrive nothing of the phone's settings is sent,
        // also after the app is closed or a preference is changed. The phone's untracked spend stays in its
        // settings meanwhile and is merged in at that first exchange (see SyncRepo.applySettings).
        if (accountWins) awaitAccountSettings(context, uid)
        accountBoundary()
        pending.value = null
        val line = when (check.outcome) {
            LoginOutcome.START_FRESH -> "New account. Starting fresh; sync is on."
            LoginOutcome.DOWNLOAD -> "Found your data. Downloading it to this phone."
            else -> "Backup saved. Cloud sync is on."
        }
        notice.value = if (justSetAside) "$line $SET_ASIDE_NOTE" else line
        justSetAside = false
        Logger.e(context, "LOGIN", null, "this phone is now linked to ${shortEmail(currentEmail(context))} ($choice)")
        runCatching { SyncRepo.startIfEnabled(context) }
            .onFailure { Logger.e(context, "LOGIN", it, "sync could not start after linking") }
        return Done.LINKED
    }

    const val SET_ASIDE_NOTE = "This phone's earlier data was set aside; find it in Settings → Backup & Restore."

    /** "Cancel" in B, D, F: Cloud sync is switched off; the Google sign-in (PIN recovery, calendar) stays. */
    fun cancel(context: Context) {
        withdrawQuestion()
        pending.value = null
        runCatching {
            SettingsStore.update { it.copy(cloudSync = false) }
            SyncRepo.stop()
        }.onFailure { Logger.e(context, "LOGIN", it, "could not switch Cloud sync off after a cancelled check") }
        waiting.value = false
        notice.value = "Cloud sync is off. Nothing was uploaded and this phone's data was not changed."
    }

    /** "Sign out" in G. */
    fun signOut(context: Context) {
        withdrawQuestion()
        pending.value = null
        // Account switcher (design D4): signing out leaves the account's folder; an ID that never got past this
        // check holds nothing and is not kept.
        runCatching { Accounts.signOutActive(context) }
            .onFailure { Logger.e(context, "LOGIN", it, "sign-out after a failed check failed") }
        waiting.value = false
        autoCheckedFor = null
        signedOut.value = signedOut.value + 1
        notice.value = "Signed out. Nothing was uploaded."
    }

    /** "Try again" in G and "Check this account" in Settings. */
    fun retry(context: Context) {
        withdrawQuestion()
        pending.value = null
        autoCheckedFor = currentUid()
        runCheck(context)
    }

    /** Sheet dismissed: nothing changes (a chosen step still reading the cloud is dropped), sync keeps waiting. */
    fun later() { withdrawQuestion(); pending.value = null }

    /** Signing out ends any open question; the link stays, because the data still belongs to that ID. */
    fun onSignedOut() {
        withdrawQuestion()
        pending.value = null
        waiting.value = false
        autoCheckedFor = null
    }

    /** Tests only. */
    internal fun resetForTest(context: Context) {
        prefs(context).edit().remove(K_UID).remove(K_EMAIL).remove(K_CHECKED).commit()
        pending.value = null; busy.value = false; notice.value = null; waiting.value = false; autoCheckedFor = null
        justSetAside = false
        questionEpoch = 0
        prefs(context).edit().remove(K_AWAIT_SETTINGS).commit()
        probe = ::probeCloud
        readAccount = SyncRepo::readAccountRecords
    }
}

/**
 * The set-aside copy: a full snapshot of what the phone clears, kept until the person deletes it. The
 * app-private file is the one Settings lists and restores; a second copy in Documents/Remindly (the
 * same place as the daily backups) is best effort. Neither name matches the daily "remindly-data-"
 * pattern, so the keep-newest-7 clean-up never removes them.
 */
object SetAside {
    fun dir(context: Context): File = File(context.applicationContext.filesDir, "set-aside")

    fun files(context: Context): List<File> = runCatching {
        dir(context).listFiles { f -> isSetAsideFile(f.name) }?.sortedByDescending { it.lastModified() } ?: emptyList()
    }.getOrElse { Logger.e(context, "LOGIN", it, "set-aside copies could not be listed"); emptyList() }

    fun parse(json: String): SetAsideBlob? = runCatching {
        val b = gson.fromJson(json, SetAsideBlob::class.java) ?: return@runCatching null
        if (b.kind != "remindly-set-aside") return@runCatching null
        @Suppress("USELESS_ELVIS")   // Gson leaves absent lists null
        b.copy(
            items = (b.items ?: emptyList()).map(::healItem),
            calls = (b.calls ?: emptyList()).map(::healCall),
            places = (b.places ?: emptyList()).map(::healPlace),
            shops = (b.shops ?: emptyList()).map(::healShop),
            cities = (b.cities ?: emptyList()).map(::healCity),
            chains = (b.chains ?: emptyList()).map(::healChain),
            products = (b.products ?: emptyList()).map(::healProduct),
            productLinks = (b.productLinks ?: emptyList()).map(::healLink),
            tasksGroups = b.tasksGroups ?: emptyList(),
            shopGroups = b.shopGroups ?: emptyList(),
            learnTopics = b.learnTopics ?: emptyList(),
            shopLists = (b.shopLists ?: emptyList()).map(::healShopList),
            taskLists = (b.taskLists ?: emptyList()).mapNotNull { runCatching { healTaskList(it) }.getOrNull() },
            // Absent in copies written before these fields were kept.
            groupIcons = b.groupIcons ?: emptyMap(),
            shopGroupOrder = b.shopGroupOrder ?: emptyList(),
            shopDefaultGroup = b.shopDefaultGroup ?: "",
            shopUntracked = Backup.healSpend(b.shopUntracked)
        )
    }.getOrNull()

    /** Writes the copy and reads it back. Null = it could not be written or verified; clear nothing. */
    fun write(context: Context, blob: SetAsideBlob): File? = runCatching {
        val folder = dir(context).apply { mkdirs() }
        var name = setAsideFileName(blob.ownerEmail, blob.createdAt)
        var n = 2
        while (File(folder, name).exists()) name = setAsideFileName(blob.ownerEmail, blob.createdAt).removeSuffix(".json") + "-${n++}.json"
        val json = gson.toJson(blob)
        val tmp = File(folder, "$name.tmp")
        tmp.writeText(json)
        val file = File(folder, name)
        if (!tmp.renameTo(file)) { tmp.delete(); error("rename failed") }
        val back = parse(file.readText())
        if (back == null || back.items.size != blob.items.size || back.calls.size != blob.calls.size ||
            back.shops.size != blob.shops.size || back.places.size != blob.places.size) {
            file.delete()
            error("read-back did not match")
        }
        // Best effort: a copy beside the daily backups, in the standard data format the Import screen reads.
        runCatching {
            Backup.writeNamedBackup(
                context, name,
                gson.toJson(
                    Backup.DataBlob(
                        items = blob.items, calls = blob.calls, places = blob.places,
                        tasksGroups = blob.tasksGroups, shopGroups = blob.shopGroups, learnTopics = blob.learnTopics,
                        shopLists = blob.shopLists, taskLists = blob.taskLists, shopUntracked = blob.shopUntracked
                    )
                )
            )
        }
        Logger.e(context, "LOGIN", null, "this phone's data was set aside as $name")
        file
    }.getOrElse { Logger.e(context, "LOGIN", it, "the set-aside copy could not be written; nothing was cleared"); null }

    /**
     * Clears every record on the phone after the copy is safe. Alarms of the removed records are
     * cancelled first (every armed type, the same lists delete uses), geofences are re-registered from
     * the now-empty stores, and calendar events Remindly wrote are removed. Preferences stay, except the
     * ones that name the removed lists and groups (icons, list order, default list) and the untracked
     * spend per month: those belong to the person and go with the records.
     */
    fun clearDevice(context: Context) {
        val items = ItemStore.items.value
        val calls = CallStore.calls.value
        runCatching {
            items.forEach { AlarmScheduler.cancelForItem(context, it.id); Engine.cancelPending(it.id) }
            // A "Done" still counting down holds the record and would write it back after the clear.
            calls.forEach { AlarmScheduler.cancelForCall(context, it.id); CallEngine.cancelPending(it.id) }
            Ack.dismiss()        // an "Undo" still on screen holds a removed record too
            ShopStore.shops.value.forEach { AlarmScheduler.cancelShopArrive(context, it.id) }
            SettingsStore.s.value.shopLists.forEach { AlarmScheduler.cancelShoppingDay(context, it.id) }
        }.onFailure { Logger.e(context, "LOGIN", it, "some alarms of set-aside data could not be cancelled") }
        runCatching {
            items.forEach { CalSync.removeItem(context, it) }
            calls.forEach { CalSync.removeCall(context, it) }
        }.onFailure { Logger.e(context, "LOGIN", it, "calendar events of set-aside data could not be removed") }
        ItemStore.replaceAll(emptyList())
        CallStore.replaceAll(emptyList())
        PlaceStore.replaceAll(emptyList())
        ShopStore.replaceAll(emptyList())
        CityStore.replaceAll(emptyList())
        ChainStore.replaceAll(emptyList())
        ProductStore.replaceAll(emptyList(), emptyList())
        // Lists, groups, every setting that names them (icons, order, default list) and the untracked spend.
        SettingsStore.update { withoutAccountData(it) }
        runCatching {
            AlarmScheduler.rescheduleAll(context)
            Geofencer.registerAll(context)
        }.onFailure { Logger.e(context, "LOGIN", it, "alarms or geofences could not be refreshed after a set-aside") }
        runCatching { RemindlyWidget.refresh(context); TodayWidget.refresh(context) }
        ShopCompletePrompt.clear()       // a checkout prompt holds the item it was opened for
        LoginGate.setAsideEpoch.value = LoginGate.setAsideEpoch.value + 1
        LoginGate.accountBoundary()
    }

    /** Brings a copy back by merging (latest wins per id); nothing on the phone is removed. */
    fun restore(context: Context, file: File): SetAsideBlob? {
        val blob = runCatching { parse(file.readText()) }.getOrNull()
        if (blob == null) { Logger.e(context, "LOGIN", null, "set-aside copy ${file.name} could not be read; left untouched"); return null }
        return runCatching {
            Backup.mergeData(
                context,
                Backup.DataBlob(
                    items = blob.items, calls = blob.calls, places = blob.places,
                    tasksGroups = blob.tasksGroups, shopGroups = blob.shopGroups, learnTopics = blob.learnTopics,
                    shopLists = blob.shopLists, taskLists = blob.taskLists
                )
            )
            ShopStore.replaceAll(mergeLatest(ShopStore.shops.value, blob.shops, { it.id }, { it.updatedAt }))
            CityStore.replaceAll(mergeLatest(CityStore.cities.value, blob.cities, { it.id }, { it.updatedAt }))
            ChainStore.replaceAll(mergeLatest(ChainStore.chains.value, blob.chains, { it.id }, { it.updatedAt }))
            val links = mergeLinks(ProductStore.links.value, blob.productLinks)
            ProductStore.replaceAll(mergeLatest(ProductStore.products.value, blob.products, { it.id }, { it.updatedAt }), links)
            // Icons of groups that are not lists, the default list and the untracked spend come back too.
            // What the phone has now wins (a month the phone already has keeps the phone's amount, so
            // restoring twice never adds up); list order and list icons are rebuilt from the list records.
            SettingsStore.update { s ->
                val default = s.shopDefaultListId
                    ?: blob.shopDefaultListId?.takeIf { id -> liveLists(s.shopLists).any { it.id == id } }
                mirrorListsIntoSettings(
                    s.copy(
                        groupIcons = blob.groupIcons + s.groupIcons, shopDefaultListId = default,
                        shopUntracked = blob.shopUntracked + s.shopUntracked
                    )
                )
            }
            Geofencer.registerAll(context)
            // Item and shopping-day alarms were re-armed by the merge above; call alarms are not part of
            // that sweep, and the set-aside cancelled them, so arm what is still ahead for the restored calls.
            runCatching {
                val now = System.currentTimeMillis()
                blob.calls.mapNotNull { CallStore.get(it.id) }.forEach { call ->
                    callRearms(call, now).forEach { (type, at) -> AlarmScheduler.scheduleAt(context, at, type, call.id) }
                }
            }.onFailure { Logger.e(context, "LOGIN", it, "call alarms of ${file.name} could not be armed again") }
            runCatching { RemindlyWidget.refresh(context); TodayWidget.refresh(context) }
            blob
        }.getOrElse { Logger.e(context, "LOGIN", it, "restoring ${file.name} failed"); null }
    }

    fun delete(context: Context, file: File): Boolean = runCatching {
        isSetAsideFile(file.name) && file.parentFile?.canonicalPath == dir(context).canonicalPath && file.delete()
    }.getOrElse { Logger.e(context, "LOGIN", it, "deleting ${file.name} failed"); false }
}
