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
 * Account switcher (design D4) against the real stores, the real (shadowed) AlarmManager and the real sync gate.
 * There is no Firebase or Google on the JVM, so the sign-in, the silent token and the cloud probe are the test
 * seams; real sign-ins with two Google IDs stay a device check (DEVICE-CHECKLIST section AS).
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [28])
class V224AccountSwitchTest {

    private lateinit var context: Context
    private lateinit var am: AlarmManager
    private var signInWorks = true
    private var silentWorks = true
    private val uids = mapOf("first.id@gmail.com" to "uid-first", "second.id@gmail.com" to "uid-second")

    private fun codes(): List<Int> = shadowOf(am).scheduledAlarms.map { shadowOf(it.operation).requestCode }
    private fun dueCode(id: Long) = AlarmScheduler.requestCode(id, AlarmScheduler.TYPE_DUE)
    private fun task(id: Long, title: String, inMs: Long = 3_600_000L) =
        Item(id = id, tab = Tab.TASKS, title = title, dueAt = System.currentTimeMillis() + inMs)
    private fun token(email: String) = "token:$email"
    private fun titles() = ItemStore.items.value.map { it.title }

    @Before fun setup() {
        context = ApplicationProvider.getApplicationContext()
        Stores.init(context)
        am = context.getSystemService(AlarmManager::class.java)
        SyncRepo.forgetProcessStateForTest()
        LoginGate.resetForTest(context)
        Accounts.resetForTest(context)
        SyncAuth.testUid = null; SyncAuth.testEmail = null
        signInWorks = true; silentWorks = true
        Accounts.firebaseSignIn = { _, idToken, done ->
            val email = idToken.removePrefix("token:")
            if (!signInWorks) done(null, null)
            else { val uid = uids[email] ?: "uid-" + email.substringBefore('@'); SyncAuth.testUid = uid; SyncAuth.testEmail = email; done(uid, email) }
        }
        Accounts.silentToken = { _, email, done -> done(if (silentWorks) token(email) else null) }
        Accounts.firebaseSignOut = { SyncAuth.testUid = null; SyncAuth.testEmail = null }
        Accounts.googleSignOut = { }
        // Every new Google ID is a new account with nothing in the cloud: the login check links it by itself (case A).
        LoginGate.probe = { _, _ -> CloudProbe(CloudArea.EMPTY) }
        // The phone as 2.22 left it: linked to the first ID, signed in, sync on, one task ringing in an hour.
        Accounts.init(context)
        Stores.reloadAll()
        ItemStore.replaceAll(emptyList()); CallStore.replaceAll(emptyList()); PlaceStore.replaceAll(emptyList())
        ShopStore.replaceAll(emptyList()); CityStore.replaceAll(emptyList()); ChainStore.replaceAll(emptyList())
        ProductStore.replaceAll(emptyList(), emptyList())
        SettingsStore.update { withoutAccountData(it).copy(cloudSync = true) }
        shadowOf(am).scheduledAlarms.clear()
        SetAside.dir(context).deleteRecursively()
        SyncAuth.testUid = "uid-first"; SyncAuth.testEmail = "first.id@gmail.com"
        LoginGate.link(context, "uid-first", "first.id@gmail.com")
        Accounts.rename(context, "uid-first", "Personal")
        val t = task(41, "Pay rent")
        ItemStore.upsert(t)
        AlarmScheduler.scheduleForItem(context, t)
    }

    @After fun tearDown() {
        SyncRepo.stop()
        SyncAuth.testUid = null; SyncAuth.testEmail = null
        LoginGate.resetForTest(context)
        Accounts.resetForTest(context)
        Stores.reloadAll()
    }

    private fun addSecond() = Accounts.onGoogleSignedIn(context, "second.id@gmail.com", token("second.id@gmail.com"))

    // ---------------------------------------------------------------- upgrade: nothing moves

    @Test fun aPhoneFromBeforeTheSwitcher_isOneAccount_andItsFilesStayWhereTheyWere() {
        val f = Accounts.state.value
        val a = f.accounts.single()
        assertEquals("uid-first", f.active)
        assertEquals("first.id@gmail.com", a.email)
        assertTrue(a.linked)
        assertEquals("", a.folder)
        assertEquals(context.filesDir.canonicalPath, Stores.dataDir.canonicalPath)
        assertTrue("items.json is still in the app's files folder", File(context.filesDir, "items.json").exists())
        assertTrue(File(context.filesDir, "accounts.json").exists())
        assertFalse("no account folder is made for the ID that was already there", File(context.filesDir, "accounts/uid-first").exists())
    }

    // ---------------------------------------------------------------- the end state, in the words of the request

    @Test fun afterSwitchingToWork_noAlarmOfPersonalIsScheduled() {
        assertTrue("negative control: before the switch Personal's alarm is armed", dueCode(41) in codes())

        addSecond()

        assertEquals("uid-second", Accounts.state.value.active)
        assertFalse("Personal's reminder must not ring while Work is active", dueCode(41) in codes())
        assertTrue("Work starts with nothing on screen", ItemStore.items.value.isEmpty())
        assertTrue("Personal's task is still on the phone, in Personal's folder",
            File(context.filesDir, "items.json").readText().contains("Pay rent"))
        assertEquals(File(context.filesDir, "accounts/uid-second").canonicalPath, Stores.dataDir.canonicalPath)
    }

    @Test fun afterSwitchingBack_everyAlarmOfPersonalIsScheduledAgain() {
        addSecond()
        val w = task(77, "Send the weekly status note")
        ItemStore.upsert(w); AlarmScheduler.scheduleForItem(context, w)
        assertTrue(dueCode(77) in codes())

        Accounts.switchTo(context, "uid-first")

        assertEquals("uid-first", Accounts.state.value.active)
        assertEquals(listOf("Pay rent"), titles())
        assertTrue("Personal's alarm is armed again", dueCode(41) in codes())
        assertFalse("and Work's is silent now", dueCode(77) in codes())
        assertEquals("first.id@gmail.com", SyncAuth.testEmail)
        // …and Work's task waits in Work's folder.
        Accounts.switchTo(context, "uid-second")
        assertEquals(listOf("Send the weekly status note"), titles())
        assertTrue(dueCode(77) in codes())
        assertFalse(dueCode(41) in codes())
    }

    @Test fun callReminders_followTheActiveAccountToo() {
        val call = CallReminder(id = 42, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL,
            recurAt = System.currentTimeMillis() + 3_600_000L, repeatMode = "WEEKLY", repeatDays = listOf(1))
        CallStore.upsert(call)
        AlarmScheduler.scheduleCallRecur(context, call)
        val recur = AlarmScheduler.requestCode(42, AlarmScheduler.TYPE_CRECUR)
        assertTrue(recur in codes())
        addSecond()
        assertFalse("a paused account's call reminder stays silent", recur in codes())
        Accounts.switchTo(context, "uid-first")
        assertTrue("and rings again after switching back", recur in codes())
    }

    // ---------------------------------------------------------------- two IDs never mix

    @Test fun aNewId_isCheckedAndLinkedToItsOwnFolder_neverToPersonalsData() {
        addSecond()
        val work = findAccount(Accounts.state.value, "uid-second")!!
        assertTrue("the login check ran for the new ID and linked its empty folder", work.linked)
        assertEquals("uid-second", LoginGate.linkedUid(context))
        assertNull("no question is open: the new folder is empty", LoginGate.pending.value)
        assertTrue("Personal is still saved, still linked to the first ID", findAccount(Accounts.state.value, "uid-first")!!.linked)
        Accounts.switchTo(context, "uid-first")
        assertEquals("the link follows the switch", "uid-first", LoginGate.linkedUid(context))
    }

    @Test fun whileTheSwitchIsUnderWay_nothingOfPersonalCanBeUploadedToWork() {
        // The moment Firebase is already the second ID but the stores still hold Personal's data:
        // the upload gate must refuse, because the data on screen is linked to the first ID.
        Accounts.firebaseSignIn = { _, _, done ->
            SyncAuth.testUid = "uid-second"; SyncAuth.testEmail = "second.id@gmail.com"
            assertEquals("uid-first", LoginGate.linkedUid(context))
            assertFalse("Personal's records may not go to the second ID", LoginGate.allows(context, "uid-second"))
            assertFalse("sync is paused before the sign-in", SyncRepo.isRunning)
            assertEquals(listOf("Pay rent"), titles())
            done("uid-second", "second.id@gmail.com")
        }
        addSecond()
        assertEquals("uid-second", Accounts.state.value.active)
    }

    @Test fun aNewAccount_startsWithThisPhonesPreferences_andNoLists() {
        SettingsStore.update { it.copy(moveDelaySec = 3, tasksGroups = listOf("Home", "Office")) }
        addSecond()
        assertEquals("the phone's own preferences come along", 3, SettingsStore.s.value.moveDelaySec)
        assertTrue("Personal's groups do not", SettingsStore.s.value.tasksGroups.isEmpty())
        assertTrue("sync is on for the added ID", SettingsStore.s.value.cloudSync)
    }

    // ---------------------------------------------------------------- all or nothing

    @Test fun ifTheSignInFails_nothingChanges() {
        signInWorks = false
        addSecond()
        assertEquals("uid-first", Accounts.state.value.active)
        assertEquals(1, Accounts.state.value.accounts.size)
        assertEquals(listOf("Pay rent"), titles())
        assertTrue("Personal's alarm was never touched", dueCode(41) in codes())
        assertTrue(Accounts.notice.value!!.contains("Nothing was changed"))
        assertFalse(Accounts.busy.value)
        assertFalse(File(context.filesDir, "accounts/uid-second").exists())
    }

    @Test fun ifTheAccountListCannotBeSaved_thePhoneStaysOnPersonal_withItsAlarmsArmed() {
        // accounts.json cannot be replaced: a folder with something in it sits where the file should go.
        val file = File(context.filesDir, "accounts.json")
        val before = Accounts.state.value
        file.delete(); file.mkdirs(); File(file, "blocker").writeText("x")
        try {
            addSecond()
            assertEquals("still on Personal", before.active, Accounts.state.value.active)
            assertEquals(listOf("Pay rent"), titles())
            assertTrue("its alarm is armed again after the stopped switch", dueCode(41) in codes())
            assertTrue(Accounts.notice.value!!.contains("still on Personal"))
        } finally { file.deleteRecursively() }
    }

    @Test fun aSwitchGoogleRefusesSilently_asksForItsChooser_andChangesNothing() {
        addSecond()
        silentWorks = false
        Accounts.switchTo(context, "uid-first")
        assertEquals("second.id is still active", "uid-second", Accounts.state.value.active)
        assertEquals("the screen is asked to open Google's chooser for that ID", "first.id@gmail.com", Accounts.needsChooser.value)
        // The chooser returns the ID: the switch completes.
        Accounts.needsChooser.value = null
        Accounts.onGoogleSignedIn(context, "first.id@gmail.com", token("first.id@gmail.com"))
        assertEquals("uid-first", Accounts.state.value.active)
        assertTrue(dueCode(41) in codes())
    }

    // ---------------------------------------------------------------- the cap

    @Test fun aSixthGoogleId_isRefused_andNothingChanges() {
        for (i in 2..5) Accounts.onGoogleSignedIn(context, "id$i@gmail.com", token("id$i@gmail.com"))
        assertEquals(5, Accounts.state.value.accounts.size)
        val active = Accounts.state.value.active
        Accounts.onGoogleSignedIn(context, "id6@gmail.com", token("id6@gmail.com"))
        assertEquals(5, Accounts.state.value.accounts.size)
        assertEquals(active, Accounts.state.value.active)
        assertTrue(Accounts.notice.value!!.contains("5 of 5"))
        assertEquals("Firebase was never signed in as the refused ID", "uid-id5", SyncAuth.testUid)
    }

    // ---------------------------------------------------------------- sign out, sign in again

    @Test fun signOutOfPersonal_keepsItsDataInItsFolder_offTheScreen_andSilent() {
        assertTrue(Accounts.signOutActive(context))
        val f = Accounts.state.value
        assertEquals("the phone shows 'no account'", "", f.active)
        assertNotNull("Personal stays saved", findAccount(f, "uid-first"))
        assertTrue(ItemStore.items.value.isEmpty())
        assertFalse("its reminder is silent", dueCode(41) in codes())
        assertTrue(File(context.filesDir, "items.json").readText().contains("Pay rent"))
        assertNull(SyncAuth.testUid)
        assertNull("the empty 'no account' data is linked to nobody", LoginGate.linkedUid(context))

        // Signing in as the same ID again is a switch back, with no question.
        Accounts.onGoogleSignedIn(context, "first.id@gmail.com", token("first.id@gmail.com"))
        assertEquals("uid-first", Accounts.state.value.active)
        assertEquals(listOf("Pay rent"), titles())
        assertTrue(dueCode(41) in codes())
        assertNull(LoginGate.pending.value)
    }

    // ---------------------------------------------------------------- remove from this phone

    @Test fun removeAPausedAccount_keepsABackup_thenDeletesItsFolder() {
        addSecond()
        ItemStore.upsert(task(77, "Send the weekly status note"))
        Accounts.switchTo(context, "uid-first")
        val folder = File(context.filesDir, "accounts/uid-second")
        assertTrue(File(folder, "items.json").readText().contains("weekly status"))

        assertNull(Accounts.remove(context, "uid-second"))

        assertNull(findAccount(Accounts.state.value, "uid-second"))
        assertFalse(folder.exists())
        val copy = SetAside.files(context).single()
        assertTrue("the backup holds the removed account's task", copy.readText().contains("Send the weekly status note"))
        assertEquals("Personal is untouched", listOf("Pay rent"), titles())
    }

    @Test fun theActiveAccount_cannotBeRemoved() {
        val problem = Accounts.remove(context, "uid-first")
        assertTrue(problem!!.contains("Switch to another account first"))
        assertEquals(1, Accounts.state.value.accounts.size)
        assertEquals(listOf("Pay rent"), titles())
    }

    // ---------------------------------------------------------------- Missed while away

    @Test fun switchingBack_summarisesWhatCameDueWhileAway() {
        ItemStore.upsert(task(50, "Call the bank", inMs = 60_000L))
        addSecond()
        // A minute and more passes while Work is active.
        val f = Accounts.state.value
        AccountStore.save(context, f.copy(accounts = f.accounts.map { if (it.uid == "uid-first") it.copy(pausedAt = System.currentTimeMillis() - 600_000L) else it }))
        File(context.filesDir, "items.json").writeText(gson.toJson(listOf(
            Item(id = 41, tab = Tab.TASKS, title = "Pay rent", dueAt = System.currentTimeMillis() + 3_600_000L),
            Item(id = 50, tab = Tab.TASKS, title = "Call the bank", dueAt = System.currentTimeMillis() - 60_000L)
        )))
        Accounts.switchTo(context, "uid-first")
        val m = Accounts.missed.value
        assertNotNull(m)
        assertEquals("Personal", m!!.account)
        assertEquals(listOf("Call the bank"), m.titles)
    }

    @Test fun switchingBack_catchesUpLikeAnAppStart_aDailyRepeatRollsToToday() {
        addSecond()
        // Three days pass while Work is active: Personal's daily task was last due three days ago.
        val threeDaysAgo = System.currentTimeMillis() - 3 * 86_400_000L
        val f = Accounts.state.value
        AccountStore.save(context, f.copy(accounts = f.accounts.map { if (it.uid == "uid-first") it.copy(pausedAt = threeDaysAgo - 60_000L) else it }))
        File(context.filesDir, "items.json").writeText(gson.toJson(listOf(
            Item(id = 60, tab = Tab.TASKS, title = "Take the tablets", dueAt = threeDaysAgo, repeatMode = "DAILY")
        )))

        Accounts.switchTo(context, "uid-first")

        val rolled = ItemStore.get(60)!!
        val midnight = java.util.Calendar.getInstance().apply {
            set(java.util.Calendar.HOUR_OF_DAY, 0); set(java.util.Calendar.MINUTE, 0); set(java.util.Calendar.SECOND, 0); set(java.util.Calendar.MILLISECOND, 0)
        }.timeInMillis
        assertTrue("the repeat is on today or later again, as after an app start", rolled.dueAt!! >= midnight)
        assertTrue("the days it was missed are kept on the item", rolled.missedAt.isNotEmpty())
        assertEquals("and the summary still names it, because it is taken before the roll", listOf("Take the tablets"), Accounts.missed.value!!.titles)
    }

    @Test fun aFirstSwitchToANewAccount_hasNothingToSummarise() {
        addSecond()
        assertNull(Accounts.missed.value)
        assertTrue(Accounts.notice.value!!.startsWith("Now on "))
    }

    // ---------------------------------------------------------------- do not ask again

    @Test fun doNotAskAgain_isRemembered() {
        assertTrue(Accounts.state.value.confirmSwitch)
        Accounts.stopConfirming(context)
        assertFalse(Accounts.state.value.confirmSwitch)
        AccountStore.load(context)
        assertFalse("after a restart too", Accounts.state.value.confirmSwitch)
    }

    // ---------------------------------------------------------------- a damaged accounts.json

    @Test fun aDamagedAccountsFile_isKeptAside_andThePhoneKeepsShowingItsLinkedData() {
        File(context.filesDir, "accounts.json").writeText("{ not json")
        AccountStore.load(context)
        assertEquals("uid-first", Accounts.state.value.active)
        assertEquals("", activeFolder(Accounts.state.value))
        assertTrue(context.filesDir.listFiles()!!.any { it.name.startsWith("accounts.json.broken-") })
        Stores.reloadAll()
        assertEquals(listOf("Pay rent"), titles())
    }
}
