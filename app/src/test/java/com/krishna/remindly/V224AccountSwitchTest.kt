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
        // …and what an account holds in the cloud when it is read after a pause: nothing, unless a test says otherwise.
        LoginGate.readAccount = { _, _ -> AccountRecords() }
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
        CallEngine.fenceOverride = null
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

    // ---------------------------------------------------------------- back from a pause: the cloud first

    /**
     * Review finding (PR #37, P1): while Personal was paused, another device changed its task. Switching back sent
     * the phone's stale copy first and undid that change. Now the account's records are read and merged first.
     */
    @Test fun switchingBack_readsTheCloudFirst_soAChangeMadeOnAnotherDeviceIsNotUndone() {
        addSecond()
        assertTrue("a paused linked account is marked: read the cloud before sending", findAccount(Accounts.state.value, "uid-first")!!.needsCloudRead)
        // On the PC, "Pay rent" was ticked off while this phone was on Work.
        val paidElsewhere = Item(id = 41, tab = Tab.TASKS, title = "Pay rent", done = true, doneAt = System.currentTimeMillis(),
            dueAt = System.currentTimeMillis() + 3_600_000L, updatedAt = System.currentTimeMillis() + 60_000L)
        val cloud = kotlinx.coroutines.CompletableDeferred<AccountRecords?>()
        LoginGate.readAccount = { _, uid -> if (uid == "uid-first") cloud.await() else AccountRecords() }

        val startsBefore = SyncRepo.gatesPassed

        Accounts.switchTo(context, "uid-first")

        assertEquals("uid-first", Accounts.state.value.active)
        assertEquals("sync is held at the gate while the cloud is still being read: nothing is attached or sent", startsBefore, SyncRepo.gatesPassed)
        assertFalse("the phone still shows its old copy", ItemStore.get(41)!!.done)

        cloud.complete(AccountRecords(items = listOf(RemoteDoc(gson.toJson(paidElsewhere), SyncRepo.SYNC_SCHEMA))))

        assertTrue("the change from the other device is on the phone before anything is sent", ItemStore.get(41)!!.done)
        assertFalse(findAccount(Accounts.state.value, "uid-first")!!.needsCloudRead)
        assertEquals("and only now sync may start", startsBefore + 1, SyncRepo.gatesPassed)
    }

    /** Personal's files as they lie on the phone while Work is active: one daily task, ticked two hours ago, due back today. */
    private fun personalHasADoneDailyTaskDueBack(): Item {
        val now = System.currentTimeMillis()
        val daily = Item(id = 61, tab = Tab.TASKS, title = "Water the plants", repeatMode = "DAILY", dueAt = now - 3_600_000L,
            done = true, doneAt = now - 7_200_000L, updatedAt = now - 7_200_000L)
        File(context.filesDir, "items.json").writeText(gson.toJson(listOf(daily)))
        return daily
    }

    /**
     * Review round 6 (PR #37): the catch-up after a switch back (a repeat rolls forward, a task due back returns)
     * ran before the cloud was read and stamped the phone's old copy "changed now", so a change another device
     * had made to that record while the account was paused lost the merge.
     */
    @Test fun switchingBack_mergesTheCloudBeforeTheCatchUpTouchesARecord() {
        addSecond()
        val daily = personalHasADoneDailyTaskDueBack()
        // Half an hour ago, on the PC, the task was renamed.
        val renamed = daily.copy(title = "Water the plants and the balcony", updatedAt = System.currentTimeMillis() - 1_800_000L)
        LoginGate.readAccount = { _, uid ->
            if (uid == "uid-first") AccountRecords(items = listOf(RemoteDoc(gson.toJson(renamed), SyncRepo.SYNC_SCHEMA))) else AccountRecords()
        }

        Accounts.switchTo(context, "uid-first")

        val onPhone = ItemStore.get(61)!!
        assertEquals("the change from the other device was merged, not beaten by the catch-up", "Water the plants and the balcony", onPhone.title)
        assertFalse("and the catch-up then ran on the merged record: the task is back in Active", onPhone.done)
    }

    @Test fun switchingBack_whileTheCloudCannotBeRead_stillCatchesUp_soRemindersGoOnWorking() {
        addSecond()
        personalHasADoneDailyTaskDueBack()
        LoginGate.readAccount = { _, uid -> if (uid == "uid-first") null else AccountRecords() }
        val startsBefore = SyncRepo.gatesPassed

        Accounts.switchTo(context, "uid-first")

        assertFalse("the task due back returned although the cloud could not be read", ItemStore.get(61)!!.done)
        assertEquals("and still nothing is sent", startsBefore, SyncRepo.gatesPassed)
    }

    @Test fun switchingBack_toAnAccountThatDoesNotSync_catchesUpAtOnce() {
        addSecond()
        personalHasADoneDailyTaskDueBack()
        File(context.filesDir, "settings.json").writeText(gson.toJson(SettingsStore.s.value.copy(cloudSync = false)))   // Personal: sync off
        var reads = 0
        LoginGate.readAccount = { _, uid -> if (uid == "uid-first") { reads++; AccountRecords() } else AccountRecords() }

        Accounts.switchTo(context, "uid-first")

        assertEquals("negative control: no cloud read is made for an account that does not sync", 0, reads)
        assertFalse("so its catch-up does not wait for one", ItemStore.get(61)!!.done)
    }

    @Test fun switchingBack_whileTheCloudCannotBeRead_sendsNothing() {
        addSecond()
        LoginGate.readAccount = { _, uid -> if (uid == "uid-first") null else AccountRecords() }
        val startsBefore = SyncRepo.gatesPassed
        Accounts.switchTo(context, "uid-first")
        assertEquals("the switch itself happened: the phone shows Personal", listOf("Pay rent"), titles())
        assertTrue("its reminders ring", dueCode(41) in codes())
        assertEquals("but sync stays held at the gate until the account's records have been read", startsBefore, SyncRepo.gatesPassed)
        assertTrue(findAccount(Accounts.state.value, "uid-first")!!.needsCloudRead)
        // Asking again (app start, the Cloud sync switch) does not get past the gate either.
        SyncRepo.startIfEnabled(context)
        assertEquals(startsBefore, SyncRepo.gatesPassed)
    }

    /**
     * Review round 3 (PR #37): Personal's cloud read was still waiting when the phone went to Work and came back.
     * The second visit started no read of its own, the first read's answer was thrown away, and sync stayed off.
     * Work has cloud sync switched off here: with sync on, Work's own read happened to clear the marker and hid the fault.
     */
    @Test fun leavingAndComingBackWhileTheCloudReadIsStillWaiting_startsAReadForTheNewStay() {
        addSecond()
        SettingsStore.update { it.copy(cloudSync = false) }      // Work: this phone does not sync it
        val paidElsewhere = Item(id = 41, tab = Tab.TASKS, title = "Pay rent", done = true, doneAt = System.currentTimeMillis(),
            dueAt = System.currentTimeMillis() + 3_600_000L, updatedAt = System.currentTimeMillis() + 60_000L)
        val slow = kotlinx.coroutines.CompletableDeferred<AccountRecords?>()
        var readsOfFirst = 0
        LoginGate.readAccount = { _, uid ->
            when {
                uid != "uid-first" -> AccountRecords()
                ++readsOfFirst == 1 -> slow.await()                                                    // the first read hangs…
                else -> AccountRecords(items = listOf(RemoteDoc(gson.toJson(paidElsewhere), SyncRepo.SYNC_SCHEMA)))
            }
        }
        Accounts.switchTo(context, "uid-first")            // read 1 for Personal starts and waits
        Accounts.switchTo(context, "uid-second")           // …the phone goes to Work…
        val startsBefore = SyncRepo.gatesPassed
        Accounts.switchTo(context, "uid-first")            // …and comes back before read 1 has answered

        assertEquals("the new stay made its own read", 2, readsOfFirst)
        assertTrue("and its answer was merged", ItemStore.get(41)!!.done)
        assertFalse(findAccount(Accounts.state.value, "uid-first")!!.needsCloudRead)
        assertEquals("so sync started for Personal", startsBefore + 1, SyncRepo.gatesPassed)

        slow.complete(AccountRecords())                    // the old read answers at last: nothing changes
        assertTrue(ItemStore.get(41)!!.done)
        assertEquals(startsBefore + 1, SyncRepo.gatesPassed)
    }

    @Test fun anAccountThatWasNeverPaused_startsSyncAsBefore() {
        // Negative control for the two tests above: the gate is only for an account that comes back from a pause.
        assertFalse(findAccount(Accounts.state.value, "uid-first")!!.needsCloudRead)
        val startsBefore = SyncRepo.gatesPassed
        SyncRepo.startIfEnabled(context)
        assertEquals(startsBefore + 1, SyncRepo.gatesPassed)
    }

    // ---------------------------------------------------------------- background work across a switch

    /**
     * Review finding (PR #37, P1): the call-log scan looks contacts up on its own thread and then saves the call
     * reminder it started with. If the account was switched meanwhile, Personal's reminder landed in Work's folder.
     */
    @Test fun aBackgroundChangeThatBeganForPersonal_isNotSavedIntoWork() {
        val call = CallReminder(id = 42, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL)
        CallStore.upsert(call)
        val started = java.util.concurrent.CountDownLatch(1)
        val switched = java.util.concurrent.CountDownLatch(1)
        val worker = Thread {
            Accounts.bindThread()                       // the scan starts while Personal is active…
            try {
                started.countDown()
                switched.await()                        // …is still looking a contact up when the account changes…
                CallStore.upsert(call.copy(firstName = "Asha", lastName = "Rao"))    // …and then saves what it began with
            } finally { Accounts.unbindThread() }
        }
        worker.start(); started.await()

        addSecond()
        switched.countDown(); worker.join()

        assertTrue("Work has no call reminder of Personal", CallStore.calls.value.isEmpty())
        assertFalse(File(context.filesDir, "accounts/uid-second/calls.json").let { it.exists() && it.readText().contains("98300") })
        Accounts.switchTo(context, "uid-first")
        assertNull("and Personal's own reminder was not changed by the late write", CallStore.get(42)!!.firstName)
    }

    @Test fun aBackgroundChange_withNoSwitchInBetween_isSaved() {
        // Negative control: the guard only drops writes that crossed a switch.
        val call = CallReminder(id = 42, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL)
        CallStore.upsert(call)
        val worker = Thread {
            Accounts.bindThread()
            try { CallStore.upsert(call.copy(firstName = "Asha")) } finally { Accounts.unbindThread() }
        }
        worker.start(); worker.join()
        assertEquals("Asha", CallStore.get(42)!!.firstName)
    }

    // ---------------------------------------------------------------- an animation does not cross the switch

    /**
     * Review round 4 (PR #37): "Undo" on a done card (and a tick with the delay off) animates for about 0.4 s and
     * then writes the record it started with. A switch that finished inside that animation let the previous
     * account's record be written into the new account's folder.
     */
    @Test fun anUndoStillAnimatingWhenTheAccountChanges_writesNothingIntoTheOtherAccount() {
        val call = CallReminder(id = 42, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL, done = true, doneAt = System.currentTimeMillis())
        CallStore.upsert(call)
        val rent = ItemStore.get(41)!!.copy(done = true, doneAt = System.currentTimeMillis())
        ItemStore.upsert(rent)
        val looper = shadowOf(android.os.Looper.getMainLooper())
        CallEngine.startRevive(context, call)                  // "Undo" on a done call reminder…
        Engine.startRevive(context, rent)                      // …and on a done task
        looper.idle()
        assertTrue("negative control: both cards are animating", Fx.reviving.value.containsAll(listOf(41L, 42L)))

        addSecond()                                            // the phone goes to Work before the animations end
        looper.idleFor(java.time.Duration.ofSeconds(5))

        assertTrue("Work has no call reminder of Personal", CallStore.calls.value.isEmpty())
        assertTrue("and no task of Personal", ItemStore.items.value.none { it.id == 41L })
        val work = File(context.filesDir, "accounts/uid-second")
        assertFalse(File(work, "calls.json").let { it.exists() && it.readText().contains("98300") })
        assertFalse(File(work, "items.json").readText().contains("Pay rent"))
        assertTrue("no card keeps animating on the next account", Fx.reviving.value.isEmpty() && Fx.justRevived.value.isEmpty())
    }

    @Test fun anUndo_withNoSwitchInBetween_isSaved() {
        // Negative control: the animation itself still ends in the write.
        val call = CallReminder(id = 42, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL, done = true, doneAt = System.currentTimeMillis())
        CallStore.upsert(call)
        CallEngine.startRevive(context, call)
        shadowOf(android.os.Looper.getMainLooper()).idleFor(java.time.Duration.ofSeconds(5))
        assertFalse(CallStore.get(42)!!.done)
    }

    // ---------------------------------------------------------------- start-up session recovery and a switch

    /** The phone as a start-up finds it: both IDs saved, Personal active, Firebase signed in as some other ID. */
    private fun startUpWithAnotherIdsSession() {
        addSecond()
        Accounts.switchTo(context, "uid-first")
        SyncAuth.testUid = "uid-stranger"; SyncAuth.testEmail = "stranger@gmail.com"
    }

    /**
     * Review round 4 (PR #37): start-up asks Google for the active account's session. If the user switched before
     * Google answered, the answer signed Firebase back in as the earlier account under the new account's data.
     */
    @Test fun aStartUpSessionThatArrivesAfterASwitch_isLeftUnused() {
        startUpWithAnotherIdsSession()
        var late: ((String?) -> Unit)? = null
        val working = Accounts.silentToken
        Accounts.silentToken = { _, _, done -> late = done }           // Google takes its time…
        Accounts.ensureSession(context)
        assertNotNull("negative control: start-up did ask Google for Personal's session", late)
        Accounts.silentToken = working

        Accounts.switchTo(context, "uid-second")                       // …and the user switches to Work meanwhile
        assertEquals("uid-second", SyncAuth.current())

        late!!(token("first.id@gmail.com"))                            // now Google answers, for Personal
        assertEquals("Work stays signed in", "uid-second", SyncAuth.current())
        assertEquals("uid-second", Accounts.state.value.active)
    }

    @Test fun aStartUpSessionRefusalThatArrivesAfterASwitch_doesNotSignTheNewAccountOut() {
        startUpWithAnotherIdsSession()
        var late: ((String?) -> Unit)? = null
        val working = Accounts.silentToken
        Accounts.silentToken = { _, _, done -> late = done }
        Accounts.ensureSession(context)
        Accounts.silentToken = working
        Accounts.switchTo(context, "uid-second")

        late!!(null)                                                   // Google refuses Personal's silent sign-in, late
        assertEquals("Work stays signed in", "uid-second", SyncAuth.current())
    }

    @Test fun aStartUpSignInThatFinishesAfterASwitch_putsTheActiveAccountsSessionBack() {
        startUpWithAnotherIdsSession()
        var lateSignIn: (() -> Unit)? = null
        val working = Accounts.firebaseSignIn
        Accounts.firebaseSignIn = { c, t, done ->
            if (lateSignIn == null && t == token("first.id@gmail.com")) lateSignIn = { working(c, t, done) } else working(c, t, done)
        }
        Accounts.ensureSession(context)                                // the sign-in for Personal is on its way…
        assertNotNull(lateSignIn)
        Accounts.switchTo(context, "uid-second")                       // …the user switches to Work…
        assertEquals("uid-second", SyncAuth.current())

        lateSignIn!!()                                                 // …and only now Firebase finishes signing Personal in
        assertEquals("Work's session is put back", "uid-second", SyncAuth.current())
        assertEquals("uid-second", Accounts.state.value.active)
    }

    /**
     * Review round 5 (PR #37): choosing the ACTIVE ID again in Google's chooser renews its session without holding
     * the switcher. A switch or a sign-out could run before Firebase answered; the late answer then signed the
     * earlier ID in over the new account's data and restarted sync and sharing there.
     */
    @Test fun renewingTheActiveIdsSession_holdsTheSwitcherUntilFirebaseHasAnswered() {
        addSecond()
        Accounts.switchTo(context, "uid-first")                        // both IDs saved, Personal active
        var late: (() -> Unit)? = null
        val working = Accounts.firebaseSignIn
        Accounts.firebaseSignIn = { c, t, done ->
            if (late == null && t == token("first.id@gmail.com")) late = { working(c, t, done) } else working(c, t, done)
        }
        Accounts.onGoogleSignedIn(context, "first.id@gmail.com", token("first.id@gmail.com"))   // the active ID, chosen again
        assertNotNull("negative control: the renewal is on its way", late)

        Accounts.switchTo(context, "uid-second")                       // a switch asked for before Firebase has answered…
        assertEquals("…waits: the phone stays on Personal", "uid-first", Accounts.state.value.active)
        assertFalse("and so does a sign-out", Accounts.signOutActive(context))
        assertEquals("uid-first", Accounts.state.value.active)

        late!!()                                                       // Firebase answers
        assertEquals("uid-first", SyncAuth.current())
        assertFalse("the switcher is free again", Accounts.busy.value)
        Accounts.switchTo(context, "uid-second")
        assertEquals("uid-second", Accounts.state.value.active)
        assertEquals("uid-second", SyncAuth.current())
    }

    /** Start-up as the security review describes it: Firebase holds no session, Google still remembers Personal. */
    private fun startUpWithGooglesOwnSession(): () -> Unit {
        SyncAuth.testUid = null; SyncAuth.testEmail = null; SyncAuth.uid.value = null
        Accounts.googleLastEmail = { "first.id@gmail.com" }
        Accounts.googleLastToken = { token("first.id@gmail.com") }
        var late: (() -> Unit)? = null
        val working = Accounts.firebaseSignIn
        Accounts.firebaseSignIn = { c, t, done -> if (late == null) late = { working(c, t, done) } else working(c, t, done) }
        Accounts.ensureSession(context)                                // the exchange for Personal is on its way…
        assertNotNull("negative control: start-up did start the exchange", late)
        return late!!
    }

    /**
     * Security review (PR #37): when Google still remembers the active ID, start-up exchanged its token and used
     * the answer whatever had happened meanwhile. A sign-out before the answer was undone by it.
     */
    @Test fun aStartUpExchangeThatFinishesAfterASignOut_doesNotSignBackIn() {
        val late = startUpWithGooglesOwnSession()
        assertTrue(Accounts.signOutActive(context))                    // …and the user signs out before Firebase has answered
        late()
        assertNull("signed out stays signed out", SyncAuth.current())
        assertNull(SyncAuth.uid.value)
        assertEquals("", Accounts.state.value.active)
    }

    @Test fun aStartUpExchangeThatFinishesAfterASwitch_putsTheActiveAccountsSessionBack() {
        addSecond()
        Accounts.switchTo(context, "uid-first")
        val late = startUpWithGooglesOwnSession()
        Accounts.switchTo(context, "uid-second")                       // …and the user switches to Work
        assertEquals("uid-second", SyncAuth.current())
        late()                                                         // Firebase now finishes signing Personal in
        assertEquals("Work's session is put back", "uid-second", SyncAuth.current())
        assertEquals("uid-second", SyncAuth.uid.value)
    }

    @Test fun aStartUpExchange_withNothingInBetween_signsTheActiveAccountIn() {
        // Negative control for the two tests above.
        val late = startUpWithGooglesOwnSession()
        late()
        assertEquals("uid-first", SyncAuth.current())
        assertEquals("uid-first", SyncAuth.uid.value)
    }

    @Test fun onAPhoneWithNoAccount_aStartUpExchangeOvertakenByASignIn_doesNotReplaceIt() {
        assertTrue(Accounts.signOutActive(context))                    // the phone shows "This phone · No account"
        Accounts.googleLastToken = { token("first.id@gmail.com") }     // Google still holds a token for the ID that was signed out of
        var late: (() -> Unit)? = null
        val working = Accounts.firebaseSignIn
        Accounts.firebaseSignIn = { c, t, done -> if (late == null) late = { working(c, t, done) } else working(c, t, done) }
        Accounts.ensureSession(context)                                // start-up exchanges it…
        assertNotNull(late)
        addSecond()                                                    // …while the user signs in with another ID in Google's chooser
        assertEquals("uid-second", SyncAuth.current())
        late!!()                                                       // the start-up exchange finishes last
        assertTrue("no session of the earlier ID is left standing", SyncAuth.current() != "uid-first")
    }

    @Test fun aStartUpSession_withNoSwitchInBetween_isUsed() {
        // Negative control for the three tests above.
        startUpWithAnotherIdsSession()
        Accounts.ensureSession(context)
        assertEquals("uid-first", SyncAuth.current())
    }

    // ---------------------------------------------------------------- the call log is the phone's, not an account's

    private fun phoneWithACallLog() {
        shadowOf(ApplicationProvider.getApplicationContext<android.app.Application>()).grantPermissions(android.Manifest.permission.READ_CALL_LOG)
        org.robolectric.Robolectric.setupContentProvider(V186CallScanTest.FakeCallLog::class.java, android.provider.CallLog.AUTHORITY)
        V186CallScanTest.FakeCallLog.rows.clear()
        CallEngine.fenceOverride = System.currentTimeMillis() - 10L * 86_400_000L
        // Not a first run: the phone has scanned before (anchored an hour ago), nothing remembered as seen.
        context.getSharedPreferences("call_engine", Context.MODE_PRIVATE).edit().clear()
            .putLong("lastSeen", System.currentTimeMillis() - 3_600_000L).commit()
    }
    private fun missedCall(number: String, at: Long) {
        val rows = V186CallScanTest.FakeCallLog.rows
        rows.add(V186CallScanTest.FakeCallLog.Companion.R(rows.size + 1L, number, android.provider.CallLog.Calls.MISSED_TYPE, at, 0, null))
    }
    private fun callNumbers() = CallStore.calls.value.map { it.number }

    /**
     * Security review (PR #37): the receiver waits 3 to 13 seconds after a call ends before it reads the call log.
     * If the phone was switched to another account in that wait, the scan ran for the new account and Personal's
     * missed call (number and name) was saved into Work's folder, from where sync would upload it to Work.
     */
    @Test fun aCallThatEndedJustBeforeTheSwitch_isNeverReadForTheOtherAccount() {
        phoneWithACallLog()
        missedCall("+91 98300 12345", System.currentTimeMillis() - 8_000L)     // Personal's phone rang 8 seconds ago…
        val receivedIn = Accounts.epoch                                          // …the receiver noted the end of the call and waits

        addSecond()                                                              // …and in that wait the phone goes to Work

        assertFalse("the receiver's scan was asked for Personal: it is skipped", CallEngine.scanFor(context, receivedIn))
        assertTrue("any other scan under Work runs (opening the Calls screen)…", CallEngine.scanFor(context, Accounts.epoch))
        assertTrue("…and still does not read a call from before the switch", CallStore.calls.value.isEmpty())
        assertFalse(File(context.filesDir, "accounts/uid-second/calls.json").let { it.exists() && it.readText().contains("98300") })

        // Work's own calls arrive as before.
        missedCall("+91 98765 00001", System.currentTimeMillis())
        assertTrue(CallEngine.scanFor(context, Accounts.epoch))
        assertEquals(listOf("+91 98765 00001"), callNumbers())

        // Known limit, pinned: back on Personal the earlier call is not turned into a reminder either (it is in the phone's own call log).
        Accounts.switchTo(context, "uid-first")
        assertTrue(CallEngine.scanFor(context, Accounts.epoch))
        assertTrue("Personal has neither Work's call nor the one from the 13-second window", CallStore.calls.value.isEmpty())
    }

    @Test fun aCallThatEnded_withNoSwitchInBetween_becomesAReminder() {
        // Negative control for the test above: without a switch the receiver's scan runs and the call is kept.
        phoneWithACallLog()
        missedCall("+91 98300 12345", System.currentTimeMillis() - 8_000L)
        val receivedIn = Accounts.epoch
        assertTrue(CallEngine.scanFor(context, receivedIn))
        assertEquals(listOf("+91 98300 12345"), callNumbers())
    }

    @Test fun theCallLogAnchor_onlyMovesForward_andAPhoneThatNeverScannedIsLeftToItsFirstScan() {
        val prefs = context.getSharedPreferences("call_engine", Context.MODE_PRIVATE)
        prefs.edit().clear().commit()
        CallEngine.accountBoundary(context, 5_000L)
        assertFalse("never scanned: the first scan sets the anchor itself", prefs.contains("lastSeen"))
        prefs.edit().putLong("lastSeen", 9_000L).commit()
        CallEngine.accountBoundary(context, 5_000L)
        assertEquals("an anchor is never moved back", 9_000L, prefs.getLong("lastSeen", 0L))
        CallEngine.accountBoundary(context, 12_000L)
        assertEquals(12_000L, prefs.getLong("lastSeen", 0L))
    }

    // ---------------------------------------------------------------- the phone's own preferences

    /**
     * Review round 7 (PR #37): the design says update settings stay per phone, but they sit in the settings file,
     * and that file follows the account. Changing one on Work and switching back restored Personal's older value:
     * automatic checks back on, the Wi-Fi-only limit gone.
     */
    @Test fun howThePhoneUpdatesItself_staysAsSet_whenTheAccountChanges() {
        addSecond()
        val personalStamp = gson.fromJson(File(context.filesDir, "settings.json").readText(), AppSettings::class.java).settingsUpdatedAt
        // On Work the user turns automatic checks off, takes beta updates, and allows mobile data.
        SettingsStore.update { it.copy(updateAutoCheck = false, updateBeta = true, updateWifiOnly = false) }

        Accounts.switchTo(context, "uid-first")

        val s = SettingsStore.s.value
        assertFalse("automatic checks stay off", s.updateAutoCheck)
        assertTrue("beta updates stay on", s.updateBeta)
        assertFalse("mobile data stays allowed", s.updateWifiOnly)
        assertEquals("and this is not a change of Personal's settings: their stamp is as it was", personalStamp, s.settingsUpdatedAt)

        SettingsStore.update { it.copy(updateAutoCheck = true) }           // and back the other way
        Accounts.switchTo(context, "uid-second")
        assertTrue(SettingsStore.s.value.updateAutoCheck)
        assertTrue(SettingsStore.s.value.updateBeta)
    }

    @Test fun howThePhoneUpdatesItself_isNotTakenFromAnotherDevicesSettings() {
        SettingsStore.update { it.copy(updateAutoCheck = false, updateBeta = true, updateWifiOnly = false, theme = "LIGHT") }
        // The account's settings document as another device wrote it later: its own update preferences, a dark theme.
        val remote = SettingsStore.s.value.copy(updateAutoCheck = true, updateBeta = false, updateWifiOnly = true, theme = "DARK",
            settingsUpdatedAt = SettingsStore.s.value.settingsUpdatedAt + 60_000L)
        val apply = SyncRepo::class.java.getDeclaredMethod("applySettings", Context::class.java, AppSettings::class.java)
        apply.isAccessible = true
        apply.invoke(SyncRepo, context, remote)

        val s = SettingsStore.s.value
        assertEquals("negative control: the newer document was applied", "DARK", s.theme)
        assertFalse(s.updateAutoCheck); assertTrue(s.updateBeta); assertFalse(s.updateWifiOnly)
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
            // Review finding (PR #37): Firebase had already signed in as the second ID. It must not stay that way over
            // Personal's data: the session goes back to the first ID before anything resumes.
            assertEquals("uid-first", SyncAuth.testUid)
            assertFalse(Accounts.busy.value)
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

    @Test fun ifTheSwapFails_andGoogleWillNotGiveThePreviousSessionBack_firebaseIsSignedOut() {
        val file = File(context.filesDir, "accounts.json")
        file.delete(); file.mkdirs(); File(file, "blocker").writeText("x")
        try {
            // Google signs the second ID in, but refuses a silent sign-in of the first afterwards.
            Accounts.silentToken = { _, _, done -> done(null) }
            addSecond()
            assertNull("no session of the second ID may stay over Personal's data", SyncAuth.testUid)
            assertEquals(listOf("Pay rent"), titles())
            assertFalse("and nothing of Personal can be uploaded", LoginGate.allows(context, "uid-second"))
            assertFalse(Accounts.busy.value)
        } finally { file.deleteRecursively() }
    }

    // ---------------------------------------------------------------- one change at a time

    @Test fun whileASwitchIsUnderWay_anAccountCannotBeRemovedOrRenamed() {
        addSecond()
        Accounts.switchTo(context, "uid-first")
        // Google has not answered yet for the switch back to the second ID.
        var answer: ((String?, String?) -> Unit)? = null
        Accounts.firebaseSignIn = { _, _, done -> answer = done }
        Accounts.switchTo(context, "uid-second")
        assertTrue(Accounts.busy.value)

        assertTrue(Accounts.remove(context, "uid-second")!!.contains("A switch is under way"))
        assertTrue(Accounts.rename(context, "uid-second", "Office")!!.contains("A switch is under way"))
        assertNotNull("the account is still there", findAccount(Accounts.state.value, "uid-second"))
        assertTrue(File(context.filesDir, "accounts/uid-second").exists())

        SyncAuth.testUid = "uid-second"; SyncAuth.testEmail = "second.id@gmail.com"
        answer!!("uid-second", "second.id@gmail.com")
        assertEquals("uid-second", Accounts.state.value.active)
        assertFalse(Accounts.busy.value)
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

    @Test fun theCapAlsoCounts_whileThePhoneShowsNoAccount() {
        for (i in 2..5) Accounts.onGoogleSignedIn(context, "id$i@gmail.com", token("id$i@gmail.com"))
        assertTrue(Accounts.signOutActive(context))
        assertEquals("", Accounts.state.value.active)
        assertEquals(5, Accounts.state.value.accounts.size)

        Accounts.onGoogleSignedIn(context, "id6@gmail.com", token("id6@gmail.com"))

        assertEquals("a sixth ID is refused on the ordinary sign-in path too", 5, Accounts.state.value.accounts.size)
        assertTrue(Accounts.notice.value!!.contains("5 of 5"))
        assertNull("Firebase was never signed in as the refused ID", SyncAuth.testUid)
        // Negative control: an ID that IS saved still signs in from here.
        Accounts.onGoogleSignedIn(context, "id3@gmail.com", token("id3@gmail.com"))
        assertEquals("uid-id3", Accounts.state.value.active)
    }

    // ---------------------------------------------------------------- a login check that was still running

    @Test fun aCheckStillRunningForOneNewId_doesNotLeaveTheNextNewIdUnchecked() {
        // The cloud does not answer yet for the second ID…
        val slow = kotlinx.coroutines.CompletableDeferred<CloudProbe>()
        LoginGate.probe = { _, uid -> if (uid == "uid-second") slow.await() else CloudProbe(CloudArea.EMPTY) }
        addSecond()
        assertTrue("its check is waiting for the cloud", LoginGate.busy.value)
        assertFalse(findAccount(Accounts.state.value, "uid-second")!!.linked)

        // …and meanwhile a third ID is added. Its own check cannot start while the first one is busy.
        Accounts.onGoogleSignedIn(context, "third.id@gmail.com", token("third.id@gmail.com"))
        assertEquals("uid-third.id", Accounts.state.value.active)

        slow.complete(CloudProbe(CloudArea.EMPTY))

        assertFalse(LoginGate.busy.value)
        assertTrue("the third ID is checked and linked once the old check has ended", findAccount(Accounts.state.value, "uid-third.id")!!.linked)
        assertEquals("uid-third.id", LoginGate.linkedUid(context))
        assertFalse("the answer for the second ID was not applied to the third ID's folder", findAccount(Accounts.state.value, "uid-second")!!.linked)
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

    /**
     * Review round 4 (PR #37): a file that is on the phone but cannot be read was treated as empty, so the backup
     * was written without it (or not at all) and the folder was deleted all the same.
     */
    @Test fun removingAnAccountWhoseDataCannotBeRead_removesNothing() {
        addSecond()
        ItemStore.upsert(task(77, "Send the weekly status note"))
        CallStore.upsert(CallReminder(id = 78, number = "+91 98765 00001", name = "Ravi", source = CallSource.MANUAL))
        Accounts.switchTo(context, "uid-first")
        val folder = File(context.filesDir, "accounts/uid-second")
        File(folder, "items.json").writeText("{{ this is not what Remindly wrote")

        val problem = Accounts.remove(context, "uid-second")

        assertTrue("the reason names the file", problem!!.contains("could not be read") && problem.contains("items.json"))
        assertNotNull("Work is still saved on the phone", findAccount(Accounts.state.value, "uid-second"))
        assertTrue("its folder is untouched", File(folder, "items.json").readText().startsWith("{{"))
        assertTrue(File(folder, "calls.json").readText().contains("98765"))
        assertTrue("and no partial backup was written", SetAside.files(context).isEmpty())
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

    /**
     * Review finding (PR #37, P1): with the second ID active, the login-check link names the second ID. A damaged
     * accounts.json was rebuilt from that link and gave the files folder — the FIRST ID's data — to the second ID,
     * so the first ID's records could have been uploaded into the second ID's cloud area.
     */
    @Test fun aDamagedAccountsFile_whileTheSecondIdIsActive_neverGivesTheFirstIdsDataToTheSecondId() {
        addSecond()
        ItemStore.upsert(task(77, "Send the weekly status note"))
        assertEquals("uid-second", LoginGate.linkedUid(context))
        File(context.filesDir, "accounts.json").writeText("{ not json")
        File(context.filesDir, "accounts.json.bak").delete()          // the backup copy is gone too

        AccountStore.load(context)
        Stores.reloadAll()

        val f = Accounts.state.value
        assertEquals("both IDs are found again from the note in their folders", listOf("uid-first", "uid-second"), f.accounts.map { it.uid })
        assertEquals("", findAccount(f, "uid-first")!!.folder)
        assertEquals("accounts/uid-second", findAccount(f, "uid-second")!!.folder)
        assertEquals("uid-second", f.active)
        assertEquals("the second ID still sees only its own task", listOf("Send the weekly status note"), titles())
        assertFalse("the first ID's task is not on screen under the second ID", titles().contains("Pay rent"))
    }

    @Test fun aDamagedAccountsFile_withNothingLeftToTellWhoOwnsWhat_showsNoAccount_andUploadsNothing() {
        addSecond()
        File(context.filesDir, "accounts.json").writeText("{ not json")
        File(context.filesDir, "accounts.json.bak").delete()
        File(context.filesDir, AccountStore.OWNER_NOTE).delete()
        File(context.filesDir, "accounts/uid-second/" + AccountStore.OWNER_NOTE).delete()

        AccountStore.load(context)
        Stores.reloadAll()

        assertEquals("nothing is assumed", "", Accounts.state.value.active)
        assertTrue(Accounts.state.value.accounts.isEmpty())
        assertNull("the data on screen is linked to nobody", LoginGate.linkedUid(context))
        assertFalse("so the signed-in second ID cannot upload it", LoginGate.allows(context, "uid-second"))
        assertFalse(LoginGate.allows(context, "uid-first"))
        assertEquals("the files folder's data is shown as this phone's own, to be asked about at the next sign-in", listOf("Pay rent"), titles())
    }

    @Test fun aDamagedAccountsFile_isRebuiltFromItsBackupCopy_andTheLinkFollowsTheFolder() {
        addSecond()
        Accounts.switchTo(context, "uid-first")                         // the backup copy now says: second active
        assertEquals("uid-first", LoginGate.linkedUid(context))
        File(context.filesDir, "accounts.json").writeText("{ not json")

        AccountStore.load(context)
        Stores.reloadAll()

        val f = Accounts.state.value
        assertEquals(2, f.accounts.size)
        // Whichever account the backup copy names as active, the link names the owner of THAT folder — never another ID.
        val owner = activeAccount(f)?.takeIf { it.linked }?.uid
        assertEquals(owner, LoginGate.linkedUid(context))
        assertEquals(if (f.active == "uid-first") listOf("Pay rent") else emptyList<String>(), titles())
    }

    @Test fun everySave_leavesAnOwnerNoteInEachAccountsFolder() {
        addSecond()
        assertTrue(File(context.filesDir, AccountStore.OWNER_NOTE).readText().contains("uid-first"))
        assertTrue(File(context.filesDir, "accounts/uid-second/" + AccountStore.OWNER_NOTE).readText().contains("uid-second"))
        // Signing out of everything: the "no account" folder carries no note.
        Accounts.signOutActive(context)
        assertFalse(File(context.filesDir, LOCAL_ACCOUNT_FOLDER + "/" + AccountStore.OWNER_NOTE).exists())
    }
}
