package com.krishna.remindly

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** Account switcher (design D4): the rules — the saved list, the cap, folders, names, the switch order, Missed while away. */
class V224AccountsTest {

    private val first = SavedAccount(uid = "uid-first", email = "first.id@gmail.com", name = "Personal", colour = ACCOUNT_COLOURS[0], folder = "", linked = true)
    private val second = SavedAccount(uid = "uid-second", email = "second.id@gmail.com", name = "Work", colour = ACCOUNT_COLOURS[1], folder = "accounts/uid-second", linked = true)
    private fun two() = AccountsFile(active = "uid-first", accounts = listOf(first, second), localFolder = null)

    // ---------------------------------------------------------------- upgrade: nothing moves

    @Test fun upgrade_aPhoneLinkedToAnId_keepsItsDataWhereItIs() {
        val f = upgradeAccounts("uid-first", "first.id@gmail.com")
        val a = f.accounts.single()
        assertEquals("uid-first", f.active)
        assertEquals("the data stays in the app's files folder", "", a.folder)
        assertEquals("", activeFolder(f))
        assertTrue(a.linked)
        assertEquals("First id", a.name)
        assertNull("the folder belongs to the account, not to 'no account'", f.localFolder)
    }

    @Test fun upgrade_aPhoneWithNoAccount_staysThisPhone() {
        val f = upgradeAccounts(null, null)
        assertTrue(f.accounts.isEmpty())
        assertEquals("", f.active)
        assertEquals("", activeFolder(f))
        assertEquals("", f.localFolder)
    }

    // ---------------------------------------------------------------- adding, the cap

    @Test fun add_givesTheIdItsOwnFolder_nameAndColour() {
        val (f, problem) = withAccountAdded(upgradeAccounts("uid-first", "first.id@gmail.com"), "uid-second", "second.id@gmail.com")
        assertNull(problem)
        val b = findAccount(f, "uid-second")!!
        assertEquals("accounts/uid-second", b.folder)
        assertEquals("Second id", b.name)
        assertEquals(ACCOUNT_COLOURS[1], b.colour)
        assertFalse("not linked until the login check has run", b.linked)
        assertEquals("adding does not switch", "uid-first", f.active)
    }

    @Test fun add_theSixthId_isRefused() {
        var f = AccountsFile()
        for (i in 1..5) f = withAccountAdded(f, "uid-$i", "id$i@gmail.com").first
        assertEquals(5, f.accounts.size)
        assertFalse(canAddAccount(f))
        val (same, problem) = withAccountAdded(f, "uid-6", "id6@gmail.com")
        assertEquals(f, same)
        assertTrue(problem!!.contains("5 of 5"))
        // Negative control: with one removed the same ID is accepted, so the refusal is the cap and nothing else.
        val room = withAccountRemoved(f, "uid-5")
        assertNull(withAccountAdded(room, "uid-6", "id6@gmail.com").second)
    }

    @Test fun add_anIdThatIsAlreadySaved_changesNothing() {
        val (f, problem) = withAccountAdded(two(), "uid-second", "second.id@gmail.com")
        assertNull(problem)
        assertEquals(two(), f)
    }

    @Test fun names_areReadableAndNeverRepeat() {
        assertEquals("Second id", accountNameFromEmail("second.id@gmail.com", emptyList()))
        assertEquals("Second id 2", accountNameFromEmail("second.id@gmail.com", listOf("second ID")))
        assertEquals("Account", accountNameFromEmail("", emptyList()))
        assertEquals("W", accountInitial("work"))
        assertEquals("•", accountInitial(" "))
    }

    // ---------------------------------------------------------------- folders are safe

    @Test fun folders_canOnlyBeTheFilesFolderOrOneLevelUnderAccounts() {
        assertEquals("", safeFolder(""))
        assertEquals("accounts/uid-second", safeFolder("accounts/uid-second"))
        assertEquals("", safeFolder("../outside"))
        assertEquals("", safeFolder("accounts/../.."))
        assertEquals("", safeFolder("/data/data/other"))
        assertEquals("", safeFolder("accounts/a/b"))
        assertEquals("accounts/uid_1-A", accountFolder("uid_1-A"))
        assertTrue(accountFolder("../x").startsWith("accounts/"))
        assertFalse(accountFolder("../x").contains(".."))
        assertNotEquals("an ID can never take the no-account folder", LOCAL_ACCOUNT_FOLDER, accountFolder("local"))
    }

    @Test fun everyAccount_hasItsOwnFolder() {
        val f = two()
        assertEquals("", activeFolder(f))
        assertEquals("accounts/uid-second", activeFolder(withActive(f, "uid-second", 5L)))
        assertNotEquals(activeFolder(f), activeFolder(withActive(f, "uid-second", 5L)))
    }

    // ---------------------------------------------------------------- switching

    @Test fun switch_stampsTheAccountThatIsLeftAsPaused() {
        val f = withActive(two(), "uid-second", 1234L)
        assertEquals("uid-second", f.active)
        assertEquals(1234L, findAccount(f, "uid-first")!!.pausedAt)
        assertEquals("the one switched to is not stamped", 0L, findAccount(f, "uid-second")!!.pausedAt)
        assertEquals("an unknown ID is ignored", two(), withActive(two(), "uid-nobody", 1L))
    }

    @Test fun switch_runsInTheOrder_pause_signIn_silence_swap_rearm_sync() {
        assertEquals(
            listOf(SwitchStep.PAUSE, SwitchStep.SIGN_IN, SwitchStep.SILENCE, SwitchStep.SWAP, SwitchStep.REARM, SwitchStep.SYNC),
            switchOrder()
        )
        // Sync of the current ID stops before anything else, and starts for the new one only at the very end.
        assertEquals(SwitchStep.PAUSE, switchOrder().first())
        assertEquals(SwitchStep.SYNC, switchOrder().last())
        assertTrue("alarms are cancelled before the stores point elsewhere", switchOrder().indexOf(SwitchStep.SILENCE) < switchOrder().indexOf(SwitchStep.SWAP))
    }

    @Test fun signOut_goesToThisPhone_inAFolderNoAccountUses() {
        val f = withActive(two(), "", 77L)
        assertEquals("", f.active)
        assertEquals("the files folder belongs to the first ID, so 'no account' gets its own", LOCAL_ACCOUNT_FOLDER, f.localFolder)
        assertEquals(LOCAL_ACCOUNT_FOLDER, activeFolder(f))
        assertEquals(77L, findAccount(f, "uid-first")!!.pausedAt)
        assertEquals("the account stays saved", 2, f.accounts.size)
    }

    @Test fun noAccountFolder_neverCollidesWithAnAccountFolder() {
        val local = SavedAccount(uid = "uid-x", email = "x@gmail.com", name = "X", folder = LOCAL_ACCOUNT_FOLDER, linked = true)
        val f = AccountsFile(active = "uid-first", accounts = listOf(first, local), localFolder = null)
        assertEquals("accounts/local-2", withActive(f, "", 1L).localFolder)
        assertEquals("", freeLocalFolder(listOf(second)))
    }

    // ---------------------------------------------------------------- the login check linked the data

    @Test fun linked_onThisPhone_theIdTakesThatDataOver() {
        val f = withLinked(upgradeAccounts(null, null), "uid-first", "first.id@gmail.com")
        val a = f.accounts.single()
        assertEquals("uid-first", f.active)
        assertEquals("", a.folder)
        assertTrue(a.linked)
        assertNull(f.localFolder)
    }

    @Test fun linked_aSavedId_isMarkedLinked() {
        val added = withAccountAdded(upgradeAccounts("uid-first", "first.id@gmail.com"), "uid-second", "second.id@gmail.com").first
        val f = withLinked(withActive(added, "uid-second", 1L), "uid-second", "second.id@gmail.com")
        assertTrue(findAccount(f, "uid-second")!!.linked)
        assertEquals(2, f.accounts.size)
    }

    // ---------------------------------------------------------------- remove, rename

    @Test fun remove_neverTakesTheActiveAccount() {
        assertEquals(two(), withAccountRemoved(two(), "uid-first"))
        assertEquals(listOf("uid-first"), withAccountRemoved(two(), "uid-second").accounts.map { it.uid })
    }

    /** D1 (2.24.0): the active ID can be removed; the phone switches to the chosen ID, else the first other one. */
    @Test fun removingTheActiveAccount_switchesToTheChosenOrTheFirstOther() {
        val third = SavedAccount(uid = "uid-third", email = "third.id@gmail.com", name = "Family", folder = "acc-3")
        val three = two().copy(accounts = two().accounts + third)
        assertEquals("uid-third", accountAfterRemoving(three, "uid-first", "uid-third")!!.uid)
        assertEquals("uid-second", accountAfterRemoving(three, "uid-first")!!.uid)
        assertEquals("uid-second", accountAfterRemoving(three, "uid-first", "uid-gone")!!.uid)
        // Never the removed one itself, even when asked.
        assertEquals("uid-second", accountAfterRemoving(three, "uid-first", "uid-first")!!.uid)
        // The last saved ID: nothing to switch to.
        assertNull(accountAfterRemoving(two().copy(accounts = listOf(two().accounts.first())), "uid-first"))
        // The engine signs out first: once it is no longer active, the pure rule removes it.
        val signedOut = withActive(three, "", 5L)
        assertEquals(listOf("uid-second", "uid-third"), withAccountRemoved(signedOut, "uid-first").accounts.map { it.uid })
    }

    @Test fun rename_refusesAnEmptyOrRepeatedName() {
        assertEquals("Office", findAccount(withAccountRenamed(two(), "uid-second", "  Office ").first, "uid-second")!!.name)
        assertTrue(withAccountRenamed(two(), "uid-second", "  ").second != null)
        assertTrue(withAccountRenamed(two(), "uid-second", "personal").second!!.contains("already called"))
        assertNull(withAccountRenamed(two(), "uid-second", "WORK").second)
    }

    // ---------------------------------------------------------------- what the screen says

    @Test fun identity_isShownOnlyWhileMoreThanOneIdIsSaved() {
        val one = upgradeAccounts("uid-first", "first.id@gmail.com")
        assertFalse(showsAccountIdentity(one))
        assertNull("one ID: notifications look as before", notificationAccountLabel(one))
        assertTrue(showsAccountIdentity(two()))
        assertEquals("Personal", notificationAccountLabel(two()))
        assertEquals("Work", notificationAccountLabel(withActive(two(), "uid-second", 1L)))
        assertEquals("Work · second.id@gmail.com", accountLabel(second))
        assertEquals("2 of 5", accountCountLabel(two()))
    }

    @Test fun rows_sayActiveOrRemindersPaused() {
        assertEquals("first.id@gmail.com · active", accountRowStatus(first, "uid-first"))
        assertEquals("second.id@gmail.com · reminders paused", accountRowStatus(second, "uid-first"))
    }

    @Test fun confirmation_namesBothAccounts() {
        val body = switchConfirmBody("Work", "Personal")
        assertTrue(body.contains("While Work is active, Personal's reminders, shop arrivals and call reminders stay silent"))
        assertTrue(body.contains("return when you switch back"))
        assertFalse(switchConfirmBody("Work", null).contains("null"))
    }

    // ---------------------------------------------------------------- Missed while away

    @Test fun missedWhileAway_listsWhatCameDueWhileTheAccountWasPaused() {
        val items = listOf(
            Item(id = 1, tab = Tab.TASKS, title = "Before the pause", dueAt = 900L),
            Item(id = 2, tab = Tab.TASKS, title = "Send the report", dueAt = 1500L),
            Item(id = 3, tab = Tab.TASKS, title = "Already done", dueAt = 1600L, done = true),
            Item(id = 4, tab = Tab.TASKS, title = "Deleted", dueAt = 1700L, deletedAt = 1800L),
            Item(id = 5, tab = Tab.TASKS, title = "Still ahead", dueAt = 2500L),
            Item(id = 6, tab = Tab.LEARN, title = "No time set")
        )
        val calls = listOf(CallReminder(id = 9, number = "+91 98300 12345", name = "Asha", source = CallSource.MANUAL, recurAt = 1200L))
        assertEquals(listOf("Call Asha", "Send the report"), missedWhileAway(items, calls, since = 1000L, now = 2000L))
        assertTrue("an account that was never paused has missed nothing", missedWhileAway(items, calls, since = 0L, now = 2000L).isEmpty())
    }

    @Test fun missedLines_showEightThenCountTheRest() {
        val many = (1..11).map { "Task $it" }
        val lines = missedLines(many)
        assertEquals(9, lines.size)
        assertEquals("and 3 more", lines.last())
        assertEquals(listOf("A"), missedLines(listOf("A")))
        assertEquals("Missed while away · Work", missedTitle("Work"))
    }

    // ---------------------------------------------------------------- back from a pause: read the cloud first

    @Test fun aLinkedAccountThatIsPaused_mustReadItsCloudRecordsBeforeItSendsAgain() {
        val paused = withActive(two(), "uid-second", 5L)
        assertTrue(findAccount(paused, "uid-first")!!.needsCloudRead)
        assertFalse("the one switched to was not paused by this switch", findAccount(paused, "uid-second")!!.needsCloudRead)
        val back = withActive(paused, "uid-first", 9L)
        assertTrue(mustReadCloudFirst(back, "uid-first"))
        assertFalse("only the active account is asked", mustReadCloudFirst(back, "uid-second"))
        assertFalse(mustReadCloudFirst(withCloudRead(back, "uid-first"), "uid-first"))
        assertFalse(mustReadCloudFirst(back, null))
    }

    @Test fun anAccountThatWasNeverLinked_hasNothingInTheCloudToRead() {
        val added = withAccountAdded(upgradeAccounts("uid-first", "first.id@gmail.com"), "uid-second", "second.id@gmail.com").first
        val onSecond = withActive(added, "uid-second", 1L)
        val away = withActive(onSecond, "uid-first", 2L)
        assertFalse("its first sign-in goes through the login check instead", findAccount(away, "uid-second")!!.needsCloudRead)
    }

    // ---------------------------------------------------------------- daily backups per account

    @Test fun dailyBackups_keepTheirOldNameForThePhonesOwnFolder_andCarryATagForAnAddedAccount() {
        assertEquals("remindly-data-20261202.json", dailyBackupName("", "20261202"))
        assertEquals("remindly-data-acc-uidsecon-20261202.json", dailyBackupName("accounts/uid-second", "20261202"))
        assertNotEquals(dailyBackupName("", "20261202"), dailyBackupName("accounts/uid-second", "20261202"))
        assertNotEquals(dailyBackupName("accounts/uid-second", "20261202"), dailyBackupName("accounts/uid-third", "20261202"))
    }

    @Test fun cleanUp_countsOnlyTheAccountsOwnDailyBackups() {
        val root = "remindly-data-20261202.json"
        val second = "remindly-data-acc-uidsecon-20261202.json"
        val third = "remindly-data-acc-uidthird-20261202.json"
        assertTrue(isDailyBackupOf(root, ""))
        assertFalse("another account's copy is never counted, so never deleted", isDailyBackupOf(second, ""))
        assertTrue(isDailyBackupOf(second, "accounts/uid-second"))
        assertFalse(isDailyBackupOf(root, "accounts/uid-second"))
        assertFalse(isDailyBackupOf(third, "accounts/uid-second"))
        // Named backups ("pre-cloud-sync-…", "set-aside-…") are nobody's daily copy.
        assertFalse(isDailyBackupOf("pre-cloud-sync-20261202-101500.json", ""))
        assertFalse(isDailyBackupOf("remindly-data-20261202.json.bak", ""))
    }

    // ---------------------------------------------------------------- recovery never guesses who owns a folder

    @Test fun recovery_takesOwnersFromTheFolders_andUsesTheLinkOnlyToPickTheActiveOne() {
        // The link names the second ID (it was active). The files folder still belongs to the first.
        val f = recoverAccounts(listOf(first, second), linkedUid = "uid-second")
        assertEquals("uid-second", f.active)
        assertEquals("accounts/uid-second", activeFolder(f))
        assertEquals("", findAccount(f, "uid-first")!!.folder)
        // Negative control: what the old code did — hand the files folder to the linked ID — is what must never come out.
        assertNotEquals("", activeFolder(f))
    }

    @Test fun recovery_withALinkThatMatchesNoFolder_showsNoAccount() {
        val f = recoverAccounts(listOf(first), linkedUid = "uid-second")
        assertEquals("", f.active)
        assertEquals("the first ID keeps the files folder; 'no account' gets its own", LOCAL_ACCOUNT_FOLDER, activeFolder(f))
        val none = recoverAccounts(emptyList(), linkedUid = "uid-second")
        assertEquals("", none.active)
        assertTrue(none.accounts.isEmpty())
        assertEquals("", activeFolder(none))
    }

    @Test fun recovery_neverMakesAnUnlinkedFolderActive() {
        val f = recoverAccounts(listOf(first, second.copy(linked = false)), linkedUid = "uid-second")
        assertEquals("", f.active)
    }

    // ---------------------------------------------------------------- a damaged or hand-edited file

    @Test fun heal_dropsWhatCannotBeUsed_andNeverPointsOutsideTheApp() {
        val raw = AccountsFile(
            active = "uid-gone",
            accounts = listOf(first, first.copy(name = "Duplicate"), second.copy(folder = "../../etc"), SavedAccount(uid = " ")),
            localFolder = ""
        )
        val f = healAccounts(raw)
        assertEquals(listOf("uid-first", "uid-second"), f.accounts.map { it.uid })
        assertEquals("an active ID that is not saved becomes 'no account'", "", f.active)
        assertEquals("a folder outside the app is refused", "", findAccount(f, "uid-second")!!.folder)
        assertNull("'no account' cannot share the files folder with an account", f.localFolder)
        assertEquals(AccountsFile(), healAccounts(null))
    }
}
