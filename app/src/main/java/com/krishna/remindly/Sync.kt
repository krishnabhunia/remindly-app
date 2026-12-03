package com.krishna.remindly

import android.content.Context
import com.google.firebase.auth.FirebaseAuth
import com.google.firebase.firestore.FirebaseFirestore
import com.google.firebase.firestore.ListenerRegistration
import com.google.firebase.firestore.Source
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.tasks.await
import kotlinx.coroutines.withTimeout

/**
 * v1.35 — cross-device sync (Firestore). Phase 1b.
 *
 * OPT-IN: runs only when settings.cloudSync is on AND a Firebase user exists. The data model is
 * already merge-ready — every record has an `updatedAt` merge stamp and a `deletedAt` tombstone,
 * and IDs are device-tagged (v1.34) so two devices never collide. This layer mirrors the local
 * stores to /users/{uid}/{items|calls|places}/{id} and /users/{uid}/settings/app, and folds
 * remote changes back through last-writer-wins.
 *
 * Records are stored as JSON blobs ({ "json": <gson>, "updatedAt": <Long> }) rather than Firestore
 * POJOs, because the models have required (non-default) fields Firestore's reflection can't build.
 * Reads go through the same gson + heal* used for local files.
 *
 * Every Firebase call is guarded; failures write Logger.e (Error Logs / Bug email) and degrade to
 * local-only — sync never crashes the app.
 *
 * HONESTY: this cannot be runtime-verified in the build environment (no device, no emulator, and
 * the backend is the user's Firebase project). Automated coverage is the pure merge/strip logic in
 * V135Test; live two-device behaviour is a device checklist.
 */
object SyncAuth {
    /** Firebase uid (shared across a user's devices), or null when signed out. */
    val uid = MutableStateFlow<String?>(null)

    private fun auth() = runCatching { FirebaseAuth.getInstance() }.getOrNull()

    /** Tests only: stand-ins for the Firebase session (unit tests have no Firebase). Never set in the app. */
    @Volatile internal var testUid: String? = null
    @Volatile internal var testEmail: String? = null

    fun current(): String? = testUid ?: runCatching { auth()?.currentUser?.uid }.getOrNull()

    /** The signed-in ID's e-mail (Firebase first, then the Google account), or null. */
    fun currentEmail(context: Context): String? =
        testEmail
            ?: runCatching { auth()?.currentUser?.email }.getOrNull()?.takeIf { it.isNotBlank() }
            ?: runCatching { GoogleSync.email(context) }.getOrNull()?.takeIf { it.isNotBlank() }

    // The exchange of Google's ID token for a Firebase session at start-up lives in Accounts.ensureSession
    // (exchangeGooglesSession): there its answer is checked against the account it was asked for. The unchecked
    // `linkFromGoogle` that stood here was removed so that no unguarded sign-in path is left to call.

    fun signOut(context: Context) {
        runCatching { auth()?.signOut() }
        uid.value = null
        SyncRepo.stop()
        runCatching { LoginGate.onSignedOut() }   // v2.22: the next sign-in is checked afresh
    }
}

object SyncRepo {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val regs = mutableListOf<ListenerRegistration>()
    @Volatile private var running = false
    /** v2.22: read by the login-check tests — true only while listeners are attached. */
    internal val isRunning: Boolean get() = running
    /**
     * Read by tests (a unit test has no Firestore, so listeners never attach there): how often a start got past
     * every gate — the login-check link and the cloud read after a pause — to the point of attaching.
     */
    @Volatile internal var gatesPassed = 0
        private set
    @Volatile private var observersStarted = false

    // Issue #23: what the cloud holds per collection, as its snapshot listener last reported it (SyncRules.kt).
    // Nothing is uploaded until a snapshot that is up to date with the SERVER has arrived, and then only a
    // record the cloud lacks or whose copy here is newer. (Before: an in-memory "already sent" map, empty at
    // every process start, so the phone re-uploaded everything it had over whatever the PC had changed.)
    private val cloudItems = CloudView<Item>()
    private val cloudCalls = CloudView<CallReminder>()
    private val cloudPlaces = CloudView<GeoPlace>()
    private val cloudShops = CloudView<Shop>()
    /** The cloud settings document's merge stamp; null when the cloud has none that may stop ours (missing, older schema). */
    @Volatile private var cloudSettingsStamp: Long? = null
    @Volatile private var cloudSettingsJson: String? = null
    /** The settings listener has reported from the server at least once this session; nothing of ours goes up before. */
    @Volatile private var settingsServerSeen = false
    /** v2.22: the settings stamp last sent or adopted, so the local observer does not bounce it straight back. */
    @Volatile private var seenSettings = -1L

    private fun db() = FirebaseFirestore.getInstance()
    private fun root(uid: String) = db().collection("users").document(uid)

    private fun stampOf(updatedAt: Long, createdAt: Long) = if (updatedAt > 0) updatedAt else createdAt

    /**
     * v1.70 (Q10): this build's sync schema. Written into every record we push. A writer that
     * omits it (any build older than v1.70, including iOS v1.52) reads back as 0, which is what
     * triggers the field-preserving merge below.
     */
    // v1.86 (N20): 71 — Item.missedAt joined the wire json. Older writers (<71) take the
    // field-preserving merge path below so the log is never clobbered by a stale build.
    const val SYNC_SCHEMA = 71

    /** Uploads serialise nulls so an intentional CLEAR travels as an explicit null, not a gap. */
    private val syncGson: com.google.gson.Gson =
        com.google.gson.GsonBuilder().serializeNulls().create()

    /**
     * v1.70 (Q10): merge a remote record without letting an older writer narrow it.
     *
     * Gson fills any ABSENT key with the Kotlin default, so deserialising a record written by a
     * build that predates a field silently reset that field (this is what wiped per-item
     * alertType when iOS v1.52 echoed items back). When the remote reports a lower schema we
     * therefore overlay ONLY the keys it actually carries on top of the local record; every
     * other field keeps its local value.
     */
    private fun <T : Any> mergeRecord(
        context: Context,
        json: String?,
        remoteVer: Int,
        cls: Class<T>,
        findLocal: (T) -> T?
    ): T? = runCatching {
        val raw = json ?: return@runCatching null
        val probe = gson.fromJson(raw, cls) ?: return@runCatching null
        val local = findLocal(probe)
        if (local == null || remoteVer >= SYNC_SCHEMA) {
            probe
        } else {
            // v2.10 (N6 pt2): the pure overlayOlderWriter() — V170Test calls the same function.
            val (merged, missing) = overlayOlderWriter(raw, local, cls)
            if (missing.isNotEmpty()) Logger.e(
                context, "SYNC", null,
                "${cls.simpleName} from older sync schema v$remoteVer \u2014 kept local " +
                    "${missing.size} field(s): ${missing.joinToString(",")}"
            )
            merged
        }
    }.getOrElse { Logger.e(context, "SYNC", it, "merge ${cls.simpleName} failed \u2014 record skipped"); null }

    private fun verOf(d: com.google.firebase.firestore.DocumentSnapshot): Int =
        runCatching { d.getLong("schemaVer")?.toInt() ?: 0 }.getOrDefault(0)

    /** The merge stamp in a document's envelope (0 when it carries none). */
    private fun envelopeStamp(d: com.google.firebase.firestore.DocumentSnapshot): Long =
        runCatching { d.getLong("updatedAt") ?: 0L }.getOrDefault(0L)

    /** Sign-out, sync switched off, another account: forget the cloud and wait for the server again. */
    private fun forgetCloud() {
        cloudItems.reset(); cloudCalls.reset(); cloudPlaces.reset(); cloudShops.reset()
        cloudSettingsStamp = null
        cloudSettingsJson = null
        settingsServerSeen = false
    }

    /** v2.22: the uid the listeners are attached for, and the last uid this process synced with. */
    @Volatile private var runningUid: String? = null
    @Volatile private var lastUid: String? = null
    /** v2.22: set by [primeFirstSync] when the account's own settings must win the first exchange. */
    @Volatile private var remoteWinsFirst = false

    /**
     * v2.22 (login check) — the ONE gate every upload passes. A record is written to /users/{uid}
     * only while the phone's data is linked to exactly that uid; an unlinked phone or a different
     * Google ID never uploads. Used by startIfEnabled and by every push function.
     */
    private fun gatedUid(context: Context): String? =
        SyncAuth.current()?.takeIf { LoginGate.allows(context, it) }

    /**
     * v2.22: when the account already has data, its settings document must win the first exchange.
     * [stamp] 0 = "remote wins": the local stamp is reset WITHOUT a push, and the reset value is
     * marked as already seen so the local observer does not send the phone's settings first.
     */
    fun primeFirstSync(remoteWins: Boolean) {
        if (!remoteWins) return
        runCatching {
            val cur = SettingsStore.s.value
            // A phone whose stamp is already 0 (settings never edited) still has to wait for the account.
            if (cur.settingsUpdatedAt != 0L) SettingsStore.applyRemote(cur.copy(settingsUpdatedAt = 0L))
            remoteWinsFirst = true
        }.onFailure { Logger.e(Stores.appContext, "SYNC", it, "first-sync priming failed; the phone's settings may be sent first") }
    }

    /**
     * v2.22 (review fix): the account's records, read from the server before a merge. Pushes are
     * plain `.set()` writes, so replaying the phone's records first would put an older phone version
     * over a newer one in the account whenever both hold the same id. Null = could not be read.
     */
    suspend fun readAccountRecords(context: Context, uid: String): AccountRecords? = runCatching {
        withTimeout(30_000) {
            val r = root(uid)
            suspend fun all(name: String): List<RemoteDoc> =
                r.collection(name).get(Source.SERVER).await().documents.map { RemoteDoc(it.getString("json"), verOf(it)) }
            val settings = r.collection("settings").document("app").get(Source.SERVER).await()
                .takeIf { it.exists() }?.let { RemoteDoc(it.getString("json"), verOf(it)) }
            AccountRecords(settings, all("items"), all("calls"), all("places"), all("shops"))
        }
    }.getOrElse {
        Logger.e(context, "SYNC", it, "the account's records could not be read before the merge; nothing is uploaded")
        null
    }

    /**
     * v2.22 (review fix): merges the account's records into the phone BEFORE the phone's records are
     * offered to the account, with the same per-record rule the listeners use (the newer change wins,
     * deletion markers included). Afterwards the phone holds, for every shared id, a version at least
     * as new as the account's, so the replay that follows can no longer roll the account back.
     */
    internal fun applyAccountRecords(context: Context, records: AccountRecords) {
        // The account's lists first. Merging its tasks reconciles them against the lists on the phone, and a
        // task whose list is not there loses its list; that altered task would then be sent back.
        records.settings?.takeIf { settingsDocUsable(it.ver, it.json) }?.let { d -> decodeSettings(d.json) }?.let { remoteIn ->
            val remote = SettingsStore.migrate(remoteIn)
            SettingsStore.update { s ->
                mirrorTaskListsIntoSettings(mirrorListsIntoSettings(s.copy(
                    shopLists = mergeShopLists(s.shopLists, remote.shopLists),     // per id, latest wins: the same merge
                    taskLists = mergeTaskLists(s.taskLists, remote.taskLists)      // the settings exchange does later
                )))
            }
        }
        val items = ItemStore.items.value.associateBy { it.id }
        applyItems(context, records.items.mapNotNull { d ->
            mergeRecord(context, d.json, d.ver, Item::class.java) { items[it.id] }?.let { runCatching { healItem(it) }.getOrNull() }
        })
        val calls = CallStore.calls.value.associateBy { it.id }
        applyCalls(context, records.calls.mapNotNull { d ->
            mergeRecord(context, d.json, d.ver, CallReminder::class.java) { calls[it.id] }?.let { runCatching { healCall(it) }.getOrNull() }
        })
        val places = PlaceStore.places.value.associateBy { it.id }
        applyPlaces(context, records.places.mapNotNull { d ->
            mergeRecord(context, d.json, d.ver, GeoPlace::class.java) { places[it.id] }?.let { runCatching { healPlace(it) }.getOrNull() }
        })
        val shops = ShopStore.shops.value.associateBy { it.id }
        applyShops(context, records.shops.mapNotNull { d ->
            mergeRecord(context, d.json, d.ver, Shop::class.java) { shops[it.id] }?.let { runCatching { healShop(it) }.getOrNull() }
        })
    }

    /** Start sync if opted-in and authed. Idempotent — safe to call on any state change. */
    fun startIfEnabled(context: Context) {
        val on = runCatching { SettingsStore.s.value.cloudSync }.getOrDefault(false)
        val uid = SyncAuth.current()
        if (!on || uid == null) { stop(); return }
        // v2.22 (login check): nothing is attached or uploaded until this phone's data is linked to
        // the signed-in Google ID. The gate starts the check itself (once per sign-in).
        if (!LoginGate.allows(context, uid)) {
            stop()
            runCatching { LoginGate.onBlocked(context, uid) }
                .onFailure { Logger.e(context, "LOGIN", it, "the account check could not start; sync stays off") }
            return
        }
        // Account switcher (design D4, review fix): an account that was paused reads what other devices changed
        // meanwhile and merges it into the phone before the phone's records are offered again. Until then nothing
        // is attached or uploaded; the read starts sync itself when it is done.
        if (runCatching { Accounts.mustReadCloudFirst(uid) }.getOrDefault(false)) {
            stop()
            runCatching { Accounts.readCloudThenStart(context, uid) }
                .onFailure { Logger.e(context, "ACCOUNT", it, "the cloud read after the switch back could not start; sync stays off") }
            return
        }
        // A different Google ID than the one the listeners belong to: detach before anything else.
        if (running && runningUid != uid) stop()
        if (running) return
        gatesPassed++
        running = true
        runningUid = uid
        val newAccount = lastUid != null && lastUid != uid
        if (newAccount) {
            // What was heard from the cloud belongs to the previous account: forget it, so this one's
            // listeners are awaited afresh and nothing of the other account's view decides an upload.
            forgetCloud()
            seenSettings = -1L
        }
        // The wait is also kept on the phone (LoginGate), so it survives the app being closed between the
        // link and the arrival of the account's settings; a new process would otherwise send its own first.
        val awaited = runCatching { LoginGate.awaitingAccountSettings(context, uid) }.getOrDefault(false)
        if (remoteWinsFirst || awaited) {
            // Mark the phone's current settings as "already sent" so the account's document arrives first.
            seenSettings = runCatching { SettingsStore.s.value.settingsUpdatedAt }.getOrDefault(0L)
            remoteWinsFirst = false
        }
        runCatching {
            Degrades.clear(Degrades.SYNC)   // v1.71 (N2): a clean attach means sync is healthy
            attachRemoteListeners(context, uid)
            startLocalObservers(context)
            // The observers only fire on change, and nothing goes up before the server has answered anyway:
            // the linked data is offered to this account — also after an account change in the same process —
            // by the start-up pass that follows each listener's first server snapshot (every push is gated).
            lastUid = uid
        }.onFailure {
            Logger.e(context, "SYNC", it, "sync start failed")
            running = false
            runningUid = null
        }
    }

    /** v2.22: true while every upload of the phone's settings is held back for the account's own. */
    internal fun settingsHeldFor(context: Context, uid: String?): Boolean =
        runCatching { LoginGate.awaitingAccountSettings(context, uid) }.getOrDefault(false)

    /** Tests only: what a new app process starts with (nothing remembered in memory). */
    internal fun forgetProcessStateForTest() {
        stop(); remoteWinsFirst = false; seenSettings = -1L; lastUid = null; gatesPassed = 0
    }

    fun stop() {
        regs.forEach { runCatching { it.remove() } }
        regs.clear()
        running = false
        runningUid = null
        // The next start (sync switched back on, another account) must hear from the server again first.
        forgetCloud()
    }

    // ---------------------------------------------------------------- remote -> local

    /**
     * Issue #23 — one record collection: keep [view] current, fold cloud changes into the local store, and —
     * once per session, when the first snapshot that is up to date with the server arrives — run the start-up
     * upload pass ([startupPush]). The listener includes metadata changes so that it also fires when the cache
     * catches up with the server WITHOUT any document changing; that event is what tells an unchanged
     * collection "the server has spoken".
     */
    private fun <T : Any> listen(
        context: Context, r: com.google.firebase.firestore.DocumentReference, name: String, cls: Class<T>, view: CloudView<T>,
        local: () -> List<T>, idOf: (T) -> Long, stampOf: (T) -> Long, heal: (T) -> T,
        apply: (List<T>) -> Unit, startupPush: () -> Unit
    ): ListenerRegistration = r.collection(name).addSnapshotListener(com.google.firebase.firestore.MetadataChanges.INCLUDE) { snap, e ->
        if (e != null) { Logger.e(context, "SYNC", e, "$name listen").also { Degrades.raise(context, Degrades.SYNC, "$name listen failed") }; return@addSnapshotListener }
        val s = snap ?: return@addSnapshotListener
        // A metadata-only event (a write confirmed, the cache now matches the server) changes no document.
        if (s.documentChanges.isNotEmpty()) {
            val byId = local().associateBy(idOf)
            val docs = ArrayList<CloudDoc<T>>()
            val incoming = ArrayList<T>()
            s.documents.forEach { d ->
                val ver = verOf(d)
                val rec = mergeRecord(context, d.getString("json"), ver, cls) { byId[idOf(it)] }
                    ?.let { runCatching { heal(it) }.getOrNull() }
                val id = rec?.let(idOf) ?: d.id.toLongOrNull() ?: return@forEach
                val stamp = maxOf(envelopeStamp(d), rec?.let(stampOf) ?: 0L)
                // An older writer's document is never "the same as ours": ours goes up once in the current schema.
                docs += CloudDoc(id, stamp, rec.takeIf { ver >= SYNC_SCHEMA })
                if (rec != null) incoming += rec
            }
            view.onSnapshot(docs)
            if (incoming.isNotEmpty()) apply(incoming)
        }
        if (view.onSource(s.metadata.isFromCache)) startupPush()
    }

    private fun attachRemoteListeners(context: Context, uid: String) {
        val r = root(uid)
        regs += listen(context, r, "items", Item::class.java, cloudItems, { ItemStore.items.value },
            { it.id }, { stampOf(it.updatedAt, it.createdAt) }, ::healItem,
            { applyItems(context, it) }, { pushItems(context, ItemStore.items.value, startupPass = true) })
        regs += listen(context, r, "calls", CallReminder::class.java, cloudCalls, { CallStore.calls.value },
            { it.id }, { stampOf(it.updatedAt, it.createdAt) }, ::healCall,
            { applyCalls(context, it) }, { pushCalls(context, CallStore.calls.value, startupPass = true) })
        regs += listen(context, r, "places", GeoPlace::class.java, cloudPlaces, { PlaceStore.places.value },
            { it.id }, { it.updatedAt }, ::healPlace,
            { applyPlaces(context, it) }, { pushPlaces(context, PlaceStore.places.value, startupPass = true) })
        regs += listen(context, r, "shops", Shop::class.java, cloudShops, { ShopStore.shops.value },
            { it.id }, { it.updatedAt }, ::healShop,
            { applyShops(context, it) }, { pushShops(context, ShopStore.shops.value, startupPass = true) })
        // Metadata changes included (this listener only): the step from "read from the phone's cache" to
        // "confirmed by the server" must arrive even when the document is the same, because the wait for
        // the account's settings ends only on a server-backed snapshot.
        regs += r.collection("settings").document("app").addSnapshotListener(com.google.firebase.firestore.MetadataChanges.INCLUDE) { snap, e ->
            if (e != null) { Logger.e(context, "SYNC", e, "settings listen").also { Degrades.raise(context, Degrades.SYNC, "settings listen failed") }; return@addSnapshotListener }
            val doc = snap ?: return@addSnapshotListener
            val rv = verOf(doc)
            val json = if (doc.exists()) doc.getString("json") else null
            val remote = if (json != null && rv >= SYNC_SCHEMA) decodeSettings(json) else null
            // Issue #23: what the cloud holds decides whether ours may go up (pushSettings). A missing or
            // older-schema document never stops ours. Recorded first, and the server gate opened first, so the
            // uploads the wait logic below releases are not held back by a view that is one step behind.
            cloudSettingsJson = json
            cloudSettingsStamp = if (remote == null) null else maxOf(envelopeStamp(doc), remote.settingsUpdatedAt)
            val firstFromServer = !doc.metadata.isFromCache && !settingsServerSeen
            if (!doc.metadata.isFromCache) settingsServerSeen = true
            // The server says there is no settings document this phone would adopt: stop waiting for one,
            // and send the phone's settings, which were held back for it.
            fun stopWaiting() {
                if (doc.metadata.isFromCache || !LoginGate.awaitingAccountSettings(context, uid)) return
                LoginGate.accountSettingsArrived(context)
                seenSettings = -1L
                pushSettings(context, SettingsStore.s.value)
            }
            if (remote == null) {
                // Nothing this phone would adopt: missing, unreadable, or from an older sync schema.
                runCatching { stopWaiting() }
                // v1.70 (Q10): a fresh or older install carries DEFAULT settings with a fresh
                // timestamp. Adopting it would reset this device's preferences wholesale, so a
                // lower-schema settings document is never applied. Items still merge normally.
                if (doc.exists() && rv < SYNC_SCHEMA) Logger.e(
                    context, "SYNC", null,
                    "settings document from older sync schema v$rv \u2014 not adopted (would " +
                        "overwrite this device's settings with the other device's defaults)"
                )
            } else applySettings(context, remote, fromServer = !doc.metadata.isFromCache)
            // The one start-up pass: a settings change made while this process was not running goes up now —
            // only when it is newer than the cloud's copy (the account's own document has just been applied),
            // and never while the account's settings are still awaited (pushSettings holds it).
            if (firstFromServer) pushSettings(context, SettingsStore.s.value, startupPass = true)
        }
    }

    private fun decodeItem(json: String?): Item? =
        json?.let { runCatching { healItem(gson.fromJson(it, Item::class.java)) }.getOrNull() }
    private fun decodeCall(json: String?): CallReminder? =
        json?.let { runCatching { healCall(gson.fromJson(it, CallReminder::class.java)) }.getOrNull() }
    private fun decodePlace(json: String?): GeoPlace? =
        json?.let { runCatching { healPlace(gson.fromJson(it, GeoPlace::class.java)) }.getOrNull() }

    private fun decodeShop(json: String?): Shop? =
        json?.let { runCatching { healShop(gson.fromJson(it, Shop::class.java)) }.getOrNull() }
    private fun decodeSettings(json: String?): AppSettings? =
        json?.let { runCatching { healSettings(gson.fromJson(it, AppSettings::class.java)) }.getOrNull() }

    private fun applyItems(context: Context, incoming: List<Item>) {
        val cur = ItemStore.items.value.associateBy { it.id }.toMutableMap()
        var changed = false
        incoming.forEach { inc ->
            val ex = cur[inc.id]
            if (ex == null || stampOf(inc.updatedAt, inc.createdAt) >= stampOf(ex.updatedAt, ex.createdAt)) {
                if (ex != inc) { cur[inc.id] = inc; changed = true }
            }
        }
        if (changed) {
            ItemStore.replaceAll(cur.values.toList())
            ShopListStore.reconcile(context)   // v2.11 (N48): an older device's new group becomes a list
            TaskListStore.reconcile(context)
            runCatching { AlarmScheduler.rescheduleAll(context) }
        }
    }

    private fun applyCalls(context: Context, incoming: List<CallReminder>) {
        val cur = CallStore.calls.value.associateBy { it.id }.toMutableMap()
        var changed = false
        incoming.forEach { inc ->
            val ex = cur[inc.id]
            if (ex == null || stampOf(inc.updatedAt, inc.createdAt) >= stampOf(ex.updatedAt, ex.createdAt)) {
                if (ex != inc) { cur[inc.id] = inc; changed = true }
            }
        }
        if (changed) CallStore.replaceAll(cur.values.toList())
    }

    private fun applyPlaces(context: Context, incoming: List<GeoPlace>) {
        val cur = PlaceStore.places.value.associateBy { it.id }.toMutableMap()
        var changed = false
        incoming.forEach { inc ->
            val ex = cur[inc.id]
            if (ex == null || inc.updatedAt >= ex.updatedAt) {
                if (ex != inc) { cur[inc.id] = inc; changed = true }
            }
        }
        if (changed) {
            PlaceStore.replaceAll(cur.values.toList())
            runCatching { Geofencer.registerAll(context) }
        }
    }

    private fun applyShops(context: Context, incoming: List<Shop>) {
        val cur = ShopStore.shops.value.associateBy { it.id }.toMutableMap()
        var changed = false
        incoming.forEach { inc ->
            val ex = cur[inc.id]
            if (ex == null || inc.updatedAt >= ex.updatedAt) {
                if (ex != inc) { cur[inc.id] = inc; changed = true }
            }
        }
        if (changed) {
            ShopStore.replaceAll(cur.values.toList())
            runCatching { Geofencer.registerAll(context) }
        }
    }

    private fun applySettings(context: Context, remoteIn: AppSettings) = applySettings(context, remoteIn, fromServer = true)

    /**
     * [fromServer] false = the snapshot came from the phone's own Firestore cache. While the account's
     * settings are awaited such a snapshot is shown (adopted) but does NOT end the wait: the cache can be
     * older than what another device wrote meanwhile, and sending the merged result then would overwrite it.
     */
    private fun applySettings(context: Context, remoteIn: AppSettings, fromServer: Boolean) {
        // v2.22: true while this phone was linked to an account whose settings must win the first exchange
        // and they have not arrived yet. Then they are adopted whatever the stamps say: a preference
        // changed on the phone in the meantime has a newer stamp, and must not make the phone skip them.
        val awaited = runCatching { LoginGate.awaitingAccountSettings(context, SyncAuth.current()) }.getOrDefault(false)
        val local = SettingsStore.s.value
        // v2.11 (N48): a pre-43 device's doc misses the new Booleans (Gson → false) — restore defaults.
        val remote = SettingsStore.migrate(remoteIn)
        // List data merges independently of the preference document's timestamp. An older
        // preferences snapshot can still carry a newer list edit or deletion.
        val taskLists = mergeTaskLists(local.taskLists, remote.taskLists)
        if (!awaited && remoteIn.settingsUpdatedAt <= local.settingsUpdatedAt) {
            if (taskLists != local.taskLists) {
                SettingsStore.update { current -> mirrorTaskListsIntoSettings(current.copy(taskLists = taskLists)) }
                TaskListStore.reconcile(context)
            }
            return
        }
        // Keep device-local fields; union groups/topics so neither device loses one.
        val merged = remote.copy(
            shopLists = mergeShopLists(local.shopLists, remote.shopLists),   // v2.11 (N48): per id, latest wins
            taskLists = taskLists,
            cloudSync = local.cloudSync,                 // the toggle is per-device
            lastSyncAt = local.lastSyncAt,
            lastDataBackupAt = local.lastDataBackupAt,
            tasksGroups = (local.tasksGroups + remote.tasksGroups).distinct(),
            shopGroups = (local.shopGroups + remote.shopGroups).distinct(),
            learnTopics = (local.learnTopics + remote.learnTopics).distinct()
        ).let {
            // Account switcher (design D4): how this phone updates itself belongs to the phone. It is not taken
            // from another device's or another account's settings document.
            withPhonePreferencesOf(it, local)
        }.let { m ->
            // v2.22 (review fix): at the first exchange after a link the phone's untracked spend must not
            // vanish (after "Merge both" it holds the phone's own amounts). Months only the phone has are
            // kept; for a month both have, the account's amount stands (the phone's is in the pre-merge backup).
            if (awaited) m.copy(shopUntracked = local.shopUntracked + remote.shopUntracked) else m
        }
        seenSettings = remote.settingsUpdatedAt
        // The account's settings are in: uploads are released (see pushSettings) before the merged result is stored.
        if (awaited && fromServer) runCatching { LoginGate.accountSettingsArrived(context) }
        // A merged result the account does not have yet is stamped newer, so it is sent back.
        if (taskLists != remote.taskLists || merged.shopUntracked != remote.shopUntracked) SettingsStore.applyRemote(merged.copy(
            settingsUpdatedAt = maxOf(System.currentTimeMillis(), local.settingsUpdatedAt, remote.settingsUpdatedAt)
                .let { if (it == Long.MAX_VALUE) it else it + 1L }
        ))
        else SettingsStore.applyRemote(merged)
        ShopListStore.reconcile(context)   // v2.11 (N48): heal duplicate names, stamp items, re-mirror
        TaskListStore.reconcile(context)
        ShopListStore.rescheduleShoppingDays(context)
        // Open Settings pages took their snapshot before this; "Discard" must not put that back over it.
        if (awaited && fromServer) runCatching { LoginGate.accountBoundary() }
    }

    // ---------------------------------------------------------------- local -> remote

    private fun startLocalObservers(context: Context) {
        if (observersStarted) return
        observersStarted = true
        scope.launch { ItemStore.items.collect { if (running) pushItems(context, it) } }
        scope.launch { CallStore.calls.collect { if (running) pushCalls(context, it) } }
        scope.launch { PlaceStore.places.collect { if (running) pushPlaces(context, it) } }
        scope.launch { ShopStore.shops.collect { if (running) pushShops(context, it) } }
        scope.launch { SettingsStore.s.collect { if (running) pushSettings(context, it) } }
    }

    /**
     * Issue #23: only what [CloudView.toPush] allows goes up — nothing before the server has been heard from,
     * never over a newer cloud copy. [startupPass] is the one pass after a listener's first server snapshot.
     * Every push is still gated by the login check ([gatedUid]).
     */
    private fun pushItems(context: Context, list: List<Item>, startupPass: Boolean = false) {
        val uid = gatedUid(context) ?: return
        val col = root(uid).collection("items")
        cloudItems.toPush(list, { it.id }, { stampOf(it.updatedAt, it.createdAt) }, startupPass).forEach { rec ->
            cloudItems.notePushed(rec.id, stampOf(rec.updatedAt, rec.createdAt), rec)
            runCatching {
                col.document(rec.id.toString())
                    .set(mapOf("json" to syncGson.toJson(rec), "updatedAt" to rec.updatedAt, "schemaVer" to SYNC_SCHEMA))
                    .addOnFailureListener { Logger.e(context, "SYNC", it, "item push ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "item push failed") } }
            }.onFailure { Logger.e(context, "SYNC", it, "item push threw ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "item push failed") } }
        }
    }

    private fun pushCalls(context: Context, list: List<CallReminder>, startupPass: Boolean = false) {
        val uid = gatedUid(context) ?: return
        val col = root(uid).collection("calls")
        cloudCalls.toPush(list, { it.id }, { stampOf(it.updatedAt, it.createdAt) }, startupPass).forEach { rec ->
            cloudCalls.notePushed(rec.id, stampOf(rec.updatedAt, rec.createdAt), rec)
            runCatching {
                col.document(rec.id.toString())
                    .set(mapOf("json" to syncGson.toJson(rec), "updatedAt" to rec.updatedAt, "schemaVer" to SYNC_SCHEMA))
                    .addOnFailureListener { Logger.e(context, "SYNC", it, "call push ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "call push failed") } }
            }.onFailure { Logger.e(context, "SYNC", it, "call push threw ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "call push failed") } }
        }
    }

    private fun pushPlaces(context: Context, list: List<GeoPlace>, startupPass: Boolean = false) {
        val uid = gatedUid(context) ?: return
        val col = root(uid).collection("places")
        cloudPlaces.toPush(list, { it.id }, { it.updatedAt }, startupPass).forEach { rec ->
            cloudPlaces.notePushed(rec.id, rec.updatedAt, rec)
            runCatching {
                col.document(rec.id.toString())
                    .set(mapOf("json" to syncGson.toJson(rec), "updatedAt" to rec.updatedAt, "schemaVer" to SYNC_SCHEMA))
                    .addOnFailureListener { Logger.e(context, "SYNC", it, "place push ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "place push failed") } }
            }.onFailure { Logger.e(context, "SYNC", it, "place push threw ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "place push failed") } }
        }
    }

    private fun pushShops(context: Context, list: List<Shop>, startupPass: Boolean = false) {
        val uid = gatedUid(context) ?: return
        val col = root(uid).collection("shops")
        cloudShops.toPush(list, { it.id }, { it.updatedAt }, startupPass).forEach { rec ->
            cloudShops.notePushed(rec.id, rec.updatedAt, rec)
            runCatching {
                col.document(rec.id.toString())
                    .set(mapOf("json" to syncGson.toJson(rec), "updatedAt" to rec.updatedAt, "schemaVer" to SYNC_SCHEMA))
                    .addOnFailureListener { Logger.e(context, "SYNC", it, "shop push ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "shop push failed") } }
            }.onFailure { Logger.e(context, "SYNC", it, "shop push threw ${rec.id}").also { Degrades.raise(context, Degrades.SYNC, "shop push failed") } }
        }
    }

    private fun pushSettings(context: Context, s: AppSettings, startupPass: Boolean = false) {
        val uid = gatedUid(context) ?: return
        // v2.22 (review fix): while the account's settings are awaited NOTHING of the phone's settings is
        // sent, also not after a preference is changed in the meantime. Not marked as sent, so the latest
        // state goes out once the wait is over.
        if (settingsHeldFor(context, uid)) return
        // Issue #23: nothing before the server has been heard from, and never over a newer cloud copy.
        if (!settingsServerSeen) return
        if (seenSettings == s.settingsUpdatedAt) return
        val json = syncGson.toJson(Backup.settingsForSync(s))
        if (!shouldPushRecord(s.settingsUpdatedAt, cloudSettingsStamp, json == cloudSettingsJson, startupPass)) return
        seenSettings = s.settingsUpdatedAt
        cloudSettingsStamp = s.settingsUpdatedAt
        cloudSettingsJson = json
        runCatching {
            root(uid).collection("settings").document("app")
                .set(mapOf("json" to json, "updatedAt" to s.settingsUpdatedAt, "schemaVer" to SYNC_SCHEMA))
                .addOnFailureListener { Logger.e(context, "SYNC", it, "settings push").also { Degrades.raise(context, Degrades.SYNC, "settings push failed") } }
        }.onFailure { Logger.e(context, "SYNC", it, "settings push threw").also { Degrades.raise(context, Degrades.SYNC, "settings push failed") } }
    }
}
