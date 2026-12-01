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

    private fun cloudIs(area: CloudArea, settingsDoc: Boolean = area == CloudArea.HAS_DATA) {
        LoginGate.probe = { _, _ -> probes++; CloudProbe(area, settingsDoc) }
    }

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
        SyncRepo.stop()
        LoginGate.resetForTest(context)
        SyncAuth.testUid = null
        SyncAuth.testEmail = null
        probes = 0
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
