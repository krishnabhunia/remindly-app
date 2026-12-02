package com.krishna.remindly

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * v2.22 — the login check (design D2, issue #32), pure half: every cell of the decision table, the
 * gate, the one-time upgrade link, the first-sync rule, file names and the words of the sheets.
 * The phone-side flow (link, set-aside, alarms, follow-up check) is V222LoginGateTest.
 */
class V222Test {

    // ---------------------------------------------------------------- the table, cell by cell

    @Test fun everyCellOfTheTable_hasItsOutcome() {
        assertEquals(LoginOutcome.START_FRESH, decideLogin(DeviceData.EMPTY, CloudArea.EMPTY))                       // A
        assertEquals(LoginOutcome.ASK_COPY_OR_BLANK, decideLogin(DeviceData.UNLINKED, CloudArea.EMPTY))              // B
        assertEquals(LoginOutcome.DOWNLOAD, decideLogin(DeviceData.EMPTY, CloudArea.HAS_DATA))                       // C
        assertEquals(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, decideLogin(DeviceData.UNLINKED, CloudArea.HAS_DATA))     // D
        assertEquals(LoginOutcome.NORMAL_SYNC, decideLogin(DeviceData.SAME_ACCOUNT, CloudArea.EMPTY))                // E
        assertEquals(LoginOutcome.NORMAL_SYNC, decideLogin(DeviceData.SAME_ACCOUNT, CloudArea.HAS_DATA))             // E
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, decideLogin(DeviceData.OTHER_ACCOUNT, CloudArea.EMPTY))        // F
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, decideLogin(DeviceData.OTHER_ACCOUNT, CloudArea.HAS_DATA))     // F
        assertEquals(LoginOutcome.CHECK_FAILED, decideLogin(DeviceData.EMPTY, CloudArea.UNKNOWN))                    // G
        assertEquals(LoginOutcome.CHECK_FAILED, decideLogin(DeviceData.UNLINKED, CloudArea.UNKNOWN))                 // G
    }

    @Test fun aLinkedPhone_isDecidedWithoutReadingTheCloud() {
        assertFalse(needsCloudCheck(DeviceData.SAME_ACCOUNT))
        assertFalse(needsCloudCheck(DeviceData.OTHER_ACCOUNT))
        assertTrue(needsCloudCheck(DeviceData.EMPTY))
        assertTrue(needsCloudCheck(DeviceData.UNLINKED))
        // the cloud was never read for these, so UNKNOWN must not turn them into a failed check
        assertEquals(LoginOutcome.NORMAL_SYNC, decideLogin(DeviceData.SAME_ACCOUNT, CloudArea.UNKNOWN))
        assertEquals(LoginOutcome.STOP_OTHER_ACCOUNT, decideLogin(DeviceData.OTHER_ACCOUNT, CloudArea.UNKNOWN))
    }

    @Test fun whoseDataIsOnThePhone() {
        assertEquals(DeviceData.EMPTY, classifyDevice(false, null, "uid-a"))
        assertEquals(DeviceData.UNLINKED, classifyDevice(true, null, "uid-a"))
        assertEquals(DeviceData.UNLINKED, classifyDevice(true, "", "uid-a"))
        assertEquals(DeviceData.SAME_ACCOUNT, classifyDevice(true, "uid-a", "uid-a"))
        assertEquals(DeviceData.OTHER_ACCOUNT, classifyDevice(true, "uid-a", "uid-b"))
        // a linked phone stays linked even with nothing on it: the next ID must still be asked
        assertEquals(DeviceData.OTHER_ACCOUNT, classifyDevice(false, "uid-a", "uid-b"))
    }

    @Test fun onlyCaseB_hasNoPreselectedChoice() {
        assertNull(preselectedChoice(LoginOutcome.ASK_COPY_OR_BLANK))
        assertEquals(LoginChoice.BACKUP_AND_MERGE, preselectedChoice(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY))   // decision 12a
        assertEquals(LoginChoice.SET_ASIDE_THEN_LINK, preselectedChoice(LoginOutcome.STOP_OTHER_ACCOUNT))    // decision 11a
        assertEquals(LoginChoice.LINK_ONLY, preselectedChoice(LoginOutcome.START_FRESH))
        assertEquals(LoginChoice.LINK_ONLY, preselectedChoice(LoginOutcome.DOWNLOAD))
        assertNull(preselectedChoice(LoginOutcome.CHECK_FAILED))
        assertNull(preselectedChoice(LoginOutcome.NORMAL_SYNC))
    }

    @Test fun aFailedCheck_andANormalSync_offerNoDataChoice() {
        assertTrue(allowedChoices(LoginOutcome.CHECK_FAILED).isEmpty())
        assertTrue(allowedChoices(LoginOutcome.NORMAL_SYNC).isEmpty())
        assertEquals(listOf(LoginChoice.LINK_ONLY), allowedChoices(LoginOutcome.START_FRESH))
        assertEquals(listOf(LoginChoice.LINK_ONLY), allowedChoices(LoginOutcome.DOWNLOAD))
        listOf(LoginOutcome.ASK_COPY_OR_BLANK, LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY, LoginOutcome.STOP_OTHER_ACCOUNT).forEach { asked ->
            assertTrue(LoginChoice.BACKUP_AND_MERGE in allowedChoices(asked))
            assertTrue(LoginChoice.SET_ASIDE_THEN_LINK in allowedChoices(asked))
            assertFalse(LoginChoice.LINK_ONLY in allowedChoices(asked))
        }
    }

    // ---------------------------------------------------------------- the gate

    @Test fun uploadNeedsALinkToExactlyTheSignedInId() {
        assertTrue(mayUpload("uid-a", "uid-a"))
        assertFalse(mayUpload("uid-a", "uid-b"))     // the reported hazard: a second Google ID on the same phone
        assertFalse(mayUpload(null, "uid-a"))        // never linked
        assertFalse(mayUpload("", "uid-a"))
        assertFalse(mayUpload("uid-a", null))        // signed out
        assertFalse(mayUpload("uid-a", "UID-A"))
    }

    // ---------------------------------------------------------------- upgrade

    @Test fun aPhoneThatWasAlreadySyncing_isLinkedOnce_withoutAQuestion() {
        assertEquals("uid-a", upgradeLink(linkChecked = false, linkedUid = null, cloudSyncOn = true, signedInUid = "uid-a"))
        assertNull(upgradeLink(false, null, cloudSyncOn = false, signedInUid = "uid-a"))   // sync was off: asked when it is switched on
        assertNull(upgradeLink(false, null, true, signedInUid = null))                     // signed out: asked at the next sign-in
        assertNull(upgradeLink(linkChecked = true, linkedUid = null, cloudSyncOn = true, signedInUid = "uid-b"))   // only once per phone
        assertNull(upgradeLink(false, linkedUid = "uid-a", cloudSyncOn = true, signedInUid = "uid-b"))             // never re-links
    }

    // ---------------------------------------------------------------- first exchange with an existing account

    @Test fun anExistingAccountsSettingsWinTheFirstExchange_aNewAccountKeepsThePhones() {
        assertEquals(0L, firstSyncSettingsStamp(CloudArea.HAS_DATA, 1_900_000_000_000L))
        assertEquals(1_900_000_000_000L, firstSyncSettingsStamp(CloudArea.EMPTY, 1_900_000_000_000L))
        assertEquals(1_900_000_000_000L, firstSyncSettingsStamp(CloudArea.UNKNOWN, 1_900_000_000_000L))
    }

    @Test fun anAccountWithRecordsButNoSettingsDocument_keepsThePhonesStamp_soThePhoneCreatesIt() {
        val stamp = 1_900_000_000_000L
        assertEquals(stamp, firstSyncSettingsStamp(CloudArea.HAS_DATA, stamp, settingsDoc = false))
        assertEquals(0L, firstSyncSettingsStamp(CloudArea.HAS_DATA, stamp, settingsDoc = true))
        // The probe's default keeps the meaning it had: "has data" with a settings document.
        assertTrue(CloudProbe(CloudArea.HAS_DATA).settingsDoc)
        assertFalse(CloudProbe(CloudArea.EMPTY).settingsDoc)
        assertFalse(CloudProbe(CloudArea.UNKNOWN).settingsDoc)
        assertTrue(accountSettingsWinFirst(CloudArea.HAS_DATA))
        assertFalse(accountSettingsWinFirst(CloudArea.HAS_DATA, settingsDoc = false))
        assertFalse(accountSettingsWinFirst(CloudArea.EMPTY))
        assertFalse(accountSettingsWinFirst(CloudArea.UNKNOWN))
    }

    @Test fun restoringLinks_goesByTheNewerPriceOrDeletion_neverByWhichListCameLast() {
        val phoneNewer = ProductLink(productId = 1L, shopId = 2L, lastPrice = 60.0, lastAt = 300L)
        val copyOlder = ProductLink(productId = 1L, shopId = 2L, lastPrice = 40.0, lastAt = 100L)
        assertEquals("an older copy must not roll the price back", listOf(phoneNewer), mergeLinks(listOf(phoneNewer), listOf(copyOlder)))
        val deletedSince = ProductLink(productId = 1L, shopId = 2L, lastPrice = 40.0, lastAt = 100L, deletedAt = 250L)
        assertEquals("a link deleted since the copy stays deleted", listOf(deletedSince), mergeLinks(listOf(deletedSince), listOf(copyOlder)))
        val copyNewer = copyOlder.copy(lastPrice = 75.0, lastAt = 400L)
        assertEquals(listOf(copyNewer), mergeLinks(listOf(phoneNewer), listOf(copyNewer)))
        assertEquals("a tie keeps what the phone has", listOf(phoneNewer), mergeLinks(listOf(phoneNewer), listOf(phoneNewer.copy(lastPrice = 1.0))))
        val other = ProductLink(productId = 1L, shopId = 9L, lastAt = 5L)
        assertEquals(listOf(phoneNewer, other), mergeLinks(listOf(phoneNewer), listOf(other)))
        // What the restore did before: whichever list came last won.
        val before = (listOf(phoneNewer) + listOf(copyOlder)).associateBy { it.productId to it.shopId }.values.toList()
        assertEquals("negative control: the old rule rolls the price back", listOf(copyOlder), before)
    }

    @Test fun aRestoredCall_isArmedOnlyForWhatIsStillAhead() {
        val now = 1_900_000_000_000L
        val base = CallReminder(id = 1L, number = "911", source = CallSource.MANUAL)
        assertTrue(callRearms(base, now).isEmpty())
        assertEquals(listOf(AlarmScheduler.TYPE_CRECUR to now + 5L), callRearms(base.copy(repeatMode = "WEEKLY", recurAt = now + 5L), now))
        assertTrue("a one-shot reminder has no recurrence alarm", callRearms(base.copy(recurAt = now + 5L), now).isEmpty())
        assertTrue("past occurrences never ring on restore", callRearms(base.copy(repeatMode = "WEEKLY", recurAt = now - 5L), now).isEmpty())
        assertEquals(listOf(AlarmScheduler.TYPE_CSNOOZE to now + 9L), callRearms(base.copy(snoozedUntil = now + 9L), now))
        assertTrue(callRearms(base.copy(repeatMode = "WEEKLY", recurAt = now + 5L, done = true), now).isEmpty())
        assertTrue(callRearms(base.copy(repeatMode = "WEEKLY", recurAt = now + 5L, deletedAt = now), now).isEmpty())
    }

    @Test fun aSettingsDocumentIsUsable_onlyAtTheCurrentSchemaAndWithContent() {
        assertTrue(settingsDocUsable(SyncRepo.SYNC_SCHEMA, "{}"))
        assertTrue(settingsDocUsable(SyncRepo.SYNC_SCHEMA + 1, "{}"))
        assertFalse("sync never adopts an older-schema document", settingsDocUsable(SyncRepo.SYNC_SCHEMA - 1, "{}"))
        assertFalse(settingsDocUsable(SyncRepo.SYNC_SCHEMA, null))
        assertFalse(settingsDocUsable(SyncRepo.SYNC_SCHEMA, "  "))
    }

    // ---------------------------------------------------------------- set-aside copies

    @Test fun setAsideFileNames_areFileSafe_andNeverLookLikeADailyBackup() {
        val zone = java.time.ZoneId.of("Asia/Kolkata")
        val at = java.time.ZonedDateTime.of(2026, 12, 1, 9, 5, 7, 0, zone).toInstant().toEpochMilli()
        assertEquals("set-aside-first.id_gmail.com-20261201-090507.json", setAsideFileName("First.ID@Gmail.com", at, zone))
        assertEquals("set-aside-no-account-20261201-090507.json", setAsideFileName(null, at, zone))
        val odd = setAsideFileName("a/b\\c:d*e?@x.y", at, zone)
        assertTrue(odd.none { it in "/\\:*?\"<>|@" })
        assertTrue(isSetAsideFile(odd))
        assertFalse(isSetAsideFile("remindly-data-20261201.json"))
        // the daily clean-up matches names starting "remindly-data-": a set-aside copy can never match
        assertFalse(setAsideFileName("remindly-data-@x.y", at, zone).startsWith("remindly-data-"))
    }

    @Test fun anyRecordCountsAsData_tombstonesIncluded() {
        assertFalse(blobHasData(SetAsideBlob()))
        assertTrue(blobHasData(SetAsideBlob(items = listOf(Item(id = 1, tab = Tab.TASKS, title = "x", deletedAt = 9L)))))
        assertTrue(blobHasData(SetAsideBlob(calls = listOf(CallReminder(id = 2, number = "1", source = CallSource.MANUAL)))))
        assertTrue(blobHasData(SetAsideBlob(shopLists = listOf(ShopList(id = 3, name = "Groceries")))))
        assertTrue(blobHasData(SetAsideBlob(taskLists = listOf(TaskList(id = 4, name = "Home")))))
        // preference-only groups are not records: a phone with only default groups is still empty
        assertFalse(blobHasData(SetAsideBlob(tasksGroups = listOf("Home"), learnTopics = listOf("Kotlin"))))
    }

    @Test fun countsLine_countsWhatIsLive() {
        val blob = SetAsideBlob(
            items = listOf(Item(id = 1, tab = Tab.TASKS, title = "a"), Item(id = 2, tab = Tab.SHOP, title = "b", deletedAt = 5L)),
            calls = listOf(CallReminder(id = 3, number = "1", source = CallSource.MANUAL)),
            shopLists = listOf(ShopList(id = 4, name = "G")), taskLists = listOf(TaskList(id = 5, name = "H"))
        )
        assertEquals("1 item, 1 call reminder and 2 lists", countsText(blob))
        assertEquals("0 items, 0 call reminders and 0 lists", countsText(SetAsideBlob()))
    }

    @Test fun restoringMerges_latestWins_andRemovesNothing() {
        data class R(val id: Long, val at: Long, val v: String)
        val merged = mergeLatest(
            current = listOf(R(1, 10, "mine"), R(2, 10, "mine")),
            incoming = listOf(R(1, 5, "older"), R(2, 20, "newer"), R(3, 1, "added")),
            id = { it.id }, stamp = { it.at }
        )
        assertEquals(listOf(R(1, 10, "mine"), R(2, 20, "newer"), R(3, 1, "added")), merged)
    }

    @Test fun emailAddresses_areShortenedForTheLog() {
        assertEquals("f…d@gmail.com", shortEmail("first.id@gmail.com"))
        assertEquals("a…@x.org", shortEmail("ab@x.org"))
        assertEquals("(no e-mail)", shortEmail(null))
        assertFalse(shortEmail("first.id@gmail.com").contains("first.id"))
    }

    // ---------------------------------------------------------------- the words of the sheets (design D2)

    private fun check(outcome: LoginOutcome, owner: String? = null) =
        LoginCheckResult(outcome, DeviceData.UNLINKED, CloudArea.EMPTY, "second.id@gmail.com", owner, "42 items, 6 call reminders and 3 lists")

    @Test fun sheetB_offersCopyOrBlank_andPreselectsNeither() {
        val c = check(LoginOutcome.ASK_COPY_OR_BLANK)
        assertEquals("This Google ID has no Remindly data yet", loginSheetTitle(c))
        assertEquals(listOf(LoginChoice.BACKUP_AND_MERGE, LoginChoice.SET_ASIDE_THEN_LINK), loginSheetOptions(c).map { it.first })
        assertEquals("Copy this phone's data in", loginSheetOptions(c)[0].second)
        assertEquals("Start blank", loginSheetOptions(c)[1].second)
        assertTrue(loginSheetBody(c).contains("42 items, 6 call reminders and 3 lists"))
        assertNull(preselectedChoice(c.outcome))
    }

    @Test fun sheetD_putsMergeFirst_andSheetF_putsKeepSeparateFirst() {
        val d = check(LoginOutcome.ASK_MERGE_OR_CLOUD_ONLY)
        assertEquals("This Google ID already has data", loginSheetTitle(d))
        assertEquals(preselectedChoice(d.outcome), loginSheetOptions(d).first().first)
        val f = check(LoginOutcome.STOP_OTHER_ACCOUNT, owner = "first.id@gmail.com")
        assertEquals("This phone's data belongs to first.id@gmail.com", loginSheetTitle(f))
        assertEquals(LoginChoice.SET_ASIDE_THEN_LINK, loginSheetOptions(f).first().first)
        assertEquals(preselectedChoice(f.outcome), loginSheetOptions(f).first().first)
        assertTrue(loginSheetOptions(f)[1].second.startsWith("Merge into second.id@gmail.com"))
        assertEquals("You signed in as second.id@gmail.com.", loginSheetBody(f))
    }

    @Test fun sheetG_hasNoDataChoice_andSaysNothingWasUploaded() {
        val g = check(LoginOutcome.CHECK_FAILED)
        assertEquals("Could not check this account", loginSheetTitle(g))
        assertTrue(loginSheetOptions(g).isEmpty())
        assertTrue(loginSheetBody(g).contains("Nothing was uploaded"))
    }

    @Test fun everyOfferedOption_isAnAllowedChoice() {
        LoginOutcome.values().forEach { o ->
            loginSheetOptions(check(o, owner = "first.id@gmail.com")).forEach { (choice, _, _) -> assertTrue("$o offers $choice", choice in allowedChoices(o)) }
        }
    }
}
