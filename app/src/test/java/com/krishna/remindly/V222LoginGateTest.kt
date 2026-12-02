package com.krishna.remindly

import android.app.AlarmManager
import android.content.Context
import androidx.test.core.app.ApplicationProvider
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.io.File

/**
 * v2.22 — the login check on the phone (design D2, issue #32), against the real stores, the real
 * (shadowed) AlarmManager and the real SyncRepo gate. There is no Firebase in a unit test, so the
 * signed-in ID and the cloud probe are the two documented test seams; a live sign-in with two real
 * Google IDs stays a device check (DEVICE-CHECKLIST section LC).
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [28])
class V222LoginGateTest {

    private lateinit var context: Context
    private lateinit var am: AlarmManager
    private var probes = 0
    private var reads = 0

    private fun cloudIs(area: CloudArea, settingsDoc: Boolean = area == CloudArea.HAS_DATA) {
        LoginGate.probe = { _, _ -> probes++; CloudProbe(area, settingsDoc) }
    }

    /** What the account holds when a merge reads it (records as the wire carries them). */
    private fun accountHolds(items: List<Item> = emptyList(), calls: List<CallReminder> = emptyList(), settings: AppSettings? = null) {
        val records = AccountRecords(
            settings = settings?.let { RemoteDoc(gson.toJson(it), SyncRepo.SYNC_SCHEMA) },
            items = items.map { RemoteDoc(gson.toJson(it), SyncRepo.SYNC_SCHEMA) },
            calls = calls.map { RemoteDoc(gson.toJson(it), SyncRepo.SYNC_SCHEMA) }
        )
        LoginGate.readAccount = { _, _ -> reads++; records }
    }

    /** The real listener apply path, without a Firestore connection (same route as TaskListsTest). */
    private fun settingsArrive(remote: AppSettings) {
        val apply = SyncRepo::class.java.getDeclaredMethod("applySettings", Context::class.java, AppSettings::class.java)
        apply.isAccessible = true
        apply.invoke(SyncRepo, context, remote)
    }

    /** The same path for a snapshot that came from the phone's Firestore cache, not yet from the server. */
    private fun cachedSettingsArrive(remote: AppSettings) {
        val apply = SyncRepo::class.java.getDeclaredMethod(
            "applySettings", Context::class.java, AppSettings::class.java, Boolean::class.javaPrimitiveType
        )
        apply.isAccessible = true
        apply.invoke(SyncRepo, context, remote, false)
    }

    private fun task(id: Long, title: String, updatedAt: Long, deletedAt: Long? = null) =
        Item(id = id, tab = Tab.TASKS, title = title, createdAt = 10L, updatedAt = updatedAt, deletedAt = deletedAt)

    /** A cloud read that does not answer until the test lets it: the moment a person can still press Cancel. */
    private fun cloudAnswersLater(): kotlinx.coroutines.CompletableDeferred<CloudProbe> {
        val answer = kotlinx.coroutines.CompletableDeferred<CloudProbe>()
        LoginGate.probe = { _, _ -> probes++; answer.await() }
        return answer
    }

    /** The first ID's phone, the second ID signed in, "Merge into the second ID" confirmed, cloud not read yet. */
    private fun mergeConfirmedWhileTheCloudIsStillRead(): kotlinx.coroutines.CompletableDeferred<CloudProbe> {
        ItemStore.upsert(oneTask())
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        signIn("uid-second", "second.id@gmail.com")
        val answer = cloudAnswersLater()
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, asked.outcome)
        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)
        assertTrue("the merge is waiting for the cloud read", LoginGate.busy.value)
        assertEquals("nothing is linked while it waits", "uid-first", LoginGate.linkedUid(context))
        return answer
    }

    private fun backupFolder() = File(context.getExternalFilesDir(null), "backups")

    private fun preSyncBackups(): List<String> =
        backupFolder().listFiles()?.map { it.name }?.filter { it.startsWith("pre-cloud-sync-") } ?: emptyList()

    @Before fun setup() {
        context = ApplicationProvider.getApplicationContext()
        Stores.init(context)
        am = context.getSystemService(AlarmManager::class.java)
        shadowOf(am).scheduledAlarms.clear()
        emptyThePhone()
        SettingsStore.update { it.copy(cloudSync = true) }
        SetAside.dir(context).deleteRecursively()
        backupFolder().listFiles()?.filter { it.name.startsWith("pre-cloud-sync-") }?.forEach { it.delete() }
        SyncRepo.forgetProcessStateForTest()                      // every test starts like a fresh app process
        LoginGate.resetForTest(context)
        SyncAuth.testUid = null
        SyncAuth.testEmail = null
        probes = 0
        reads = 0
        accountHolds()                                           // an account whose records read fine and are empty
    }

    @After fun tearDown() {
        SyncRepo.stop()
        SyncAuth.testUid = null
        SyncAuth.testEmail = null
        LoginGate.resetForTest(context)
    }

    private fun emptyThePhone() {
        ItemStore.replaceAll(emptyList()); CallStore.replaceAll(emptyList()); PlaceStore.replaceAll(emptyList())
        ShopStore.replaceAll(emptyList()); CityStore.replaceAll(emptyList()); ChainStore.replaceAll(emptyList())
        ProductStore.replaceAll(emptyList(), emptyList())
        SettingsStore.update { withoutAccountData(it) }
    }

    private fun signIn(uid: String, email: String) { SyncAuth.testUid = uid; SyncAuth.testEmail = email }

    private fun oneTask(id: Long = 41L) = Item(id = id, tab = Tab.TASKS, title = "Pay rent", dueAt = System.currentTimeMillis() + 3_600_000L)

    private fun codes(): List<Int> = shadowOf(am).scheduledAlarms.map { shadowOf(it.operation).requestCode }

    // ---------------------------------------------------------------- what "empty" means

    @Test fun aFreshPhone_countsAsEmpty() {
        assertFalse(LoginGate.deviceHasData())
        ItemStore.upsert(oneTask())
        assertTrue(LoginGate.deviceHasData())
    }

    @Test fun untrackedSpendAlone_countsAsData_soItIsNeverUploadedByAssumption() {
        SettingsStore.update { it.copy(shopUntracked = mapOf("2026-11" to 450.0)) }
        assertTrue(LoginGate.deviceHasData())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        assertEquals("the person is asked; the spend is not sent silently", LoginOutcome.ASK_COPY_OR_BLANK, LoginGate.pending.value?.outcome)
        assertNull(LoginGate.linkedUid(context))
    }

    // ---------------------------------------------------------------- the link (device-only)

    @Test fun theLink_isSaved_cleared_andNeverPartOfABackup() {
        assertNull(LoginGate.linkedUid(context))
        assertFalse(LoginGate.linkChecked(context))
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals("first.id@gmail.com", LoginGate.linkedEmail(context))
        assertTrue(LoginGate.linkChecked(context))
        assertFalse(Backup.exportDataJson().contains("uid-first"))
        assertFalse(Backup.exportSettingsJson().contains("uid-first"))
        assertFalse(Backup.exportJson().contains("uid-first"))
        LoginGate.link(context, null, null)
        assertNull(LoginGate.linkedUid(context))
        assertTrue("clearing the link must not re-open the one-time upgrade", LoginGate.linkChecked(context))
    }

    @Test fun upgrade_isConsideredOnce_andALaterFirstSignInIsNotMistakenForIt() {
        // First start after the update with nobody signed in: nothing to link, but the question is closed.
        LoginGate.applyUpgradeLink(context)
        assertNull(LoginGate.linkedUid(context))
        assertTrue(LoginGate.linkChecked(context))
        // Later a Google ID signs in while the sync switch is still on (Android leaves it on after sign-out):
        signIn("uid-new", "new.id@gmail.com")
        LoginGate.applyUpgradeLink(context)
        assertNull("a later sign-in must be checked, never linked silently", LoginGate.linkedUid(context))
    }

    @Test fun upgrade_linksAPhoneThatWasAlreadySyncing() {
        signIn("uid-first", "first.id@gmail.com")
        ItemStore.upsert(oneTask())
        LoginGate.applyUpgradeLink(context)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals("first.id@gmail.com", LoginGate.linkedEmail(context))
        assertEquals("nothing moves at upgrade", 1, ItemStore.items.value.size)
    }

    // ---------------------------------------------------------------- the gate, in the reporter's terms

    @Test fun afterASecondIdSignsIn_syncDoesNotStart_andThePersonIsAsked() {
        ItemStore.upsert(oneTask())                              // belongs to the first ID
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        signIn("uid-second", "second.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)

        SyncRepo.startIfEnabled(context)                         // what sign-in, app start and the switch all call

        assertFalse("no listener, no upload for the second ID", SyncRepo.isRunning)
        assertFalse(LoginGate.allows(context, "uid-second"))
        val asked = LoginGate.pending.value
        assertNotNull(asked)
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, asked!!.outcome)
        assertEquals("first.id@gmail.com", asked.ownerEmail)
        assertEquals("second.id@gmail.com", asked.email)
        assertEquals("a linked phone is decided without reading the cloud", 0, probes)
        assertEquals("uid-first", LoginGate.linkedUid(context))  // and nothing changed yet
        assertEquals(1, ItemStore.items.value.size)
    }

    /** Negative control: with the link pointing at the signed-in ID (all that existed before 2.22) nothing is asked. */
    @Test fun negativeControl_whenThePhoneBelongsToTheSignedInId_nothingIsAsked() {
        ItemStore.upsert(oneTask())
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        signIn("uid-first", "first.id@gmail.com")
        assertTrue(LoginGate.allows(context, "uid-first"))
        SyncRepo.startIfEnabled(context)                         // goes on to attach (no Firestore here: logged, not thrown)
        assertNull(LoginGate.pending.value)
        assertFalse(LoginGate.waiting.value)
        assertEquals(0, probes)
    }

    @Test fun theCheckRunsOncePerSignIn_andSyncKeepsWaitingAfterTheSheetIsDismissed() {
        ItemStore.upsert(oneTask())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        assertEquals(LoginOutcome.ASK_COPY_OR_BLANK, LoginGate.pending.value?.outcome)
        LoginGate.later()                                        // swiped away without choosing
        SyncRepo.startIfEnabled(context)                         // e.g. the app's own refresh of the Firebase link
        assertNull("no second sheet by itself", LoginGate.pending.value)
        assertTrue(LoginGate.waiting.value)
        assertFalse(SyncRepo.isRunning)
        assertNull(LoginGate.linkedUid(context))
        LoginGate.retry(context)                                 // "Check this account" in Settings
        assertEquals(LoginOutcome.ASK_COPY_OR_BLANK, LoginGate.pending.value?.outcome)
    }

    // ---------------------------------------------------------------- A, C, G

    @Test fun caseA_newAccountOnAnEmptyPhone_linksWithoutAQuestion() {
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        val stamp = SettingsStore.s.value.settingsUpdatedAt
        SyncRepo.startIfEnabled(context)
        assertNull(LoginGate.pending.value)
        assertEquals("uid-new", LoginGate.linkedUid(context))
        assertTrue(LoginGate.notice.value!!.startsWith("New account."))
        assertEquals("a new account keeps the phone's settings stamp: the phone creates the document", stamp, SettingsStore.s.value.settingsUpdatedAt)
        assertFalse(LoginGate.waiting.value)
    }

    @Test fun caseC_existingAccountOnAnEmptyPhone_linksAndLetsTheAccountsSettingsWin() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        assertTrue(SettingsStore.s.value.settingsUpdatedAt > 0L)
        SyncRepo.startIfEnabled(context)
        assertNull(LoginGate.pending.value)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertTrue(LoginGate.notice.value!!.startsWith("Found your data."))
        assertEquals("the account's settings document must win the first exchange", 0L, SettingsStore.s.value.settingsUpdatedAt)
    }

    @Test fun caseG_whenTheCloudCannotBeRead_nothingIsLinkedOrUploaded() {
        ItemStore.upsert(oneTask())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.UNKNOWN)
        SyncRepo.startIfEnabled(context)
        assertEquals(LoginOutcome.CHECK_FAILED, LoginGate.pending.value?.outcome)
        assertNull(LoginGate.linkedUid(context))
        assertFalse(SyncRepo.isRunning)
        assertEquals(1, ItemStore.items.value.size)
        // "Try again" with the network back: the same phone is now asked properly.
        cloudIs(CloudArea.EMPTY)
        LoginGate.retry(context)
        assertEquals(LoginOutcome.ASK_COPY_OR_BLANK, LoginGate.pending.value?.outcome)
    }

    // ---------------------------------------------------------------- review fix 1: records but no settings document

    @Test fun anAccountWithRecordsButNoSettingsDocument_letsThePhoneCreateIt() {
        // The Windows app uploads records but never the settings document. The phone must then be the
        // one that writes it; resetting its stamp here would leave the document missing.
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA, settingsDoc = false)
        val before = SettingsStore.s.value.settingsUpdatedAt
        assertTrue(before > 0L)
        SyncRepo.startIfEnabled(context)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals("the phone keeps its stamp, so its settings are sent and the document is created",
            before, SettingsStore.s.value.settingsUpdatedAt)
    }

    @Test fun mergeIntoAnAccountWithoutASettingsDocument_keepsThePhonesStampToo() {
        ItemStore.upsert(oneTask())
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA, settingsDoc = false)
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, asked.outcome)
        assertFalse(asked.settingsDoc)
        val before = SettingsStore.s.value.settingsUpdatedAt
        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals(before, SettingsStore.s.value.settingsUpdatedAt)
    }

    // ---------------------------------------------------------------- review fix 2: Cancel while the cloud is read

    @Test fun cancelWhileAMergeIsStillReadingTheCloud_linksAndUploadsNothing() {
        val answer = mergeConfirmedWhileTheCloudIsStillRead()

        LoginGate.cancel(context)                                 // the person changes their mind
        answer.complete(CloudProbe(CloudArea.HAS_DATA))           // ... and only then the cloud answers

        assertFalse(LoginGate.busy.value)
        assertEquals("the first ID's data must still belong to the first ID", "uid-first", LoginGate.linkedUid(context))
        assertFalse("the second ID may not upload it", LoginGate.allows(context, "uid-second"))
        assertNull(LoginGate.pending.value)
        assertFalse(SettingsStore.s.value.cloudSync)
        assertTrue("no merge backup: the merge never ran", preSyncBackups().isEmpty())
        // Reporter's end state: switching Cloud sync back on asks again instead of uploading.
        cloudIs(CloudArea.HAS_DATA)
        SettingsStore.update { it.copy(cloudSync = true) }
        LoginGate.retry(context)
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, LoginGate.pending.value?.outcome)
        assertFalse(SyncRepo.isRunning)
    }

    @Test fun dismissingTheSheet_orADifferentIdSigningIn_alsoDropsTheWaitingMerge() {
        var answer = mergeConfirmedWhileTheCloudIsStillRead()
        LoginGate.later()                                         // sheet swiped away
        answer.complete(CloudProbe(CloudArea.HAS_DATA))
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertTrue(preSyncBackups().isEmpty())

        setup()                                                   // a clean phone for the second half
        answer = mergeConfirmedWhileTheCloudIsStillRead()
        signIn("uid-third", "third.id@gmail.com")                 // the session changed under the read
        answer.complete(CloudProbe(CloudArea.HAS_DATA))
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertFalse(LoginGate.allows(context, "uid-third"))
        assertTrue(preSyncBackups().isEmpty())
    }

    @Test fun negativeControl_withoutCancel_theSameMergeGoesThrough() {
        val answer = mergeConfirmedWhileTheCloudIsStillRead()
        answer.complete(CloudProbe(CloudArea.HAS_DATA))
        assertEquals("uid-second", LoginGate.linkedUid(context))
        assertEquals(1, preSyncBackups().size)
        assertEquals("the second ID's own settings win the first exchange", 0L, SettingsStore.s.value.settingsUpdatedAt)
    }

    // ---------------------------------------------------------------- review fix 9: the wait survives a restart

    @Test fun closingTheAppBeforeTheAccountsSettingsArrive_doesNotSendThePhonesSettingsFirst() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)                               // an existing account, with settings
        SyncRepo.startIfEnabled(context)                          // case C: linked without a question
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals(0L, SettingsStore.s.value.settingsUpdatedAt)
        assertTrue(LoginGate.awaitingAccountSettings(context, "uid-first"))

        SyncRepo.forgetProcessStateForTest()                      // the app is closed and opened again
        SyncRepo.startIfEnabled(context)                          // RemindlyApp does this at start

        assertTrue("the phone's settings must still be held back", SyncRepo.settingsHeldFor(context, "uid-first"))
        assertTrue(LoginGate.awaitingAccountSettings(context, "uid-first"))

        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L))   // the account's settings arrive
        assertFalse("the wait ends when they arrive", LoginGate.awaitingAccountSettings(context, "uid-first"))
        assertEquals(5_000L, SettingsStore.s.value.settingsUpdatedAt)
    }

    @Test fun negativeControl_withoutTheSavedWait_aNewProcessWouldSendThePhonesSettings() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.accountSettingsArrived(context)                 // what the phone remembered before: nothing
        SyncRepo.forgetProcessStateForTest()
        SyncRepo.startIfEnabled(context)
        assertFalse(SyncRepo.settingsHeldFor(context, "uid-first"))
    }

    @Test fun theWait_isSetEvenWhenThePhonesStampWasAlreadyZero_andBelongsToOneLink() {
        SettingsStore.applyRemote(SettingsStore.s.value.copy(settingsUpdatedAt = 0L))   // settings never edited
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        assertTrue(LoginGate.awaitingAccountSettings(context, "uid-first"))
        assertTrue(SyncRepo.settingsHeldFor(context, "uid-first"))
        assertFalse(LoginGate.awaitingAccountSettings(context, "uid-second"))
        LoginGate.link(context, "uid-second", "second.id@gmail.com")
        assertFalse("a wait never outlives its link", LoginGate.awaitingAccountSettings(context, "uid-second"))
    }

    @Test fun aNewAccount_orOneWithoutASettingsDocument_isNotWaitedFor() {
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        assertEquals("uid-new", LoginGate.linkedUid(context))
        assertFalse("the phone creates the settings document, so nothing holds it back", LoginGate.awaitingAccountSettings(context, "uid-new"))
        assertFalse(SyncRepo.settingsHeldFor(context, "uid-new"))
    }

    // ---------------------------------------------------------------- review fix 10: a preference changed while waiting

    @Test fun aPreferenceChangedBeforeTheAccountsSettingsArrive_isNotSent_andTheAccountsSettingsAreStillAdopted() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)                          // case C, waiting for the account's settings
        SettingsStore.update { it.copy(shopGroupByGroup = !it.shopGroupByGroup) }   // "Group by shop" tapped meanwhile
        val phoneStamp = SettingsStore.s.value.settingsUpdatedAt
        assertTrue(phoneStamp > 5_000L)
        assertTrue("nothing of the phone's settings may be sent yet", SyncRepo.settingsHeldFor(context, "uid-first"))

        // The account's settings arrive with an OLDER stamp than the phone's edit, carrying the account's list and spend.
        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L, shopLists = listOf(ShopList(id = 46L, name = "Groceries", updatedAt = 5L)),
            shopUntracked = mapOf("2026-11" to 30.0)))

        val s = SettingsStore.s.value
        assertEquals("the account's list is on the phone before anything is sent", listOf(46L), liveLists(s.shopLists).map { it.id })
        assertEquals(mapOf("2026-11" to 30.0), s.shopUntracked)
        assertFalse("the wait is over", SyncRepo.settingsHeldFor(context, "uid-first"))
    }

    @Test fun negativeControl_withoutTheWait_anOlderAccountDocumentIsSkipped_andThePhonesSettingsWouldGoOut() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.accountSettingsArrived(context)                 // the rule before: nothing held once sync runs
        SettingsStore.update { it.copy(shopGroupByGroup = !it.shopGroupByGroup) }
        assertFalse(SyncRepo.settingsHeldFor(context, "uid-first"))
        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L, shopLists = listOf(ShopList(id = 46L, name = "Groceries", updatedAt = 5L))))
        assertTrue("the account's list never reached the phone that is about to overwrite it", SettingsStore.s.value.shopLists.isEmpty())
    }

    @Test fun aCachedCopyOfTheAccountsSettings_isShown_butDoesNotEndTheWait() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)                          // case C, waiting
        SyncRepo.forgetProcessStateForTest()                      // the app was closed and reopened, offline
        SyncRepo.startIfEnabled(context)

        // The phone's cache answers first, with the document as it was when the account was checked.
        cachedSettingsArrive(AppSettings(settingsUpdatedAt = 5_000L, shopLists = listOf(ShopList(id = 46L, name = "Groceries", updatedAt = 5L))))
        assertEquals("the cached lists are shown", listOf(46L), liveLists(SettingsStore.s.value.shopLists).map { it.id })
        assertTrue("but nothing is sent on the strength of a cache", SyncRepo.settingsHeldFor(context, "uid-first"))

        // The server answers: meanwhile another device added a list.
        settingsArrive(AppSettings(settingsUpdatedAt = 6_000L, shopLists = listOf(
            ShopList(id = 46L, name = "Groceries", updatedAt = 5L), ShopList(id = 47L, name = "Pharmacy", updatedAt = 6L))))
        assertEquals(setOf(46L, 47L), liveLists(SettingsStore.s.value.shopLists).map { it.id }.toSet())
        assertFalse("only now may the phone send", SyncRepo.settingsHeldFor(context, "uid-first"))
    }

    // ---------------------------------------------------------------- review fix 11: an open Settings page at the boundary

    @Test fun discardInAnOpenSettingsPage_cannotBringThePreviousIdsDataBack() {
        // Settings is open while the first ID's data is on the phone: this is the page's "before" snapshot.
        SettingsStore.update {
            it.copy(learnTopics = listOf("Physics"), groupIcons = mapOf("Physics" to "P"), shopUntracked = mapOf("2026-11" to 450.25))
        }
        ItemStore.upsert(oneTask())
        val openPageSnapshot = SettingsStore.s.value
        val before = LoginGate.accountEpoch.value

        val screens = LoginGate.setAsideEpoch.value
        ShopCompletePrompt.request(oneTask())                     // a checkout prompt open for one of its items
        SetAside.clearDevice(context)                             // Keep separate, from that Settings page
        assertTrue("a set-aside is an account boundary", LoginGate.accountEpoch.value > before)
        assertTrue("... and makes the main screen start over, closing every open editor", LoginGate.setAsideEpoch.value > screens)
        assertNull("no prompt keeps a removed item", ShopCompletePrompt.pending.value)
        val cleared = SettingsStore.s.value

        // What the main screen does at a boundary, then what "Discard" restores from.
        val rebased = snapshotAfterAccountChange(openPageSnapshot, cleared)!!
        val afterDiscard = gson.toJson(Backup.settingsForSync(keepListData(rebased, cleared)))
        assertFalse(afterDiscard.contains("Physics") || afterDiscard.contains("450.25"))
        assertNull("no page open, nothing to rebase", snapshotAfterAccountChange(null, cleared))
        // Negative control: Discard from the snapshot taken before the boundary puts the first ID's topic and icon back.
        val stale = gson.toJson(Backup.settingsForSync(keepListData(openPageSnapshot, cleared)))
        assertTrue(stale.contains("Physics"))
        assertFalse("spend is data and is never taken from a snapshot", stale.contains("450.25"))
    }

    @Test fun linkingAndTheArrivalOfTheAccountsSettings_areAccountBoundariesToo() {
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        val before = LoginGate.accountEpoch.value
        SyncRepo.startIfEnabled(context)                          // linked
        val linked = LoginGate.accountEpoch.value
        assertTrue(linked > before)
        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L))   // downloaded
        assertTrue(LoginGate.accountEpoch.value > linked)
        val later = LoginGate.accountEpoch.value
        settingsArrive(AppSettings(settingsUpdatedAt = 6_000L))   // ordinary sync afterwards is not a boundary
        assertEquals(later, LoginGate.accountEpoch.value)
    }

    // ---------------------------------------------------------------- review fix 4: reconcile before the merge replays

    @Test fun mergeTakesTheAccountsRecordsFirst_soNothingOlderIsSentOverANewerOne() {
        ItemStore.replaceAll(listOf(
            task(41L, "Phone, older", 100L), task(42L, "Phone, newer", 300L), task(43L, "Only on the phone", 120L),
            task(46L, "Deleted in the account since", 100L)
        ))
        accountHolds(items = listOf(
            task(41L, "Account, newer", 200L), task(42L, "Account, older", 150L), task(45L, "Only in the account", 90L),
            task(46L, "Deleted in the account since", 250L, deletedAt = 250L)
        ))
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, asked.outcome)
        assertEquals("asking reads no records", 0, reads)

        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)

        assertEquals(1, reads)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        val now = ItemStore.items.value.associateBy { it.id }
        // Reporter's terms: whatever the phone sends next, for an id the account also has it is never older.
        assertEquals("Account, newer", now[41L]!!.title)
        assertEquals(200L, now[41L]!!.updatedAt)
        assertEquals("Phone, newer", now[42L]!!.title)
        assertEquals("Only on the phone", now[43L]!!.title)
        assertEquals("Only in the account", now[45L]!!.title)
        assertNotNull("the account's deletion marker wins over the phone's older live copy", now[46L]!!.deletedAt)
        // ... and the phone's own versions are in the backup that was written before any of it.
        val backup = backupFolder().listFiles()!!.first { it.name.startsWith("pre-cloud-sync-") }.readText()
        assertTrue(backup.contains("Phone, older"))
    }

    @Test fun mergeTakesTheAccountsListsBeforeItsTasks_soTheyKeepTheirList() {
        val office = TaskList(id = 70L, name = "Office", createdAt = 1L, updatedAt = 1L)
        val inOffice = task(41L, "Send the report", 200L).copy(listId = 70L, group = "Office")
        ItemStore.replaceAll(listOf(task(43L, "Only on the phone", 120L)))
        accountHolds(items = listOf(inOffice), settings = AppSettings(settingsUpdatedAt = 5_000L, taskLists = listOf(office)))
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        val merged = ItemStore.items.value.first { it.id == 41L }
        assertEquals("the account's task must still be in its list when the phone sends it back", 70L, merged.listId)
        assertEquals("Office", merged.group)
        assertEquals(listOf(70L), liveTaskLists(SettingsStore.s.value.taskLists).map { it.id })
    }

    @Test fun negativeControl_withoutTheAccountsLists_theSameTaskLosesItsList() {
        val inOffice = task(41L, "Send the report", 200L).copy(listId = 70L, group = "Office")
        ItemStore.replaceAll(listOf(task(43L, "Only on the phone", 120L)))
        accountHolds(items = listOf(inOffice))                    // records only, as the merge read them before
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertNull(ItemStore.items.value.first { it.id == 41L }.listId)
    }

    @Test fun negativeControl_withoutTheAccountsRecords_thePhoneWouldReplayItsOlderVersion() {
        ItemStore.replaceAll(listOf(task(41L, "Phone, older", 100L)))
        accountHolds()                                           // what the merge did before: nothing read first
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals("Phone, older", ItemStore.items.value.single().title)
    }

    @Test fun whenTheAccountsRecordsCannotBeRead_theMergeDoesNotHappen() {
        ItemStore.replaceAll(listOf(task(41L, "Phone, older", 100L)))
        LoginGate.readAccount = { _, _ -> reads++; null }
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)
        assertEquals(LoginOutcome.CHECK_FAILED, LoginGate.pending.value?.outcome)
        assertNull(LoginGate.linkedUid(context))
        assertTrue("nothing was started, so no backup either", preSyncBackups().isEmpty())
        // The step itself refuses too, whoever calls it.
        assertEquals(LoginGate.Done.NOTHING, LoginGate.finish(context, asked, LoginChoice.BACKUP_AND_MERGE, null))
        assertNull(LoginGate.linkedUid(context))
        // With the network back the same phone is asked again and the merge goes through.
        accountHolds(items = listOf(task(41L, "Account, newer", 200L)))
        LoginGate.retry(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals("Account, newer", ItemStore.items.value.single().title)
    }

    @Test fun cancelWhileTheAccountsRecordsAreRead_changesNothing() {
        ItemStore.replaceAll(listOf(task(41L, "Phone, older", 100L)))
        val answer = kotlinx.coroutines.CompletableDeferred<AccountRecords?>()
        LoginGate.readAccount = { _, _ -> reads++; answer.await() }
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertTrue(LoginGate.busy.value)
        LoginGate.cancel(context)
        answer.complete(AccountRecords(items = listOf(RemoteDoc(gson.toJson(task(41L, "Account, newer", 200L)), SyncRepo.SYNC_SCHEMA))))
        assertNull(LoginGate.linkedUid(context))
        assertEquals("the account's records were not merged into a phone that stays unlinked", "Phone, older", ItemStore.items.value.single().title)
        assertTrue(preSyncBackups().isEmpty())
    }

    // ---------------------------------------------------------------- review fix 5: untracked spend through a merge

    @Test fun mergeBoth_keepsThePhonesUntrackedSpend_whenTheAccountsSettingsArrive() {
        ItemStore.upsert(oneTask())
        SettingsStore.update { it.copy(shopUntracked = mapOf("2026-10" to 120.0, "2026-11" to 450.25)) }
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)                               // the account has a settings document
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals(0L, SettingsStore.s.value.settingsUpdatedAt)
        val backup = backupFolder().listFiles()!!.first { it.name.startsWith("pre-cloud-sync-") }.readText()
        assertTrue("the pre-merge backup holds the phone's amounts", backup.contains("450.25") && backup.contains("2026-10"))

        // The first exchange: the account's settings arrive (its own November amount, no October).
        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L, shopUntracked = mapOf("2026-11" to 30.0), cloudSync = false))

        val s = SettingsStore.s.value
        assertEquals("October existed only on the phone and is kept; November keeps the account's amount",
            mapOf("2026-10" to 120.0, "2026-11" to 30.0), s.shopUntracked)
        assertTrue("the merged result is stamped newer than the account's, so it is sent back", s.settingsUpdatedAt > 5_000L)
        assertTrue("the Cloud sync switch stays this phone's own", s.cloudSync)
        assertFalse("the wait is over", LoginGate.awaitingAccountSettings(context, "uid-first"))
        // The pre-merge backup can bring the amounts back through the normal import (months the phone lacks).
        SettingsStore.update { it.copy(shopUntracked = emptyMap()) }
        Backup.mergeData(context, Backup.parseData(backup)!!)
        assertEquals(mapOf("2026-10" to 120.0, "2026-11" to 450.25), SettingsStore.s.value.shopUntracked)
    }

    @Test fun negativeControl_withoutAMerge_theAccountsSettingsReplaceTheSpend_asBefore() {
        SettingsStore.update { it.copy(shopUntracked = mapOf("2026-10" to 120.0)) }
        SettingsStore.applyRemote(SettingsStore.s.value.copy(settingsUpdatedAt = 0L))
        settingsArrive(AppSettings(settingsUpdatedAt = 5_000L, shopUntracked = mapOf("2026-11" to 30.0)))
        assertEquals(mapOf("2026-11" to 30.0), SettingsStore.s.value.shopUntracked)
        assertEquals(5_000L, SettingsStore.s.value.settingsUpdatedAt)
    }

    @Test fun dataBackups_carryTheUntrackedSpend_andOlderFilesLeaveItAlone() {
        SettingsStore.update { it.copy(shopUntracked = mapOf("2026-11" to 450.25)) }
        val file = Backup.exportDataJson()
        assertTrue(file.contains("450.25"))
        SettingsStore.update { it.copy(shopUntracked = mapOf("2026-11" to 30.0, "2026-12" to 5.0)) }
        Backup.mergeData(context, Backup.parseData(file)!!)
        assertEquals("merge-import: a month the phone has keeps the phone's amount", mapOf("2026-11" to 30.0, "2026-12" to 5.0), SettingsStore.s.value.shopUntracked)
        Backup.replaceData(context, Backup.parseData(file)!!)
        assertEquals("replace-import replaces it", mapOf("2026-11" to 450.25), SettingsStore.s.value.shopUntracked)
        val older = """{"kind":"remindly-data","items":[],"calls":[],"places":[]}"""
        Backup.replaceData(context, Backup.parseData(older)!!)
        assertEquals("a file from before 2.22 has no spend and changes none", mapOf("2026-11" to 450.25), SettingsStore.s.value.shopUntracked)
        assertTrue(Backup.healSpend(mapOf("2026-11" to Double.NaN, "" to 4.0, "2026-12" to -1.0)).isEmpty())
    }

    // ---------------------------------------------------------------- B, D: asking

    @Test fun caseB_asksAndPreselectsNothing_thenCopyInBacksUpAndLinks() {
        ItemStore.upsert(oneTask())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.ASK_COPY_OR_BLANK, asked.outcome)
        assertNull(preselectedChoice(asked.outcome))
        assertNull("asking links nothing", LoginGate.linkedUid(context))

        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)

        assertNull(LoginGate.pending.value)
        assertEquals("uid-new", LoginGate.linkedUid(context))
        assertEquals(1, ItemStore.items.value.size)
        val backups = File(context.getExternalFilesDir(null), "backups").listFiles()?.map { it.name } ?: emptyList()
        assertTrue("a backup is saved first: $backups", backups.any { it.startsWith("pre-cloud-sync-") })
    }

    @Test fun caseD_mergeIsPreselected_andTheAccountsSettingsWinTheFirstExchange() {
        ItemStore.upsert(oneTask())
        signIn("uid-first", "first.id@gmail.com")
        cloudIs(CloudArea.HAS_DATA)
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, asked.outcome)
        assertEquals(LoginChoice.BACKUP_AND_MERGE, preselectedChoice(asked.outcome))
        LoginGate.choose(context, asked, LoginChoice.BACKUP_AND_MERGE)
        assertEquals("uid-first", LoginGate.linkedUid(context))
        assertEquals(1, ItemStore.items.value.size)
        assertEquals(0L, SettingsStore.s.value.settingsUpdatedAt)
    }

    @Test fun cancel_switchesSyncOff_andChangesNothingElse() {
        ItemStore.upsert(oneTask())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        LoginGate.cancel(context)
        assertNull(LoginGate.pending.value)
        assertFalse(SettingsStore.s.value.cloudSync)
        assertNull(LoginGate.linkedUid(context))
        assertEquals(1, ItemStore.items.value.size)
        assertEquals("the Google sign-in itself stays (PIN recovery, calendar)", "uid-new", SyncAuth.current())
        assertTrue(SetAside.files(context).isEmpty())
    }

    @Test fun aChoiceThatIsNotOfferedForTheOutcome_doesNothing() {
        ItemStore.upsert(oneTask())
        signIn("uid-new", "new.id@gmail.com")
        cloudIs(CloudArea.UNKNOWN)
        SyncRepo.startIfEnabled(context)
        val failed = LoginGate.pending.value!!
        LoginGate.choose(context, failed, LoginChoice.BACKUP_AND_MERGE)      // G offers no data choice
        assertNull(LoginGate.linkedUid(context))
        assertEquals(1, ItemStore.items.value.size)
    }

    // ---------------------------------------------------------------- F: keep separate (set aside)

    @Test fun keepSeparate_setsEverythingAside_cancelsEveryAlarm_thenLinksTheNewId() {
        val item = oneTask(41L)
        val call = CallReminder(id = 42L, number = "911", name = "Ramesh", source = CallSource.MANUAL, repeatMode = "WEEKLY")
        ItemStore.upsert(item); CallStore.upsert(call)
        ShopStore.upsert(Shop(id = 43L, name = "Market"))
        CityStore.upsert(City(id = 44L, name = "Pune"))
        ProductStore.upsertProduct(Product(id = 45L, name = "Milk"))
        SettingsStore.update { it.copy(shopLists = listOf(ShopList(id = 46L, name = "Groceries")), taskLists = listOf(TaskList(id = 47L, name = "Home"))) }
        // What the app itself keeps beside the lists: names as icon keys, the list order, the default list.
        SettingsStore.update {
            it.copy(
                tasksGroups = listOf("Home", "Errands"), shopGroups = listOf("Groceries"), shopGroupOrder = listOf("Groceries"),
                groupIcons = mapOf("Groceries" to "\uD83D\uDED2", "Errands" to "\uD83C\uDFC3"),
                shopDefaultGroup = "Groceries", shopDefaultListId = 46L,
                shopUntracked = mapOf("2026-11" to 450.25)       // untracked spend entered at "Trip done"
            )
        }
        AlarmScheduler.ITEM_ALARM_TYPES.forEach { t -> AlarmScheduler.scheduleAt(context, System.currentTimeMillis() + 60_000L, t, item.id) }
        AlarmScheduler.CALL_ALARM_TYPES.forEach { t -> AlarmScheduler.scheduleAt(context, System.currentTimeMillis() + 60_000L, t, call.id) }
        AlarmScheduler.scheduleShoppingDay(context, 46L, System.currentTimeMillis() + 60_000L)
        val armed = AlarmScheduler.ITEM_ALARM_TYPES.map { AlarmScheduler.requestCode(item.id, it) } +
            AlarmScheduler.CALL_ALARM_TYPES.map { AlarmScheduler.requestCode(call.id, it) } +
            AlarmScheduler.requestCode(46L, AlarmScheduler.TYPE_SHOP_DAY)
        assertTrue("everything armed", codes().containsAll(armed))

        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        signIn("uid-second", "second.id@gmail.com")
        cloudIs(CloudArea.EMPTY)                                 // the second ID is a new account
        SyncRepo.startIfEnabled(context)
        val asked = LoginGate.pending.value!!
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, asked.outcome)
        assertEquals(LoginChoice.SET_ASIDE_THEN_LINK, preselectedChoice(asked.outcome))

        LoginGate.choose(context, asked, LoginChoice.SET_ASIDE_THEN_LINK)

        // 1. the first ID's data is gone from the phone, all of it
        assertFalse(LoginGate.deviceHasData())
        assertTrue(ItemStore.items.value.isEmpty() && CallStore.calls.value.isEmpty() && ShopStore.shops.value.isEmpty())
        assertTrue(CityStore.cities.value.isEmpty() && ProductStore.products.value.isEmpty())
        assertTrue(SettingsStore.s.value.shopLists.isEmpty() && SettingsStore.s.value.taskLists.isEmpty())
        // 2. no alarm of it is left behind
        assertTrue("set-aside must leave NO alarm of the removed records", codes().none { it in armed })
        // 3. one copy, named after the first ID, holding everything
        val copies = SetAside.files(context)
        assertEquals(1, copies.size)
        assertTrue(copies[0].name.startsWith("set-aside-first.id_gmail.com-"))
        val blob = SetAside.parse(copies[0].readText())!!
        assertEquals("first.id@gmail.com", blob.ownerEmail)
        assertEquals(listOf(41L), blob.items.map { it.id })
        assertEquals(listOf(42L), blob.calls.map { it.id })
        assertEquals(listOf(43L), blob.shops.map { it.id })
        assertEquals(listOf(44L), blob.cities.map { it.id })
        assertEquals(listOf(45L), blob.products.map { it.id })
        assertEquals(listOf(46L), blob.shopLists.map { it.id })
        assertEquals(listOf(47L), blob.taskLists.map { it.id })
        // 3b. nothing that names the first ID's lists is left in the settings the second ID will upload
        val left = SettingsStore.s.value
        assertTrue(left.groupIcons.isEmpty() && left.shopGroupOrder.isEmpty())
        assertEquals("", left.shopDefaultGroup)
        assertNull(left.shopDefaultListId)
        val uploaded = gson.toJson(Backup.settingsForSync(left))
        listOf("Groceries", "Home", "Errands").forEach { name ->
            assertFalse("'$name' belongs to the first ID and must not reach the second ID's settings", uploaded.contains(name))
        }
        assertEquals(mapOf("Groceries" to "\uD83D\uDED2", "Errands" to "\uD83C\uDFC3"), blob.groupIcons)
        assertEquals(46L, blob.shopDefaultListId)
        // 3c. the first ID's untracked spend went with it: in the copy, not on the phone, not in the upload
        assertTrue(left.shopUntracked.isEmpty())
        assertFalse(uploaded.contains("2026-11") || uploaded.contains("450.25"))
        assertEquals(mapOf("2026-11" to 450.25), blob.shopUntracked)
        // 4. the now-empty phone was checked again and belongs to the second ID (case A)
        assertNull(LoginGate.pending.value)
        assertEquals("uid-second", LoginGate.linkedUid(context))
        assertEquals("second.id@gmail.com", LoginGate.linkedEmail(context))
        assertTrue(LoginGate.notice.value!!.contains("set aside"))
    }

    @Test fun aSetAsideCopy_comesBackByMerging_andStaysUntilDeleted() {
        ItemStore.upsert(oneTask(41L))
        ShopStore.upsert(Shop(id = 43L, name = "Market"))
        val file = SetAside.write(context, LoginGate.snapshot("first.id@gmail.com"))!!
        SetAside.clearDevice(context)
        assertFalse(LoginGate.deviceHasData())
        ItemStore.upsert(oneTask(99L))                           // the second ID's own task

        val blob = SetAside.restore(context, file)

        assertNotNull(blob)
        assertEquals(setOf(41L, 99L), ItemStore.items.value.map { it.id }.toSet())   // merged, nothing removed
        assertEquals(listOf(43L), ShopStore.shops.value.map { it.id })
        assertTrue("restoring keeps the copy", file.exists())
        assertTrue(SetAside.delete(context, file))
        assertTrue(SetAside.files(context).isEmpty())
        // only set-aside copies in the set-aside folder can be deleted through this path
        val other = File(context.filesDir, "items.json")
        assertFalse(SetAside.delete(context, other))
        assertTrue(other.exists())
    }

    @Test fun negativeControl_clearingOnlyTheLists_wouldLeaveTheFirstIdsListNamesInTheUpload() {
        // What the set-aside did before the review fix: the lists were emptied, the names beside them stayed.
        val withNames = AppSettings(
            shopLists = listOf(ShopList(id = 46L, name = "Groceries")), shopGroups = listOf("Groceries"),
            shopGroupOrder = listOf("Groceries"), groupIcons = mapOf("Groceries" to "\uD83D\uDED2"),
            shopDefaultGroup = "Groceries", shopDefaultListId = 46L, shopUntracked = mapOf("2026-11" to 450.25)
        )
        val onlyLists = withNames.copy(tasksGroups = emptyList(), shopGroups = emptyList(), learnTopics = emptyList(), shopLists = emptyList(), taskLists = emptyList())
        assertTrue(gson.toJson(Backup.settingsForSync(onlyLists)).contains("Groceries"))
        assertFalse(gson.toJson(Backup.settingsForSync(withoutListNames(withNames))).contains("Groceries"))
        // Same control for the spend: clearing the list names alone leaves it, the full clear removes it.
        assertTrue(gson.toJson(Backup.settingsForSync(withoutListNames(withNames))).contains("450.25"))
        assertFalse(gson.toJson(Backup.settingsForSync(withoutAccountData(withNames))).contains("450.25"))
    }

    @Test fun restoringASetAsideCopy_bringsBackIconsAndTheDefaultList_withoutOverwritingThePhones() {
        SettingsStore.update {
            it.copy(
                shopLists = listOf(ShopList(id = 46L, name = "Groceries", icon = "\uD83D\uDED2", updatedAt = 5L)),
                tasksGroups = listOf("Errands"), groupIcons = mapOf("Errands" to "\uD83C\uDFC3", "Study" to "A"),
                shopDefaultListId = 46L, shopUntracked = mapOf("2026-10" to 120.0, "2026-11" to 450.25)
            )
        }
        ItemStore.upsert(oneTask(41L))
        val file = SetAside.write(context, LoginGate.snapshot("first.id@gmail.com"))!!
        SetAside.clearDevice(context)
        // the second ID picked its own icon and has its own spend for November
        SettingsStore.update { it.copy(groupIcons = mapOf("Study" to "B"), shopUntracked = mapOf("2026-11" to 30.0)) }

        assertNotNull(SetAside.restore(context, file))

        val s = SettingsStore.s.value
        assertEquals("\uD83C\uDFC3", s.groupIcons["Errands"])
        assertEquals("what the phone has now wins", "B", s.groupIcons["Study"])
        assertEquals(listOf(46L), liveLists(s.shopLists).map { it.id })
        assertEquals(46L, s.shopDefaultListId)
        assertEquals("Groceries", s.shopDefaultGroup)
        assertEquals("a month the phone lacks comes back; a month it has keeps the phone's amount",
            mapOf("2026-10" to 120.0, "2026-11" to 30.0), s.shopUntracked)
        assertNotNull(SetAside.restore(context, file))           // restoring twice must not add anything up
        assertEquals(mapOf("2026-10" to 120.0, "2026-11" to 30.0), SettingsStore.s.value.shopUntracked)
    }

    @Test fun aCopyWrittenBeforeTheListNameFieldsExisted_stillReads() {
        val old = """{"kind":"remindly-set-aside","version":1,"ownerEmail":"first.id@gmail.com","items":[],"shopLists":[]}"""
        val blob = SetAside.parse(old)!!
        assertTrue(blob.groupIcons.isEmpty() && blob.shopGroupOrder.isEmpty())
        assertEquals("", blob.shopDefaultGroup)
        assertNull(blob.shopDefaultListId)
        assertTrue(blob.shopUntracked.isEmpty())
    }

    // ---------------------------------------------------------------- review fixes 7, 8: calls around a set-aside

    private fun aCallBeingMarkedDone(): CallReminder {
        SettingsStore.update { it.copy(callsMoveDelaySec = 5, moveDelaySec = 5) }
        val call = CallReminder(id = 42L, number = "911", name = "Ramesh", source = CallSource.MANUAL)
        CallStore.upsert(call)
        CallEngine.startComplete(context, call)                  // ticked: moves to Done after the countdown
        assertTrue("the Done countdown is running", CallEngine.pendingDone.value.containsKey(42L))
        return call
    }

    private fun letTheCountdownsRunOut() =
        shadowOf(android.os.Looper.getMainLooper()).idleFor(30, java.util.concurrent.TimeUnit.SECONDS)

    @Test fun aCallStillCountingDownToDone_doesNotComeBackAfterKeepSeparate() {
        aCallBeingMarkedDone()
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        signIn("uid-second", "second.id@gmail.com")
        cloudIs(CloudArea.EMPTY)
        SyncRepo.startIfEnabled(context)
        LoginGate.choose(context, LoginGate.pending.value!!, LoginChoice.SET_ASIDE_THEN_LINK)
        assertEquals("uid-second", LoginGate.linkedUid(context))
        assertTrue(CallStore.calls.value.isEmpty())

        letTheCountdownsRunOut()

        assertTrue("the first ID's call must not be written back into the second ID's phone", CallStore.calls.value.isEmpty())
        assertFalse(CallEngine.pendingDone.value.containsKey(42L))
        assertEquals("it is in the copy, once", listOf(42L), SetAside.parse(SetAside.files(context).single().readText())!!.calls.map { it.id })
    }

    @Test fun negativeControl_clearingTheStoreAlone_letsTheCountdownWriteTheCallBack() {
        aCallBeingMarkedDone()
        CallStore.replaceAll(emptyList())                        // what the set-aside did before: no cancel
        letTheCountdownsRunOut()
        assertEquals(listOf(42L), CallStore.calls.value.map { it.id })
    }

    @Test fun restoringASetAsideCopy_armsItsCallAlarmsAgain() {
        val soon = System.currentTimeMillis() + 3_600_000L
        val recurring = CallReminder(id = 42L, number = "911", name = "Ramesh", source = CallSource.MANUAL, repeatMode = "WEEKLY", recurAt = soon)
        val snoozed = CallReminder(id = 48L, number = "912", source = CallSource.MANUAL, snoozedUntil = soon)
        val pastOnly = CallReminder(id = 49L, number = "913", source = CallSource.MANUAL, repeatMode = "WEEKLY", recurAt = System.currentTimeMillis() - 60_000L)
        CallStore.replaceAll(listOf(recurring, snoozed, pastOnly))
        AlarmScheduler.scheduleCallRecur(context, recurring)
        val recurCode = AlarmScheduler.requestCode(42L, AlarmScheduler.TYPE_CRECUR)
        val snoozeCode = AlarmScheduler.requestCode(48L, AlarmScheduler.TYPE_CSNOOZE)
        assertTrue(recurCode in codes())
        val file = SetAside.write(context, LoginGate.snapshot("first.id@gmail.com"))!!
        SetAside.clearDevice(context)
        assertFalse("the set-aside cancels it", recurCode in codes())

        assertNotNull(SetAside.restore(context, file))

        assertTrue("the recurring call rings again at its next occurrence", recurCode in codes())
        assertTrue("a running snooze is armed again", snoozeCode in codes())
        assertFalse("nothing in the past is armed", AlarmScheduler.requestCode(49L, AlarmScheduler.TYPE_CRECUR) in codes())
    }

    @Test fun aCopyThatCannotBeRead_isLeftAlone_andNothingIsRestored() {
        val folder = SetAside.dir(context).apply { mkdirs() }
        val bad = File(folder, "set-aside-first.id_gmail.com-20261201-090507.json").apply { writeText("{ not json") }
        assertNull(SetAside.restore(context, bad))
        assertTrue(bad.exists())
        assertFalse(LoginGate.deviceHasData())
    }

    // ---------------------------------------------------------------- kept until deleted

    @Test fun namedBackups_surviveTheDailyCleanUp_andCannotUseADailyName() {
        val dir = File(context.getExternalFilesDir(null), "backups").apply { mkdirs() }
        dir.listFiles()?.forEach { it.delete() }
        (1..9).forEach { File(dir, "remindly-data-2026110$it.json").writeText("{}") }
        assertTrue(Backup.writeNamedBackup(context, "set-aside-first.id_gmail.com-20261201-090507.json", "{}"))
        assertTrue(Backup.writeNamedBackup(context, "pre-cloud-sync-20261201-090507.json", "{}"))
        SettingsStore.update { it.copy(lastDataBackupAt = 0L) }
        Backup.autoBackupIfDue(context)                          // writes today's copy and prunes to the newest 7
        val names = dir.listFiles()!!.map { it.name }
        assertEquals(7, names.count { it.startsWith("remindly-data-") })
        assertTrue("set-aside-first.id_gmail.com-20261201-090507.json" in names)
        assertTrue("pre-cloud-sync-20261201-090507.json" in names)
        val refused = runCatching { Backup.writeNamedBackup(context, "remindly-data-keep.json", "{}") }
        assertTrue(refused.exceptionOrNull() is IllegalArgumentException)
    }
}
