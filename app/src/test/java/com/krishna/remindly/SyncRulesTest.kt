package com.krishna.remindly

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * Issue #23 — the phone overwrote newer cloud records every time its process started. These pin the pure
 * rules Sync.kt now uploads by (SyncRules.kt): nothing before the server has been heard from, never over a
 * newer cloud copy, and an edit's stamp always above the copy it replaces. The Firestore listeners
 * themselves need a device and a backend: that part is a device check (DEVICE-CHECKLIST, section Z).
 */
class SyncRulesTest {

    private fun task(id: Long, title: String, stamp: Long, done: Boolean = false) =
        Item(id = id, tab = Tab.TASKS, title = title, createdAt = 500L, updatedAt = stamp, done = done)

    private fun stampOf(i: Item) = mergeStampOf(i.updatedAt, i.createdAt)
    private fun cloud(vararg items: Item) = items.map { CloudDoc(it.id, stampOf(it), it) }
    private fun CloudView<Item>.plan(local: List<Item>, startupPass: Boolean = false) =
        toPush(local, { it.id }, ::stampOf, startupPass).map { it.id }

    // ---------------------------------------------------------------- the decision

    @Test fun aNewerCloudCopyIsNeverOverwritten() {
        assertFalse(shouldPushRecord(localStamp = 1000, cloudStamp = 2000, sameAsCloud = false, startupPass = false))
        assertFalse(shouldPushRecord(localStamp = 1000, cloudStamp = 2000, sameAsCloud = false, startupPass = true))
    }

    @Test fun aRecordTheCloudLacks_orThatIsNewerHere_goesUp() {
        assertTrue(shouldPushRecord(1000, null, sameAsCloud = false, startupPass = false))
        assertTrue(shouldPushRecord(2001, 2000, sameAsCloud = false, startupPass = false))
        assertTrue(shouldPushRecord(2001, 2000, sameAsCloud = false, startupPass = true))
    }

    @Test fun anEqualStamp_goesUpOnlyAtStartup_andOnlyWhenTheContentDiffers() {
        assertFalse(shouldPushRecord(2000, 2000, sameAsCloud = true, startupPass = false))
        assertFalse(shouldPushRecord(2000, 2000, sameAsCloud = true, startupPass = true))
        assertFalse(shouldPushRecord(2000, 2000, sameAsCloud = false, startupPass = false))   // no echo of a record just applied
        assertTrue(shouldPushRecord(2000, 2000, sameAsCloud = false, startupPass = true))     // a repair made here without a new stamp
    }

    // ---------------------------------------------------------------- the stamp

    @Test fun anEditAlwaysOutranksTheCopyItReplaces() {
        assertEquals(5000L, nextMergeStamp(now = 5000, previous = 1000))    // normally: the clock
        assertEquals(9001L, nextMergeStamp(now = 5000, previous = 9000))    // the PC's clock was ahead of this phone
        assertEquals(5001L, nextMergeStamp(now = 5000, previous = 5000))    // two edits in the same millisecond
        assertEquals(5000L, nextMergeStamp(now = 5000, previous = 0))       // a new record
        assertEquals(Long.MAX_VALUE, nextMergeStamp(5000, Long.MAX_VALUE))  // never overflows
    }

    // ---------------------------------------------------------------- the view

    @Test fun nothingGoesUp_beforeTheServerHasBeenHeardFrom() {
        val view = CloudView<Item>()
        val local = listOf(task(1, "Pay electricity bill", 1000), task(2, "New on the phone", 3000))
        assertTrue(view.plan(local, startupPass = true).isEmpty())           // listeners not attached yet

        view.onSnapshot(cloud(task(1, "Pay electricity bill", 1000)))        // the OFFLINE CACHE answers first
        assertFalse(view.onSource(fromCache = true))
        assertFalse(view.serverSeen)
        assertTrue(view.plan(local).isEmpty())
        assertTrue(view.plan(local, startupPass = true).isEmpty())
    }

    /** The bug: the PC ticked task 1 (stamp 2000) while this phone's process was not running. */
    @Test fun aColdStart_noLongerPutsThePhonesOlderCopyBack() {
        val view = CloudView<Item>()
        var local = listOf(task(1, "Pay electricity bill", 1000))            // the phone's copy: open, stamp 1000

        // 1. process start: the cache still shows the phone's own last upload
        view.onSnapshot(cloud(task(1, "Pay electricity bill", 1000)))
        assertFalse(view.onSource(fromCache = true))
        assertTrue(view.plan(local).isEmpty())                               // (the old code uploaded everything here)

        // 2. the server answers with the PC's newer copy; Sync.applyItems adopts it (newer stamp wins)
        val fromPc = task(1, "Pay electricity bill", 2000, done = true)
        view.onSnapshot(cloud(fromPc))
        local = listOf(fromPc)
        assertTrue(view.onSource(fromCache = false))                         // → the one start-up pass

        // 3. the start-up pass has nothing to send: the PC's tick survives, in the cloud and on the phone
        assertTrue(view.plan(local, startupPass = true).isEmpty())
        assertTrue(local.single().done)
        assertFalse(view.onSource(fromCache = false))                        // the pass runs once per session
    }

    @Test fun anEditMadeOffline_goesUpOnceTheServerAnswers_unlessTheCloudMovedOnFurther() {
        val view = CloudView<Item>()
        val local = listOf(
            task(1, "Edited offline on the phone", 3000),                    // cloud has 1000 → goes up
            task(2, "Also edited offline", 3000),                            // the PC edited it later (4000) → must NOT go up
            task(3, "Created offline", 3100),                                // cloud has none → goes up
            task(4, "Untouched", 900)                                        // same as the cloud → stays
        )
        view.onSnapshot(cloud(task(1, "Old", 1000), task(2, "Edited on the PC", 4000), task(4, "Untouched", 900)))
        assertTrue(view.onSource(fromCache = false))

        assertEquals(listOf(1L, 3L), view.plan(local, startupPass = true))
    }

    @Test fun aRecordJustApplied_orJustSent_isNotSentAgain() {
        val view = CloudView<Item>()
        view.onSnapshot(emptyList())
        view.onSource(fromCache = false)

        val edited = task(5, "Buy milk", 7000)
        assertEquals(listOf(5L), view.plan(listOf(edited)))
        view.notePushed(5, 7000, edited)                                     // Sync.pushItems, before set()
        assertTrue(view.plan(listOf(edited)).isEmpty())
        assertEquals(7000L, view.stampOf(5))

        // a change arriving from the PC is adopted locally with the cloud's stamp: equal stamp → no echo
        val fromPc = task(5, "Buy oat milk", 8000)
        view.onSnapshot(cloud(fromPc))
        assertTrue(view.plan(listOf(fromPc)).isEmpty())
        // and a later edit here goes up
        assertEquals(listOf(5L), view.plan(listOf(fromPc.copy(title = "Buy soy milk", updatedAt = 8001))))
    }

    @Test fun aRepairWithoutANewStamp_goesUpOnce_inTheStartupPassOnly() {
        // TaskListStore.reconcile fills listId/group in WITHOUT a new stamp; the cloud copy still lacks them.
        val inCloud = task(6, "Call plumber", 2000)
        val repaired = inCloud.copy(listId = 77L, group = "Home")
        val view = CloudView<Item>()
        view.onSnapshot(cloud(inCloud))

        assertTrue(view.onSource(fromCache = false))
        assertEquals(listOf(6L), view.plan(listOf(repaired), startupPass = true))
        assertTrue(view.plan(listOf(repaired), startupPass = false).isEmpty())
        assertTrue(view.plan(listOf(inCloud), startupPass = true).isEmpty())  // identical: nothing to repair
    }

    @Test fun anOlderWritersDocument_isRewrittenOnceInTheCurrentSchema_butNeverWhenItIsNewer() {
        // Sync.listen stores record = null for a document written by an older sync schema.
        val view = CloudView<Item>()
        view.onSnapshot(listOf(CloudDoc<Item>(8, 2000, null), CloudDoc<Item>(9, 5000, null)))
        view.onSource(fromCache = false)

        val local = listOf(task(8, "Same stamp", 2000), task(9, "Older here", 4000))
        assertEquals(listOf(8L), view.plan(local, startupPass = true))
    }

    @Test fun legacyRecordsWithoutAStamp_compareByTheirCreationTime() {
        val legacy = Item(id = 10, tab = Tab.TASKS, title = "From v1.8", createdAt = 600L, updatedAt = 0L)
        val view = CloudView<Item>()
        view.onSnapshot(cloud(legacy))                                       // Sync.listen: max(envelope 0, createdAt 600)
        view.onSource(fromCache = false)
        assertEquals(600L, view.stampOf(10))
        assertTrue(view.plan(listOf(legacy), startupPass = true).isEmpty())
    }

    @Test fun signOut_forgetsTheCloud_andWaitsForTheServerAgain() {
        val view = CloudView<Item>()
        view.onSnapshot(cloud(task(1, "x", 1000)))
        view.onSource(fromCache = false)
        assertTrue(view.serverSeen)

        view.reset()

        assertFalse(view.serverSeen)
        assertNull(view.stampOf(1))
        assertTrue(view.plan(listOf(task(1, "x", 9000)), startupPass = true).isEmpty())
        view.onSnapshot(emptyList())
        assertTrue(view.onSource(fromCache = false))                         // a new session gets its own start-up pass
        assertEquals(listOf(1L), view.plan(listOf(task(1, "x", 9000)), startupPass = true))
    }
}
