package com.krishna.remindly

import android.content.Context
import com.google.android.gms.auth.api.signin.GoogleSignIn
import com.google.android.gms.auth.api.signin.GoogleSignInOptions
import com.google.firebase.auth.FirebaseAuth
import com.google.firebase.auth.GoogleAuthProvider
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import java.io.File

/*
 * Account switcher (approved design D4): the phone remembers up to five Google IDs and keeps each one's data
 * in its own folder. One ID is active at a time; reminders, shop arrivals and call reminders ring for the
 * active ID only.
 *
 *  - The rules are pure functions (tested without Android): the saved list, the cap, folders, names and
 *    colours, what "linked" means, the order of a switch, and the "Missed while away" summary.
 *  - AccountStore keeps files/accounts.json.
 *  - Accounts is the engine: pause → sign in → silence → swap → re-arm → sync, all or nothing.
 *
 * The data that was on the phone before this version stays exactly where it is (the app's files folder):
 * accounts.json only records that this folder belongs to the Google ID the phone was linked to, or to
 * "This phone, no account". Only IDs added later get a folder of their own under files/accounts/.
 */

// ---------------------------------------------------------------- the rules (pure)

const val MAX_ACCOUNTS = 5

/** Five colours, one per possible account (the same five Windows profiles use). */
val ACCOUNT_COLOURS = listOf("#2563EB", "#C2410C", "#15803D", "#7E22CE", "#BE123C")

/** One Google ID saved on this phone. */
data class SavedAccount(
    val uid: String = "",
    val email: String = "",
    val name: String = "",
    val colour: String = "",
    /** "" = the app's files folder, where data always lived; otherwise a folder under it. */
    val folder: String = "",
    /** The login check finished for this ID, so the data in its folder belongs to it. */
    val linked: Boolean = false,
    /** When it last stopped being the active account (for "Missed while away"). 0 = never paused. */
    val pausedAt: Long = 0L,
    /**
     * Set when a linked account is paused: other devices may change its records meanwhile, so after switching back
     * the account's cloud records are read and merged into the phone BEFORE anything is sent. Cleared by that read.
     */
    val needsCloudRead: Boolean = false
)

data class AccountsFile(
    val ver: Int = 1,
    /** uid of the active account; "" = "This phone, no account". */
    val active: String = "",
    val accounts: List<SavedAccount> = emptyList(),
    /** Folder of the data that belongs to no account: "" = the app's files folder, null = there is none yet. */
    val localFolder: String? = "",
    /** False once "Do not ask again" was ticked on the switch confirmation. */
    val confirmSwitch: Boolean = true
)

/** What "Missed while away" shows after switching back to an account. */
data class MissedSummary(val account: String, val titles: List<String>)

/** The steps of a switch, in the order they run. A failure before SWAP changes nothing; after it, the swap is undone. */
enum class SwitchStep { PAUSE, SIGN_IN, SILENCE, SWAP, REARM, SYNC }

fun switchOrder(): List<SwitchStep> =
    listOf(SwitchStep.PAUSE, SwitchStep.SIGN_IN, SwitchStep.SILENCE, SwitchStep.SWAP, SwitchStep.REARM, SwitchStep.SYNC)

const val LOCAL_ACCOUNT_FOLDER = "accounts/local"
const val NO_ACCOUNT_NAME = "This phone"

/** Gson leaves absent fields null and lets anything through: make the file safe to use. */
fun healAccounts(raw: AccountsFile?): AccountsFile {
    val r = raw ?: return AccountsFile()
    @Suppress("USELESS_ELVIS", "UNNECESSARY_SAFE_CALL")
    val list = (r.accounts ?: emptyList()).filter { it != null && !it.uid.isNullOrBlank() }.map {
        SavedAccount(
            uid = it.uid.trim(), email = (it.email ?: "").trim(), name = (it.name ?: "").trim(), colour = it.colour ?: "",
            folder = safeFolder(it.folder ?: ""), linked = it.linked, pausedAt = it.pausedAt, needsCloudRead = it.needsCloudRead
        )
    }.distinctBy { it.uid }
    val named = ArrayList<SavedAccount>()
    for (a in list) {
        val name = a.name.ifBlank { accountNameFromEmail(a.email, named.map { it.name }) }
        val colour = a.colour.takeIf { c -> ACCOUNT_COLOURS.any { it.equals(c, true) } } ?: nextAccountColour(named)
        named += a.copy(name = name, colour = colour)
    }
    @Suppress("UNNECESSARY_SAFE_CALL", "USELESS_ELVIS")
    val active = (r.active ?: "").takeIf { key -> named.any { it.uid == key } } ?: ""
    val rootTaken = named.any { it.folder.isEmpty() }
    // The no-account data can never share a folder with an account.
    val local = when {
        r.localFolder == null -> null
        r.localFolder.isEmpty() && rootTaken -> null
        else -> safeFolder(r.localFolder).takeIf { f -> named.none { it.folder == f } }
    }
    return AccountsFile(ver = 1, active = active, accounts = named, localFolder = local, confirmSwitch = r.confirmSwitch)
}

/** A folder name can only be "" or a path under accounts/ made of plain characters: never "..", never absolute. */
fun safeFolder(folder: String): String {
    val f = folder.trim().replace('\\', '/').trim('/')
    if (f.isEmpty()) return ""
    val parts = f.split('/')
    if (parts.size != 2 || parts[0] != "accounts") return ""
    val leaf = parts[1].filter { it.isLetterOrDigit() || it == '_' || it == '-' }
    return if (leaf.isEmpty() || leaf != parts[1]) "" else "accounts/$leaf"
}

/** The folder a newly added Google ID gets. */
fun accountFolder(uid: String): String {
    val leaf = uid.filter { it.isLetterOrDigit() || it == '_' || it == '-' }.take(64)
    return "accounts/" + (if (leaf.isEmpty() || leaf.startsWith("local")) "id-" + uid.hashCode().toUInt().toString() else leaf)
}

fun findAccount(file: AccountsFile, uid: String?): SavedAccount? = file.accounts.firstOrNull { it.uid == uid }

fun findAccountByEmail(file: AccountsFile, email: String?): SavedAccount? =
    if (email.isNullOrBlank()) null else file.accounts.firstOrNull { it.email.equals(email.trim(), ignoreCase = true) }

fun activeAccount(file: AccountsFile): SavedAccount? = findAccount(file, file.active)

/** The folder (relative to the app's files folder) the stores read and write right now. */
fun activeFolder(file: AccountsFile): String =
    activeAccount(file)?.folder ?: (file.localFolder ?: "")

fun canAddAccount(file: AccountsFile): Boolean = file.accounts.size < MAX_ACCOUNTS

fun accountCountLabel(file: AccountsFile): String = "${file.accounts.size} of $MAX_ACCOUNTS"

/** The top-bar strip, notification label and widget name the account only while more than one ID is saved. */
fun showsAccountIdentity(file: AccountsFile): Boolean = file.accounts.size > 1

fun nextAccountColour(taken: List<SavedAccount>): String =
    ACCOUNT_COLOURS.firstOrNull { c -> taken.none { it.colour.equals(c, true) } } ?: ACCOUNT_COLOURS[0]

/** "second.id@gmail.com" → "Second id"; a name already in use gets " 2", " 3"… */
fun accountNameFromEmail(email: String?, taken: List<String>): String {
    val local = (email ?: "").substringBefore('@')
    val words = local.map { if (it.isLetterOrDigit()) it else ' ' }.joinToString("").trim().replace(Regex(" +"), " ")
    val base = (if (words.isEmpty()) "Account" else words.replaceFirstChar { it.uppercase() }).take(20).trim()
    if (taken.none { it.equals(base, true) }) return base
    var n = 2
    while (taken.any { it.equals("$base $n", true) }) n++
    return "$base $n"
}

fun accountInitial(name: String?): String =
    name?.firstOrNull { it.isLetterOrDigit() }?.uppercase() ?: "•"

/** "Work · second.id@gmail.com" */
fun accountLabel(a: SavedAccount): String = if (a.email.isBlank()) a.name else "${a.name} · ${a.email}"

/** What a notification carries while more than one ID is saved: the active account's name; else null. */
fun notificationAccountLabel(file: AccountsFile): String? =
    if (showsAccountIdentity(file)) activeAccount(file)?.name else null

/**
 * The file an existing installation starts with: the data in the app's files folder belongs to the Google ID
 * the phone was linked to by the login check, or to nobody. Nothing is moved.
 */
fun upgradeAccounts(linkedUid: String?, linkedEmail: String?): AccountsFile =
    if (linkedUid.isNullOrBlank()) AccountsFile(active = "", localFolder = "")
    else AccountsFile(
        active = linkedUid, localFolder = null,
        accounts = listOf(
            SavedAccount(
                uid = linkedUid, email = linkedEmail ?: "", name = accountNameFromEmail(linkedEmail, emptyList()),
                colour = ACCOUNT_COLOURS[0], folder = "", linked = true
            )
        )
    )

/**
 * Rebuilds the list when accounts.json is lost or damaged, from the owner note kept inside each account's folder.
 * The login-check link ([linkedUid]) is only used to choose which of the FOUND accounts was active; it never
 * decides who owns a folder. With no matching account the phone shows "no account", so nothing is assumed and
 * nothing can be uploaded until the login check has asked.
 */
fun recoverAccounts(owners: List<SavedAccount>, linkedUid: String?): AccountsFile {
    val healed = healAccounts(AccountsFile(accounts = owners, localFolder = null))
    val active = healed.accounts.firstOrNull { it.uid == linkedUid && it.linked }?.uid ?: ""
    return healed.copy(active = active, localFolder = if (active.isEmpty()) freeLocalFolder(healed.accounts) else null)
}

/** Adds a Google ID with a folder of its own. The second value says why not (the cap), or is null. */
fun withAccountAdded(file: AccountsFile, uid: String, email: String?): Pair<AccountsFile, String?> {
    findAccount(file, uid)?.let { return file to null }
    if (!canAddAccount(file)) return file to "$MAX_ACCOUNTS of $MAX_ACCOUNTS Google IDs are saved on this phone. Remove one to add another."
    val a = SavedAccount(
        uid = uid, email = email ?: "", name = accountNameFromEmail(email, file.accounts.map { it.name }),
        colour = nextAccountColour(file.accounts), folder = accountFolder(uid), linked = false
    )
    return file.copy(accounts = file.accounts + a) to null
}

/** Makes [key] ("" = no account) the active one. The account that was active is stamped as paused at [now]. */
fun withActive(file: AccountsFile, key: String, now: Long): AccountsFile {
    if (key == file.active) return file
    if (key.isNotEmpty() && findAccount(file, key) == null) return file
    // A linked account that is paused must read its cloud records before it sends anything again.
    val paused = file.accounts.map { if (it.uid == file.active) it.copy(pausedAt = now, needsCloudRead = it.linked) else it }
    // Leaving for "no account" needs a place for that data: the app's files folder when no account owns it.
    val local = if (key.isEmpty() && file.localFolder == null) freeLocalFolder(paused) else file.localFolder
    return file.copy(active = key, accounts = paused, localFolder = local)
}

/** A folder no account uses: the app's files folder when it is free, else accounts/local, accounts/local-2… */
fun freeLocalFolder(accounts: List<SavedAccount>): String {
    val used = accounts.map { it.folder }.toSet()
    if ("" !in used) return ""
    if (LOCAL_ACCOUNT_FOLDER !in used) return LOCAL_ACCOUNT_FOLDER
    var n = 2
    while ("$LOCAL_ACCOUNT_FOLDER-$n" in used) n++
    return "$LOCAL_ACCOUNT_FOLDER-$n"
}

/**
 * The login check linked the data on screen to [uid]. On "This phone, no account" the ID takes that data's
 * folder over and becomes the active account; an ID that is already saved is marked linked.
 */
fun withLinked(file: AccountsFile, uid: String, email: String?): AccountsFile {
    val known = findAccount(file, uid)
    if (known != null) return file.copy(accounts = file.accounts.map {
        if (it.uid == uid) it.copy(linked = true, email = email?.takeIf { e -> e.isNotBlank() } ?: it.email) else it
    })
    val current = activeAccount(file)
    if (current == null) {
        val a = SavedAccount(
            uid = uid, email = email ?: "", name = accountNameFromEmail(email, file.accounts.map { it.name }),
            colour = nextAccountColour(file.accounts), folder = file.localFolder ?: "", linked = true
        )
        return file.copy(active = uid, accounts = file.accounts + a, localFolder = null)
    }
    // The data of the active account was merged into another ID (login check, case F "Merge"): the folder is now that ID's.
    return file.copy(active = uid, accounts = file.accounts.map {
        if (it.uid == current.uid) it.copy(uid = uid, email = email ?: "", linked = true) else it
    })
}

/** The account's cloud records were read and merged: it may send again. */
fun withCloudRead(file: AccountsFile, uid: String): AccountsFile =
    file.copy(accounts = file.accounts.map { if (it.uid == uid) it.copy(needsCloudRead = false) else it })

/** True while [uid] is the active account and still has to read its cloud records before sending anything. */
fun mustReadCloudFirst(file: AccountsFile, uid: String?): Boolean =
    uid != null && uid == file.active && findAccount(file, uid)?.needsCloudRead == true

/**
 * Daily backups are kept per account. The data in the app's files folder keeps the name it always had
 * ("remindly-data-20261202.json"); an added account's carries a tag from its folder
 * ("remindly-data-acc-uidsecon-20261202.json"), so one account's copy never replaces or evicts another's.
 */
fun dailyBackupTag(folder: String): String =
    safeFolder(folder).substringAfter('/', "").filter { it.isLetterOrDigit() }.take(8).lowercase()

fun dailyBackupName(folder: String, yyyymmdd: String): String {
    val tag = dailyBackupTag(folder)
    return if (tag.isEmpty()) "remindly-data-$yyyymmdd.json" else "remindly-data-acc-$tag-$yyyymmdd.json"
}

/** Is [name] a daily backup of the account that lives in [folder]? (Only those count for its keep-newest-7 clean-up.) */
fun isDailyBackupOf(name: String, folder: String): Boolean {
    val tag = dailyBackupTag(folder)
    val pattern = if (tag.isEmpty()) Regex("^remindly-data-\\d{8}\\.json$") else Regex("^remindly-data-acc-" + Regex.escape(tag) + "-\\d{8}\\.json$")
    return pattern.matches(name)
}

fun withAccountRemoved(file: AccountsFile, uid: String): AccountsFile =
    if (uid == file.active) file else file.copy(accounts = file.accounts.filter { it.uid != uid })

/**
 * Design D1 (2.24.0): the active ID can be removed too. It stops being active first (signed out, its data back in its
 * own folder), is removed like any paused ID, and then the phone switches to [wanted] if it is still saved, else to the
 * first other saved ID. Null = no other ID is left: the phone stays on "This phone, no account".
 */
fun accountAfterRemoving(file: AccountsFile, uid: String, wanted: String? = null): SavedAccount? {
    val others = file.accounts.filter { it.uid != uid }
    return others.firstOrNull { it.uid == wanted } ?: others.firstOrNull()
}

/** The second value says why the name cannot be used, or is null. */
fun withAccountRenamed(file: AccountsFile, uid: String, name: String?): Pair<AccountsFile, String?> {
    val clean = (name ?: "").trim().replace(Regex("\\s+"), " ").take(20)
    if (clean.isEmpty()) return file to "Give the account a name."
    if (file.accounts.any { it.uid != uid && it.name.equals(clean, true) }) return file to "Another account is already called $clean."
    return file.copy(accounts = file.accounts.map { if (it.uid == uid) it.copy(name = clean) else it }) to null
}

/**
 * The preferences in the settings that belong to the PHONE, not to an account: how this phone updates itself.
 * (Design D4: "Personal PIN, permissions and update settings stay per phone, not per account"; the PIN and the
 * permissions were never in the settings file.) They are carried over every switch and are not taken from another
 * device's settings document.
 */
fun withPhonePreferencesOf(s: AppSettings, phone: AppSettings): AppSettings =
    s.copy(updateAutoCheck = phone.updateAutoCheck, updateBeta = phone.updateBeta, updateWifiOnly = phone.updateWifiOnly)

/**
 * Reminders of an account that came due while it was paused: tasks, Learn and Buy items with a due time, and
 * call-backs, between [since] and [now], still open. Oldest first.
 */
fun missedWhileAway(items: List<Item>, calls: List<CallReminder>, since: Long, now: Long): List<String> {
    if (since <= 0L || now <= since) return emptyList()
    val out = ArrayList<Pair<Long, String>>()
    items.forEach { i ->
        val at = i.dueAt ?: return@forEach
        if (!i.done && i.deletedAt == null && at in (since + 1)..now) out += at to i.title
    }
    calls.forEach { c ->
        val at = c.recurAt ?: return@forEach
        if (!c.done && c.deletedAt == null && at in (since + 1)..now) out += at to ("Call " + (c.name?.takeIf { it.isNotBlank() } ?: c.number))
    }
    return out.sortedBy { it.first }.map { it.second }
}

// ---------------------------------------------------------------- accounts.json

object AccountStore {
    val state = MutableStateFlow(AccountsFile())
    private const val NAME = "accounts.json"
    /** The owner note inside every account's folder: who this folder belongs to, kept apart from accounts.json. */
    const val OWNER_NOTE = "account-owner.json"

    private fun file(context: Context) = File(context.applicationContext.filesDir, NAME)
    private fun backup(context: Context) = File(context.applicationContext.filesDir, "$NAME.bak")

    private fun folderDir(context: Context, folder: String): File {
        val root = context.applicationContext.filesDir
        val safe = safeFolder(folder)
        return if (safe.isEmpty()) root else File(root, safe)
    }

    private fun parse(f: File): AccountsFile? =
        if (!f.exists()) null else runCatching { gson.fromJson(f.readText(), AccountsFile::class.java) }.getOrNull()

    /**
     * Reads accounts.json.
     *  - First time (no file, no backup copy, no account folders, no owner note): the data on the phone stays where
     *    it is and is recorded as belonging to the Google ID the login check linked it to, or to nobody.
     *  - Lost or damaged later: the damaged file is kept aside; the list comes from the backup copy, else from the
     *    owner notes in the folders. The login-check link is never taken as proof of who owns a folder — it follows
     *    the active folder, so after a switch it names another ID than the owner of the files folder.
     * Afterwards the link is made to match the owner of the active folder, whatever it said before.
     */
    fun load(context: Context) {
        val app = context.applicationContext
        val f = file(app)
        val existed = f.exists()
        val parsed = parse(f)
        when {
            parsed != null -> state.value = healAccounts(parsed)
            existed || backup(app).exists() || File(app.filesDir, "accounts").exists() || File(app.filesDir, OWNER_NOTE).exists() -> {
                if (existed) runCatching { f.copyTo(File(f.parentFile, "$NAME.broken-${System.currentTimeMillis()}"), overwrite = true) }
                val fromBackup = parse(backup(app))?.let(::healAccounts)
                val recovered = fromBackup ?: recoverAccounts(readOwners(app), LoginGate.linkedUid(app))
                Logger.e(app, "ACCOUNT", null, "accounts.json was lost or damaged; rebuilt from " +
                    (if (fromBackup != null) "its backup copy" else "the owner notes in ${recovered.accounts.size} folder(s)") +
                    ", active: " + (activeAccount(recovered)?.email?.let(::shortEmail) ?: "no account"))
                state.value = recovered
                save(app, recovered)
            }
            else -> {
                val fresh = upgradeAccounts(LoginGate.linkedUid(app), LoginGate.linkedEmail(app))
                state.value = fresh
                save(app, fresh)
            }
        }
        matchLinkToActiveFolder(app)
    }

    /** The data on screen belongs to the owner of the active folder; the login-check link must say exactly that. */
    private fun matchLinkToActiveFolder(context: Context) {
        runCatching {
            val a = activeAccount(state.value)
            val owner = a?.uid?.takeIf { a.linked }
            if (LoginGate.linkedUid(context) == owner) return
            Logger.e(context, "ACCOUNT", null, "the login-check link did not match the owner of the active folder; corrected")
            LoginGate.restoreLink(context, owner, a?.email)
        }.onFailure { Logger.e(context, "ACCOUNT", it, "the login-check link could not be matched to the active folder") }
    }

    /** Every folder that carries an owner note: the files folder itself and each folder under accounts/. */
    private fun readOwners(context: Context): List<SavedAccount> {
        val root = context.filesDir
        val dirs = listOf("" to root) + (File(root, "accounts").listFiles { d -> d.isDirectory }?.sortedBy { it.name }?.map { "accounts/${it.name}" to it } ?: emptyList())
        return dirs.mapNotNull { (folder, dir) ->
            runCatching { gson.fromJson(File(dir, OWNER_NOTE).readText(), SavedAccount::class.java) }.getOrNull()
                ?.takeIf { !it.uid.isNullOrBlank() }?.copy(folder = folder)
        }
    }

    /** Writes the file (temp file, then rename). False = nothing changed on disk and [state] is untouched. */
    @Synchronized
    fun save(context: Context, next: AccountsFile): Boolean = runCatching {
        val f = file(context)
        val tmp = File(f.parentFile, "$NAME.tmp")
        tmp.writeText(gson.toJson(next))
        // The last good list is kept beside it, so a damaged file can be rebuilt without guessing.
        if (parse(f) != null) runCatching { f.copyTo(backup(context), overwrite = true) }
        if (!tmp.renameTo(f)) { f.delete(); if (!tmp.renameTo(f)) error("rename failed") }
        state.value = next
        writeOwnerNotes(context, next)
        true
    }.getOrElse { Logger.e(context, "ACCOUNT", it, "accounts.json could not be saved"); false }

    private fun writeOwnerNotes(context: Context, file: AccountsFile) {
        runCatching {
            file.accounts.forEach { a ->
                val dir = folderDir(context, a.folder).apply { mkdirs() }
                File(dir, OWNER_NOTE).writeText(gson.toJson(a))
            }
            // A folder that belongs to no account carries no note.
            file.localFolder?.let { local -> File(folderDir(context, local), OWNER_NOTE).takeIf { it.exists() }?.delete() }
            if (file.accounts.none { it.folder.isEmpty() }) File(context.applicationContext.filesDir, OWNER_NOTE).takeIf { it.exists() }?.delete()
        }.onFailure { Logger.e(context, "ACCOUNT", it, "the owner notes in the account folders could not be written") }
    }

    internal fun resetForTest(context: Context) {
        file(context).delete(); backup(context).delete()
        File(context.applicationContext.filesDir, OWNER_NOTE).delete()
        context.applicationContext.filesDir.listFiles { x -> x.name.startsWith("$NAME.broken-") }?.forEach { it.delete() }
        runCatching { File(context.applicationContext.filesDir, "accounts").deleteRecursively() }
        state.value = AccountsFile()
    }
}

// ---------------------------------------------------------------- the engine

object Accounts {
    val state get() = AccountStore.state
    val busy = MutableStateFlow(false)
    /** One line after a switch: "Now on Work · second.id@gmail.com". */
    val notice = MutableStateFlow<String?>(null)
    /** Set after switching back to an account whose reminders came due meanwhile. */
    val missed = MutableStateFlow<MissedSummary?>(null)
    /** The e-mail of a saved ID whose silent sign-in Google refused: the screen opens Google's chooser for it. */
    val needsChooser = MutableStateFlow<String?>(null)

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    /**
     * Background work (the call-log scan and its contact look-ups) runs on its own thread and writes to the stores
     * after blocking queries. A write that started for one account must never land in another account's folder:
     * the swap and every store write of such a thread take this lock, and a thread bound to an older epoch is refused.
     */
    val swapLock = Any()
    @Volatile var epoch = 0
        private set
    private val threadEpoch = ThreadLocal<Int?>()

    /** Call at the start of background work that will write to the stores; [unbindThread] at its end. */
    fun bindThread() { threadEpoch.set(epoch) }
    fun unbindThread() { threadEpoch.remove() }

    /** Runs [write] unless this thread began its work for an account that is no longer the active one. */
    fun <T> guardedWrite(what: String, write: () -> T): T? = synchronized(swapLock) {
        val bound = threadEpoch.get()
        if (bound != null && bound != epoch) {
            runCatching { Logger.e(Stores.appContext, "ACCOUNT", null, "a background change to $what was dropped: it began for an account that is no longer active") }
            null
        } else write()
    }

    private val DATA_FILES = listOf(
        "items.json", "places.json", "shops.json", "cities.json", "chains.json", "products.json",
        "productlinks.json", "settings.json", "calls.json"
    )

    // Firebase and Google are replaced in unit tests (there is neither on the JVM).
    /** Signs Firebase in with a Google ID token; answers the uid and e-mail, or null when it failed. */
    @Volatile internal var firebaseSignIn: (Context, String, (String?, String?) -> Unit) -> Unit = ::realFirebaseSignIn
    @Volatile internal var firebaseSignOut: (Context) -> Unit = { ctx -> runCatching { FirebaseAuth.getInstance().signOut() }.onFailure { Logger.e(ctx, "ACCOUNT", it, "Firebase sign-out failed") } }
    /** Asks Google for a token of a saved ID without showing anything; null = Google wants the chooser. */
    @Volatile internal var silentToken: (Context, String, (String?) -> Unit) -> Unit = ::realSilentToken
    /** Google's own "last signed-in account" on this phone: its address and the ID token it holds (may be stale or absent). */
    @Volatile internal var googleLastEmail: (Context) -> String? = { GoogleSync.email(it) }
    @Volatile internal var googleLastToken: (Context) -> String? = { GoogleSignIn.getLastSignedInAccount(it)?.idToken }
    /**
     * Counts every change of session the user asks for (a switch, a renewal, a sign-out). An exchange that start-up
     * began on its own is stale once one of these has been asked for after it, even when no folder was swapped.
     */
    @Volatile private var sessionAsks = 0
    @Volatile internal var googleSignOut: (Context) -> Unit = { ctx -> GoogleSync.signOut(ctx) }

    private fun realFirebaseSignIn(context: Context, idToken: String, done: (String?, String?) -> Unit) {
        runCatching {
            FirebaseAuth.getInstance().signInWithCredential(GoogleAuthProvider.getCredential(idToken, null))
                .addOnSuccessListener { done(it.user?.uid, it.user?.email) }
                .addOnFailureListener { Logger.e(context, "ACCOUNT", it, "Firebase sign-in for the account failed"); done(null, null) }
        }.onFailure { Logger.e(context, "ACCOUNT", it, "Firebase sign-in for the account threw"); done(null, null) }
    }

    private fun realSilentToken(context: Context, email: String, done: (String?) -> Unit) {
        runCatching {
            googleClientFor(context, email).silentSignIn()
                .addOnSuccessListener { done(it.idToken?.takeIf { t -> t.isNotBlank() }) }
                .addOnFailureListener { Logger.e(context, "ACCOUNT", it, "Google refused the silent sign-in of ${shortEmail(email)}; its account chooser is used"); done(null) }
        }.onFailure { Logger.e(context, "ACCOUNT", it, "silent sign-in threw"); done(null) }
    }

    /** Google's sign-in client aimed at one saved ID (silent sign-in, or its chooser with that ID in front). */
    fun googleClientFor(context: Context, email: String) = GoogleSignIn.getClient(
        context,
        GoogleSignInOptions.Builder(GoogleSignInOptions.DEFAULT_SIGN_IN)
            .requestEmail()
            .requestScopes(com.google.android.gms.common.api.Scope("https://www.googleapis.com/auth/calendar.readonly"))
            .requestIdToken(GoogleSync.WEB_CLIENT_ID)
            .setAccountName(email)
            .build()
    )

    // ---------------------------------------------------------------- folders

    /** The folder every store reads and writes: the active account's. */
    fun dataDir(context: Context): File = dirOf(context, activeFolder(state.value))

    private fun dirOf(context: Context, folder: String): File {
        val root = context.applicationContext.filesDir
        val safe = safeFolder(folder)
        return if (safe.isEmpty()) root else File(root, safe).apply { mkdirs() }
    }

    fun init(context: Context) = AccountStore.load(context)

    fun active(): SavedAccount? = activeAccount(state.value)

    // ---------------------------------------------------------------- the login check linked the data

    /** Called by LoginGate.link: the data on screen now belongs to [uid]. */
    fun onLinked(context: Context, uid: String, email: String?) {
        val before = state.value
        val next = withLinked(before, uid, email)
        if (next == before) return
        if (!AccountStore.save(context, next)) Logger.e(context, "ACCOUNT", null, "the linked Google ID could not be recorded in accounts.json")
    }

    // ---------------------------------------------------------------- a Google sign-in just finished

    /**
     * Every Google sign-in ends here. The ID that signed in decides what happens:
     *  - the active account: its session is refreshed;
     *  - another saved account: the phone switches to it;
     *  - a new ID while the phone shows "no account": the login check decides what happens to that data;
     *  - a new ID while another account is active: it gets a folder of its own and becomes active.
     */
    fun onGoogleSignedIn(context: Context, email: String?, idToken: String?) {
        val app = context.applicationContext
        if (idToken.isNullOrBlank() || email.isNullOrBlank()) {
            Logger.e(app, "ACCOUNT", null, "Google sign-in gave no ID token; nothing was changed")
            notice.value = "Google sign-in did not finish. Nothing was changed."
            return
        }
        if (busy.value) return
        val file = state.value
        val match = findAccountByEmail(file, email)
        when {
            match != null && match.uid == file.active -> refreshSession(app, idToken)
            match != null -> activate(app, match.uid, email, idToken, add = false)
            // The cap counts for every new ID, also while the phone shows "no account" (five saved, all signed out).
            !canAddAccount(file) -> {
                Logger.e(app, "ACCOUNT", null, "a sixth Google ID was refused: ${accountCountLabel(file)} saved")
                notice.value = "$MAX_ACCOUNTS of $MAX_ACCOUNTS Google IDs are saved on this phone. Remove one in Settings → Google Account to add another."
                if (active() != null) restoreGoogleSession(app) else runCatching { googleSignOut(app) }
            }
            file.active.isEmpty() -> refreshSession(app, idToken)      // first ID for this phone's own data: the login check decides
            else -> activate(app, null, email, idToken, add = true)
        }
    }

    /** The Google chooser was closed without choosing: Google's own "last account" goes back to the active ID. */
    fun onChooserCancelled(context: Context) = restoreGoogleSession(context.applicationContext)

    private fun restoreGoogleSession(context: Context) {
        val email = active()?.email?.takeIf { it.isNotBlank() } ?: return
        silentToken(context, email) { /* only Google's "last signed-in account" matters here */ }
    }

    /**
     * The active ID was chosen again in Google's chooser (or the first ID on a phone with no account): only the
     * Firebase session is renewed. Like a switch, it holds [busy] until Firebase has answered, so no switch, sign-out
     * or removal can run in between and find this answer arriving over another account's data.
     */
    private fun refreshSession(context: Context, idToken: String) {
        if (busy.value) return
        busy.value = true
        sessionAsks++
        val startedIn = epoch
        val wanted = state.value.active
        firebaseSignIn(context, idToken) { uid, _ ->
            try {
                // Second line, not reachable while [busy] is held: the account changed although nothing should have.
                if (epoch != startedIn || state.value.active != wanted) {
                    Logger.e(context, "ACCOUNT", null, "a session renewal finished after the account changed; restoring the active account's session")
                    busy.value = false
                    undoStaleSession(context)
                    return@firebaseSignIn
                }
                if (uid == null) { notice.value = "Could not sign in. Check the connection and try again."; return@firebaseSignIn }
                SyncAuth.uid.value = uid
                busy.value = false
                runCatching { SyncRepo.startIfEnabled(context) }
                runCatching { ShareStore.startIfSignedIn(context) }
            } finally { busy.value = false }
        }
    }

    // ---------------------------------------------------------------- switching

    /** "Switch" on a saved account: Google is asked silently first; if it refuses, the screen opens its chooser. */
    fun switchTo(context: Context, uid: String) {
        val app = context.applicationContext
        val target = findAccount(state.value, uid) ?: return
        if (busy.value || uid == state.value.active) return
        busy.value = true
        silentToken(app, target.email) { token ->
            busy.value = false
            if (token == null) needsChooser.value = target.email
            else activate(app, target.uid, target.email, token, add = false)
        }
    }

    /** "Do not ask again" on the confirmation. */
    fun stopConfirming(context: Context) {
        val f = state.value
        if (f.confirmSwitch) AccountStore.save(context.applicationContext, f.copy(confirmSwitch = false))
    }

    /**
     * The switch. PAUSE: sync of the current ID stops. SIGN_IN: Firebase signs in as the other ID — if that fails
     * nothing else has happened and sync simply resumes. Then SILENCE, SWAP, REARM, SYNC run together.
     */
    private fun activate(context: Context, uid: String?, email: String, idToken: String, add: Boolean) {
        if (busy.value) return
        busy.value = true
        sessionAsks++
        val started = state.value
        pause(context)
        firebaseSignIn(context, idToken) { signedUid, signedEmail ->
            // Until every step has ended [busy] stays true; a failure path ends it after Firebase is back where it was.
            var settled = true
            try {
                if (signedUid == null) {
                    Logger.e(context, "ACCOUNT", null, "switch stopped at sign-in (${shortEmail(email)}); staying on the current account")
                    resume(context)
                    restoreGoogleSession(context)
                    notice.value = "Could not switch: Google sign-in for $email failed. Nothing was changed."
                    return@firebaseSignIn
                }
                // The list as it is NOW: it may have changed while Google answered.
                val previous = state.value
                val problem: String? = when {
                    uid != null && signedUid != uid -> "Google signed in a different ID than $email."
                    previous.active != started.active -> "The active account changed meanwhile."
                    !add && findAccount(previous, signedUid) == null -> "$email is no longer saved on this phone."
                    else -> null
                }
                var next = previous
                var refused = problem
                if (refused == null && add) {
                    val (added, capped) = withAccountAdded(previous, signedUid, signedEmail ?: email)
                    refused = capped
                    next = added
                }
                val now = System.currentTimeMillis()
                val pausedAt = findAccount(next, signedUid)?.pausedAt ?: 0L
                val fresh = add && findAccount(previous, signedUid) == null
                val swapped = refused == null && swap(context, previous, withActive(next, signedUid, now), seedSettings = if (fresh) SettingsStore.s.value else null)
                if (!swapped) {
                    // Firebase is already the other ID while the data on screen is still the previous account's. Nothing may
                    // start in that state: Firebase goes back to the previous account first (or is signed out), then sync resumes.
                    Logger.e(context, "ACCOUNT", null, "switch to ${shortEmail(email)} stopped after sign-in: ${refused ?: "the swap failed"}; restoring the previous session")
                    settled = false
                    restoreFirebase(context, previous) {
                        resume(context)
                        notice.value = "Could not switch to $email. ${refused ?: "This phone is still on ${describe(previous)}."}"
                        busy.value = false
                    }
                    return@firebaseSignIn
                }
                SyncAuth.uid.value = signedUid
                val target = activeAccount(state.value)
                notice.value = "Now on " + (target?.let(::accountLabel) ?: email)
                if (!fresh && target != null) {
                    val titles = missedWhileAway(ItemStore.items.value, CallStore.calls.value, pausedAt, now)
                    if (titles.isNotEmpty()) missed.value = MissedSummary(target.name, titles)
                }
                // Catch-up comes after the summary: rolling a repeat forward would hide that it was missed. It changes
                // records and stamps them "changed now"; for an account that must first read what other devices
                // changed while it was paused, that stamp would beat those changes in the merge. So there the
                // catch-up waits for the first cloud read of this stay (readCloudThenStart pays it).
                val stay = signedUid to epoch
                if (mustReadCloudFirst(signedUid)) catchUpOwed = stay else { catchUpOwed = null; catchUp(context) }
                runCatching { SyncRepo.startIfEnabled(context) }.onFailure { Logger.e(context, "ACCOUNT", it, "sync did not start after the switch") }
                runCatching { ShareStore.startIfSignedIn(context) }
                // No read was started (cloud sync is off for this account, or its login check is still open):
                // there is nothing to wait for.
                if (catchUpOwed == stay && cloudReadFor != stay) payCatchUp(context, stay)
            } catch (t: Throwable) {
                Logger.e(context, "ACCOUNT", t, "switch failed unexpectedly")
                notice.value = "The switch did not finish. Open Settings → Google Account to check which account is active."
            } finally { if (settled) busy.value = false }
        }
    }

    /**
     * Puts the Firebase session back to the active account of [file] — after a switch that got as far as signing in
     * but could not swap the folders. If Google will not give that account's session back silently, Firebase is signed
     * out instead: a session of one ID over the data of another is never left standing.
     */
    private fun restoreFirebase(context: Context, file: AccountsFile, then: () -> Unit) {
        fun signedOut() {
            runCatching { firebaseSignOut(context) }
            SyncAuth.uid.value = null
            Logger.e(context, "ACCOUNT", null, "the previous session could not be restored; signed out of Firebase so no other ID's session stays")
            then()
        }
        val back = activeAccount(file)
        if (back == null || back.email.isBlank()) { signedOut(); return }
        silentToken(context, back.email) { token ->
            if (token == null) signedOut()
            else firebaseSignIn(context, token) { uid, _ ->
                if (uid == back.uid) { SyncAuth.uid.value = uid; then() } else signedOut()
            }
        }
    }

    private fun describe(file: AccountsFile): String = activeAccount(file)?.name ?: NO_ACCOUNT_NAME

    /**
     * "Sign out of <name>": the account stays saved with its data in its own folder; the phone shows
     * "This phone, no account" and that account's reminders stay silent until it is switched back to.
     */
    fun signOutActive(context: Context): Boolean {
        val app = context.applicationContext
        val previous = state.value
        val leaving = activeAccount(previous)
        if (busy.value) return false
        busy.value = true
        sessionAsks++
        try {
            pause(app)
            if (leaving != null) {
                val next = withActive(previous, "", System.currentTimeMillis())
                if (!swap(app, previous, next, seedSettings = SettingsStore.s.value)) {
                    resume(app)
                    notice.value = "Could not sign out of ${leaving.name}. Nothing was changed."
                    return false
                }
                dropIfNeverUsed(app, leaving)
            }
            runCatching { firebaseSignOut(app) }
            SyncAuth.uid.value = null
            runCatching { LoginGate.onSignedOut() }
            runCatching { googleSignOut(app) }
            notice.value = if (leaving != null && findAccount(state.value, leaving.uid) != null)
                "Signed out of ${leaving.name}. Its data stays saved on this phone; switch back to it any time."
            else "Signed out."
            return true
        } finally { busy.value = false }
    }

    /** An ID that was added but never got as far as the login check holds nothing: it is not kept. */
    private fun dropIfNeverUsed(context: Context, account: SavedAccount) {
        if (account.linked || account.folder.isEmpty()) return
        runCatching {
            val unreadable = ArrayList<String>()
            if (blobHasData(readSlot(context, account, unreadable)) || unreadable.isNotEmpty()) return     // unreadable is not "nothing"
            val next = withAccountRemoved(state.value, account.uid)
            if (AccountStore.save(context, next)) dirOf(context, account.folder).deleteRecursively()
        }.onFailure { Logger.e(context, "ACCOUNT", it, "an unused account folder could not be cleaned up") }
    }

    /**
     * "Remove from this phone" on a paused account: its data is first set aside in a backup (kept until deleted,
     * Settings → Backup & Restore), then its folder is deleted. The Google account and its cloud data are not touched.
     * Returns why not, or null when it is gone.
     */
    fun remove(context: Context, uid: String): String? {
        val app = context.applicationContext
        val file = state.value
        val account = findAccount(file, uid) ?: return "That account is no longer saved on this phone."
        if (busy.value) return "A switch is under way. Try again when it has finished."
        if (uid == file.active) return "Switch to another account first, then remove this one."
        return runCatching {
            val unreadable = ArrayList<String>()
            val blob = readSlot(app, account, unreadable)
            // The backup must hold everything that is deleted. A file that is there but cannot be read would be
            // missing from it without a word, so nothing is removed and nothing is deleted.
            if (unreadable.isNotEmpty()) {
                Logger.e(app, "ACCOUNT", null, "remove ${shortEmail(account.email)} stopped: ${unreadable.joinToString()} could not be read, so it cannot be backed up")
                return "Some of ${account.name}'s data on this phone could not be read (${unreadable.joinToString()}), so it cannot be backed up. Nothing was removed."
            }
            if (blobHasData(blob) && SetAside.write(app, blob) == null) {
                Logger.e(app, "ACCOUNT", null, "remove ${shortEmail(account.email)} stopped: its data could not be set aside")
                return "The data of ${account.name} could not be backed up, so nothing was removed."
            }
            if (!AccountStore.save(app, withAccountRemoved(file, uid))) return "The account list could not be saved. Nothing was removed."
            val dir = dirOf(app, account.folder)
            if (account.folder.isEmpty()) DATA_FILES.forEach { File(dir, it).delete() } else dir.deleteRecursively()
            Logger.e(app, "ACCOUNT", null, "removed ${shortEmail(account.email)} from this phone (its data was set aside first)")
            null
        }.getOrElse { Logger.e(app, "ACCOUNT", it, "remove failed"); "The account could not be removed: ${it.message}" }
    }

    /**
     * "Remove from this phone" on the ACTIVE account (D1): sign out of it (its data goes back to its own folder),
     * remove it with a backup exactly like a paused account, then switch to [switchTo] (or the first other saved ID).
     * Returns why not, or null when it is gone. A switch that Google cannot do silently opens the chooser as usual.
     */
    fun removeActive(context: Context, uid: String, switchTo: String?): String? {
        val app = context.applicationContext
        val file = state.value
        val account = findAccount(file, uid) ?: return "That account is no longer saved on this phone."
        if (uid != file.active) return remove(app, uid)
        if (busy.value) return "A switch is under way. Try again when it has finished."
        val next = accountAfterRemoving(file, uid, switchTo)
        if (!signOutActive(app)) return notice.value ?: "Could not sign out of ${account.name}. Nothing was removed."
        // Signing out drops an ID that never held anything; then there is nothing left to remove.
        val problem = if (findAccount(state.value, uid) == null) null else remove(app, uid)
        if (problem != null) return "Signed out of ${account.name}, but it was not removed: $problem"
        Logger.e(app, "ACCOUNT", null, "removed the active account ${shortEmail(account.email)}; next: ${next?.let { shortEmail(it.email) } ?: "no account"}")
        if (next != null && findAccount(state.value, next.uid) != null) switchTo(app, next.uid)
        return null
    }

    fun rename(context: Context, uid: String, name: String): String? {
        if (busy.value) return "A switch is under way. Try again when it has finished."
        val (next, problem) = withAccountRenamed(state.value, uid, name)
        if (problem != null) return problem
        return if (AccountStore.save(context.applicationContext, next)) null else "The name could not be saved."
    }

    // ---------------------------------------------------------------- the steps

    private fun pause(context: Context) {
        runCatching { SyncRepo.stop() }.onFailure { Logger.e(context, "ACCOUNT", it, "sync could not be paused") }
        runCatching { ShareStore.stop() }
    }

    /** Back to where the switch started: nothing was swapped, so sync of the current ID simply starts again. */
    private fun resume(context: Context) {
        runCatching { SyncRepo.startIfEnabled(context) }.onFailure { Logger.e(context, "ACCOUNT", it, "sync could not be resumed after a stopped switch") }
        runCatching { ShareStore.startIfSignedIn(context) }
    }

    /** Cancels every alarm of the records now on screen, and everything on screen that still holds one of them. */
    internal fun silence(context: Context) {
        runCatching {
            ItemStore.items.value.forEach { AlarmScheduler.cancelForItem(context, it.id); Engine.cancelPending(it.id) }
            CallStore.calls.value.forEach { AlarmScheduler.cancelForCall(context, it.id); CallEngine.cancelPending(it.id) }
            // A tick or an undo that is still animating would write the record it holds after the folders changed.
            Engine.accountBoundary(); CallEngine.endAnimationsAtAccountBoundary(); Fx.reset()
            Ack.dismiss()
            ShopStore.shops.value.forEach { AlarmScheduler.cancelShopArrive(context, it.id) }
            SettingsStore.s.value.shopLists.forEach { AlarmScheduler.cancelShoppingDay(context, it.id) }
            ShopCompletePrompt.clear()
        }.onFailure { Logger.e(context, "ACCOUNT", it, "some alarms of the paused account could not be cancelled") }
        // A reminder of the paused account that is ringing or showing right now goes too.
        runCatching { context.stopService(android.content.Intent(context, AlarmService::class.java)) }
        runCatching { androidx.core.app.NotificationManagerCompat.from(context).cancelAll() }
    }

    /** Arms the alarms and geofences of the records now on screen. */
    internal fun rearm(context: Context) {
        runCatching {
            AlarmScheduler.rescheduleAll(context)
            val now = System.currentTimeMillis()
            CallStore.calls.value.forEach { call -> callRearms(call, now).forEach { (type, at) -> AlarmScheduler.scheduleAt(context, at, type, call.id) } }
            Geofencer.registerAll(context)
        }.onFailure { Logger.e(context, "ACCOUNT", it, "alarms or geofences could not be armed after the switch") }
        runCatching { RemindlyWidget.refresh(context); TodayWidget.refresh(context) }
    }

    /**
     * What app start does for the data on screen, done again for the account that just became active: repeats that
     * passed their day while it was paused roll forward, items and calls due back return, yesterday's marks clear.
     */
    /** The catch-up a stay on an account (account, switch) still owes; see [activate] and [payCatchUp]. */
    @Volatile private var catchUpOwed: Pair<String, Int>? = null

    /** Runs the catch-up that [stay] owes, once, and only while that stay is still the current one. */
    private fun payCatchUp(context: Context, stay: Pair<String, Int>) {
        if (catchUpOwed != stay) return
        catchUpOwed = null
        if (epoch != stay.second || state.value.active != stay.first) return
        catchUp(context)
    }

    internal fun catchUp(context: Context) {
        runCatching {
            val now = System.currentTimeMillis()
            Alerts.rollAllMissed(context)
            resurrectDue(ItemStore.items.value, now).forEach { ItemStore.upsert(it); AlarmScheduler.scheduleForItem(context, it) }
            clearStaleOos(ItemStore.items.value, now).forEach { ItemStore.upsert(it) }
            resurrectCallsDue(CallStore.calls.value, now).forEach { CallStore.upsert(it); AlarmScheduler.scheduleCallRecur(context, it) }
            TIME_FORMAT = SettingsStore.s.value.timeFormat
        }.onFailure { Logger.e(context, "ACCOUNT", it, "the catch-up after the switch failed; it runs again at the next app start") }
    }

    /**
     * SILENCE → SWAP → REARM. The swap is: accounts.json names the new active folder, the login-check link
     * follows it, every store reloads from that folder. If any of it fails the previous state is put back with
     * its alarms armed again, and false is returned.
     */
    internal fun swap(context: Context, previous: AccountsFile, next: AccountsFile, seedSettings: AppSettings?): Boolean {
        silence(context)
        return runCatching {
            // From here to the reload no background thread may write: the folder under the stores is changing.
            synchronized(swapLock) {
                if (!AccountStore.save(context, next)) { rearm(context); return false }
                epoch++
                CallEngine.accountBoundary(context)
                swapFolders(context, next, seedSettings)
            }
            rearm(context)
            LoginGate.setAsideEpoch.value = LoginGate.setAsideEpoch.value + 1     // nothing that was open survives
            LoginGate.accountBoundary()
            true
        }.getOrElse { t ->
            Logger.e(context, "ACCOUNT", t, "the switch failed after the swap; going back to the previous account")
            runCatching {
                synchronized(swapLock) {
                    AccountStore.save(context, previous)
                    epoch++
                    CallEngine.accountBoundary(context)
                    swapFolders(context, previous, null)
                }
                rearm(context)
                LoginGate.setAsideEpoch.value = LoginGate.setAsideEpoch.value + 1
                LoginGate.accountBoundary()
            }.onFailure { Logger.e(context, "ACCOUNT", it, "going back to the previous account failed too") }
            false
        }
    }

    /** The stores follow [file]: seed a first-time folder, point the login-check link at its owner, reload everything. */
    private fun swapFolders(context: Context, file: AccountsFile, seedSettings: AppSettings?) {
            val next = file
            val dir = dataDir(context)
            // A folder that is used for the first time starts with this phone's own preferences (appearance, gestures,
            // alert style) and no lists or records, instead of factory defaults.
            if (seedSettings != null && !File(dir, "settings.json").exists()) {
                File(dir, "settings.json").writeText(gson.toJson(withoutAccountData(seedSettings).copy(cloudSync = activeAccount(next) != null)))
                if (!File(dir, "items.json").exists()) File(dir, "items.json").writeText("[]")
            }
            val target = activeAccount(next)
            LoginGate.restoreLink(context, target?.uid?.takeIf { target.linked }, target?.email)
            // The phone's own preferences (how it updates itself) do not change with the account: they are written
            // into the folder that is about to be loaded, without touching its "changed at" stamp, so this is
            // neither sent as a change of that account's settings nor does it win a merge against them.
            carryPhonePreferences(context, dir, SettingsStore.s.value)
            Stores.reloadAll()
            runCatching { UiStore.update { it.copy(openListId = null, buyNowShopId = null) } }
    }

    private fun carryPhonePreferences(context: Context, dir: File, phone: AppSettings) {
        val file = File(dir, "settings.json")
        if (!file.exists()) return                       // a folder with no settings yet loads defaults; nothing to carry into
        runCatching {
            val tree = com.google.gson.JsonParser.parseString(file.readText()).asJsonObject
            tree.addProperty("updateAutoCheck", phone.updateAutoCheck)
            tree.addProperty("updateBeta", phone.updateBeta)
            tree.addProperty("updateWifiOnly", phone.updateWifiOnly)
            file.writeText(gson.toJson(tree))
        }.onFailure { Logger.e(context, "ACCOUNT", it, "the phone's update preferences could not be carried over the switch; the account's own values are used") }
    }

    // ---------------------------------------------------------------- back from a pause: the cloud first

    /** The cloud read that is under way: the account it is for and the switch (epoch) it belongs to. */
    @Volatile private var cloudReadFor: Pair<String, Int>? = null

    /** Asked by the sync gate: true = this account must first read what other devices changed while it was paused. */
    fun mustReadCloudFirst(uid: String?): Boolean = mustReadCloudFirst(state.value, uid)

    /**
     * An account that was paused held its records still while other devices went on changing them. Before anything
     * is sent again, the account's records are read from the server and merged into the phone (the newer change wins
     * per record, deletions included), and its settings win the first exchange — the same path a merge in the login
     * check takes. Until that read succeeds nothing is uploaded; it is tried again every minute while it fails.
     */
    fun readCloudThenStart(context: Context, uid: String) {
        val app = context.applicationContext
        // A read belongs to one stay on the account. If the account was left and came back while an earlier read was
        // still waiting, that read's answer is thrown away (below), so this stay needs a read of its own.
        val key = uid to epoch
        if (cloudReadFor == key) return
        cloudReadFor = key
        scope.launch {
            var attempt = 0
            try {
                while (epoch == key.second && mustReadCloudFirst(uid) && SyncAuth.current() == uid) {
                    val records = LoginGate.readAccount(app, uid)
                    if (epoch != key.second || !mustReadCloudFirst(uid) || SyncAuth.current() != uid) return@launch   // switched away meanwhile
                    if (records != null) {
                        val merged = runCatching { SyncRepo.applyAccountRecords(app, records) }
                            .onFailure { Logger.e(app, "ACCOUNT", it, "the account's records could not be merged after the switch back; nothing is uploaded") }
                        if (merged.isSuccess) {
                            val settingsFirst = records.settings?.let { settingsDocUsable(it.ver, it.json) } == true
                            SyncRepo.primeFirstSync(settingsFirst)
                            if (settingsFirst) LoginGate.expectAccountSettingsFirst(app, uid)
                            if (!AccountStore.save(app, withCloudRead(state.value, uid)))
                                Logger.e(app, "ACCOUNT", null, "the cloud read could not be recorded; it will be repeated at the next start")
                            rearm(app)       // records that arrived may carry alarms of their own
                            payCatchUp(app, key)     // only now: what other devices changed is on the phone
                            cloudReadFor = null
                            Logger.e(app, "ACCOUNT", null, "read the account's cloud records after the switch back (${records.items.size} items, ${records.calls.size} calls); sync starts")
                            if (!mustReadCloudFirst(uid)) runCatching { SyncRepo.startIfEnabled(app) }
                            return@launch
                        }
                    }
                    attempt++
                    Logger.e(app, "ACCOUNT", null, "the account's cloud records could not be read after the switch back (try $attempt); nothing is uploaded, trying again")
                    // The first try failed (no connection, most likely). Reminders must go on working meanwhile, so
                    // the catch-up runs now on the phone's own copy; nothing is uploaded until the read succeeds.
                    payCatchUp(app, key)
                    delay(60_000L)
                }
            } finally { if (cloudReadFor == key) cloudReadFor = null }
        }
    }

    /**
     * Reads a saved account's folder without touching what is on screen (for the backup before a removal).
     * [unreadable] receives the name of every file that IS there but could not be read or understood. A file that is
     * not there is simply empty; a file that is there and unreadable is data this read does not contain.
     */
    internal fun readSlot(context: Context, account: SavedAccount, unreadable: MutableList<String>? = null): SetAsideBlob {
        val dir = dirOf(context, account.folder)
        fun <T> list(name: String, cls: Class<Array<T>>): List<T> {
            val f = File(dir, name)
            if (!f.exists()) return emptyList()
            return runCatching { gson.fromJson(f.readText(), cls)?.toList() ?: emptyList() }.getOrElse {
                unreadable?.add(name)
                Logger.e(context, "ACCOUNT", it, "$name of ${shortEmail(account.email)} is on the phone but could not be read")
                emptyList()
            }
        }
        val settingsFile = File(dir, "settings.json")
        val s = if (!settingsFile.exists()) AppSettings() else runCatching {
            healSettings(gson.fromJson(settingsFile.readText(), AppSettings::class.java) ?: AppSettings())
        }.getOrElse {
            unreadable?.add("settings.json")
            Logger.e(context, "ACCOUNT", it, "settings.json of ${shortEmail(account.email)} is on the phone but could not be read")
            AppSettings()
        }
        return SetAsideBlob(
            ownerEmail = account.email, createdAt = System.currentTimeMillis(),
            items = list("items.json", Array<Item>::class.java).map(::healItem),
            calls = list("calls.json", Array<CallReminder>::class.java).map(::healCall),
            places = list("places.json", Array<GeoPlace>::class.java).map(::healPlace),
            shops = list("shops.json", Array<Shop>::class.java).map(::healShop),
            cities = list("cities.json", Array<City>::class.java).map(::healCity),
            chains = list("chains.json", Array<Chain>::class.java).map(::healChain),
            products = list("products.json", Array<Product>::class.java).map(::healProduct),
            productLinks = list("productlinks.json", Array<ProductLink>::class.java).map(::healLink),
            tasksGroups = s.tasksGroups, shopGroups = s.shopGroups, learnTopics = s.learnTopics,
            shopLists = s.shopLists, taskLists = s.taskLists,
            groupIcons = s.groupIcons, shopGroupOrder = s.shopGroupOrder,
            shopDefaultGroup = s.shopDefaultGroup, shopDefaultListId = s.shopDefaultListId,
            shopUntracked = s.shopUntracked
        )
    }

    // ---------------------------------------------------------------- app start

    /**
     * App start: Firebase may only be signed in as the active account. A session of any other ID (a switch that was
     * cut off, Google's own "last account" pointing elsewhere) is never refreshed and never checked against this
     * account's data; the active account's own session is asked for silently instead.
     */
    fun sessionMatchesActive(context: Context): Boolean {
        val a = active() ?: return true
        val firebaseUid = SyncAuth.current() ?: return true
        return firebaseUid == a.uid
    }

    /**
     * Start-up's own session work. Nothing here holds [busy] (Google and Firebase can take long, and a phone that
     * is offline at start-up must still be able to sign out), so every answer is checked before it is used: it
     * counts only while the account it was asked for is still the active one, no folder was swapped and the user
     * has not asked for another session meanwhile ([sessionAsks]).
     */
    fun ensureSession(context: Context) {
        val app = context.applicationContext
        val a = active()
        val startedIn = epoch
        val asks = sessionAsks
        val wanted = a?.uid.orEmpty()
        fun stillWanted() = epoch == startedIn && sessionAsks == asks && state.value.active == wanted
        if (a == null) { exchangeGooglesSession(app, mustBe = null, ::stillWanted); return }     // "no account": as before the switcher
        val firebaseUid = SyncAuth.current()
        val google = runCatching { googleLastEmail(app) }.getOrNull()
        when {
            firebaseUid != null && firebaseUid != a.uid -> {
                Logger.e(app, "ACCOUNT", null, "Firebase is signed in as another ID than the active account ${shortEmail(a.email)}; asking Google for the active one")
                runCatching { SyncRepo.stop() }
                silentToken(app, a.email) { token ->
                    if (!stillWanted()) {
                        // Nothing was signed in or out by this answer, so nothing has to be put back.
                        Logger.e(app, "ACCOUNT", null, "the session asked for at start-up arrived after the account or session changed; left unused")
                        return@silentToken
                    }
                    if (token == null) { firebaseSignOut(app); SyncAuth.uid.value = null }
                    else firebaseSignIn(app, token) { uid, _ ->
                        if (!stillWanted()) { undoStaleSession(app); return@firebaseSignIn }
                        if (uid == a.uid) {
                            SyncAuth.uid.value = uid
                            runCatching { SyncRepo.startIfEnabled(app) }
                            runCatching { ShareStore.startIfSignedIn(app) }     // skipped at start-up while the session was another ID's
                        }
                        else { firebaseSignOut(app); SyncAuth.uid.value = null }
                    }
                }
            }
            google != null && google.equals(a.email, ignoreCase = true) -> exchangeGooglesSession(app, mustBe = a.uid, ::stillWanted)
            else -> Unit    // signed out, or Google's last account is another ID: the saved Firebase session (if any) is used as it is
        }
    }

    /**
     * Start-up: the ID token Google still holds for its "last account" is exchanged for a Firebase session
     * ([mustBe] = the only ID that may come out of it; null on a phone with no account, where the login check
     * decides). Was SyncAuth.linkFromGoogle, which used its answer whatever had happened meanwhile.
     */
    private fun exchangeGooglesSession(app: Context, mustBe: String?, stillWanted: () -> Boolean) {
        val token = runCatching { googleLastToken(app) }.getOrNull()
        if (token.isNullOrBlank()) return
        firebaseSignIn(app, token) { uid, _ ->
            if (!stillWanted()) { undoStaleSession(app); return@firebaseSignIn }
            when {
                uid == null -> Unit                                    // logged where it failed; nothing changes
                mustBe != null && uid != mustBe -> { firebaseSignOut(app); SyncAuth.uid.value = null }
                else -> {
                    SyncAuth.uid.value = uid
                    runCatching { SyncRepo.startIfEnabled(app) }
                    runCatching { ShareStore.startIfSignedIn(app) }
                }
            }
        }
    }

    /**
     * A sign-in that start-up began has finished after the account or the session was changed, so Firebase may now
     * hold a session nobody asked for any more. With no active account (the user signed out) it is signed out
     * again; with an active account whose session it is not, that account's own session is asked for.
     */
    private fun undoStaleSession(app: Context) {
        Logger.e(app, "ACCOUNT", null, "a sign-in finished after the account or session changed; its session is not used")
        if (active() == null) {
            runCatching { firebaseSignOut(app) }
            SyncAuth.uid.value = null
        } else if (!sessionMatchesActive(app)) ensureSession(app)
    }

    internal fun resetForTest(context: Context) {
        AccountStore.resetForTest(context)
        busy.value = false; notice.value = null; missed.value = null; needsChooser.value = null
        cloudReadFor = null; catchUpOwed = null; threadEpoch.remove()
        firebaseSignIn = ::realFirebaseSignIn
        silentToken = ::realSilentToken
        googleLastEmail = { GoogleSync.email(it) }; googleLastToken = { GoogleSignIn.getLastSignedInAccount(it)?.idToken }
        sessionAsks = 0
        firebaseSignOut = { }
        googleSignOut = { }
    }
}
