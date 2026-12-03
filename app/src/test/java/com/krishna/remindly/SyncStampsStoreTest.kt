package com.krishna.remindly

import android.content.Context
import androidx.test.core.app.ApplicationProvider
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RobolectricTestRunner
import org.robolectric.annotation.Config
import java.io.File

/**
 * Issue #23, the store side: an edit made on this phone must be the NEWER copy on every device, also when
 * the record was last changed by a device whose clock is ahead (a PC two minutes fast). Without that the
 * edit was stamped "now", lost to the older copy by its stamp, and the phone's change was undone.
 */
@RunWith(RobolectricTestRunner::class)
@Config(sdk = [28])
class SyncStampsStoreTest {

    private lateinit var context: Context
    private val ahead get() = System.currentTimeMillis() + 120_000L      // stamped by a device 2 min ahead

    @Before
    fun setup() {
        context = ApplicationProvider.getApplicationContext()
        listOf("items.json", "places.json", "calls.json", "shops.json", "settings.json")
            .forEach { File(context.filesDir, it).delete() }
        Stores.init(context)
        ItemStore.replaceAll(emptyList())
        CallStore.replaceAll(emptyList())
        PlaceStore.replaceAll(emptyList())
        ShopStore.replaceAll(emptyList())
    }

    @Test fun tickingATaskLastChangedByAFasterClock_isStillTheNewerCopy() {
        val fromPc = Item(id = 1L, tab = Tab.TASKS, title = "Pay electricity bill", updatedAt = ahead)
        ItemStore.replaceAll(listOf(fromPc))                              // as SyncRepo.applyItems stores it

        ItemStore.upsert(fromPc.copy(done = true, doneAt = System.currentTimeMillis()))

        val saved = ItemStore.get(1L)!!
        assertTrue(saved.done)
        assertTrue("the phone's edit must outrank the copy it replaces", saved.updatedAt > fromPc.updatedAt)
        // …so the upload rule sends it (before: stamp = now < the cloud's stamp → the tick was lost)
        assertTrue(shouldPushRecord(saved.updatedAt, fromPc.updatedAt, sameAsCloud = false, startupPass = false))
        ItemStore.load()
        assertEquals(saved.updatedAt, ItemStore.get(1L)!!.updatedAt)      // and it survives a restart
    }

    @Test fun anOrdinaryEdit_andANewRecord_areStampedWithTheClock() {
        val before = System.currentTimeMillis()
        ItemStore.upsert(Item(id = 2L, tab = Tab.TASKS, title = "New", updatedAt = 0L))
        val created = ItemStore.get(2L)!!.updatedAt
        assertTrue(created >= before && created <= System.currentTimeMillis())

        ItemStore.replaceAll(listOf(Item(id = 3L, tab = Tab.TASKS, title = "Old", updatedAt = before - 86_400_000L)))
        ItemStore.upsert(ItemStore.get(3L)!!.copy(title = "Edited"))
        val edited = ItemStore.get(3L)!!.updatedAt
        assertTrue(edited >= before && edited <= System.currentTimeMillis())
    }

    @Test fun aBulkChange_stampsEachRecordAboveItsOwnPreviousCopy() {
        val fast = ahead
        ItemStore.replaceAll(listOf(
            Item(id = 4L, tab = Tab.SHOP, title = "Milk", updatedAt = fast),
            Item(id = 5L, tab = Tab.SHOP, title = "Bread", updatedAt = 1_000L)
        ))
        val before = System.currentTimeMillis()

        ItemStore.upsertAll(ItemStore.items.value.map { it.copy(group = "Groceries") })

        assertEquals(fast + 1, ItemStore.get(4L)!!.updatedAt)
        assertTrue(ItemStore.get(5L)!!.updatedAt >= before)
    }

    @Test fun callsPlacesAndShops_followTheSameRule() {
        val fast = ahead
        CallStore.replaceAll(listOf(CallReminder(id = 6L, number = "+911234567890", source = CallSource.MANUAL, updatedAt = fast)))
        CallStore.upsert(CallStore.get(6L)!!.copy(note = "after lunch"))
        assertEquals(fast + 1, CallStore.get(6L)!!.updatedAt)

        PlaceStore.replaceAll(listOf(GeoPlace(id = 7L, name = "Home", lat = 18.5, lng = 73.9, radius = 150f,
            trigger = TriggerType.ARRIVE, updatedAt = fast)))
        PlaceStore.upsert(PlaceStore.get(7L)!!.copy(name = "Home (new)"))
        assertEquals(fast + 1, PlaceStore.get(7L)!!.updatedAt)

        ShopStore.replaceAll(listOf(
            Shop(id = 8L, name = "D-Mart", isDefault = true, updatedAt = fast),
            Shop(id = 9L, name = "Local store", updatedAt = fast)
        ))
        ShopStore.upsert(ShopStore.get(9L)!!.copy(isDefault = true))      // promoting one demotes the other
        assertEquals(fast + 1, ShopStore.get(9L)!!.updatedAt)
        assertFalse(ShopStore.get(8L)!!.isDefault)
        assertEquals(fast + 1, ShopStore.get(8L)!!.updatedAt)             // the demotion is an edit too
    }
}
