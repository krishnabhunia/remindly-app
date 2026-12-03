package com.krishna.remindly

/*
 * Issue #23 — the rules for what this device may upload to the cloud. Everything here is PURE
 * (no Android, no Firebase) so the unit tests run the real logic; Sync.kt and Stores.kt call it.
 *
 * What was wrong: every time the app's process started (the app opened, an alarm fired, the phone rebooted)
 * SyncRepo re-uploaded EVERY local record with set() and compared nothing — its "already sent" map lived in
 * memory only. A record changed on another device while this phone was not running was overwritten in the
 * cloud by the phone's older copy, and this phone never saw the change.
 *
 * The rule now: nothing is uploaded until a snapshot that is up to date with the SERVER has arrived, and
 * then only a record the cloud does not have, or whose copy here is newer than the cloud's.
 */

/**
 * The merge stamp for a record this device is changing now: the clock, but always above the stamp the
 * record already carries. An edit therefore outranks the version it was made from even when this phone's
 * clock is behind the device that wrote that version (otherwise the edit would lose to it everywhere).
 */
fun nextMergeStamp(now: Long, previous: Long): Long =
    if (previous >= now) (if (previous == Long.MAX_VALUE) previous else previous + 1L) else now

/** A record's merge stamp: its updatedAt, or — for a record older than merge stamps (v1.9) — when it was created. */
fun mergeStampOf(updatedAt: Long, createdAt: Long): Long = if (updatedAt > 0) updatedAt else createdAt

/**
 * May this device upload its copy of a record?
 *
 * @param localStamp   the local copy's merge stamp
 * @param cloudStamp   the cloud copy's merge stamp; null when the cloud has no copy
 * @param sameAsCloud  the local copy equals the cloud's copy, field for field
 * @param startupPass  the one pass made right after the first server snapshot of this session
 *
 * A NEWER cloud copy is never overwritten. An equal stamp with different content is a repair made here
 * without a new stamp (a list id filled in by a migration, a record from an older app version): it goes up
 * once, in the start-up pass — the only thing the old upload-everything behaviour was good for.
 */
fun shouldPushRecord(localStamp: Long, cloudStamp: Long?, sameAsCloud: Boolean, startupPass: Boolean): Boolean = when {
    cloudStamp == null -> true
    localStamp > cloudStamp -> true
    localStamp == cloudStamp -> startupPass && !sameAsCloud
    else -> false
}

/** One cloud document as a snapshot listener sees it. [record] is null when it could not be read as-is. */
data class CloudDoc<T : Any>(val id: Long, val stamp: Long, val record: T?)

/**
 * What the cloud holds for one collection, as its snapshot listener last reported it, and whether that
 * report has ever come from the server (rather than the offline cache) in this session.
 */
class CloudView<T : Any> {
    private val stamps = HashMap<Long, Long>()
    private val records = HashMap<Long, T>()

    /** True once a snapshot that is up to date with the server has arrived. Until then nothing is uploaded. */
    @Volatile
    var serverSeen: Boolean = false
        private set

    /** A snapshot's documents replace the view (a snapshot always lists the whole collection). */
    @Synchronized
    fun onSnapshot(docs: List<CloudDoc<T>>) {
        stamps.clear()
        records.clear()
        docs.forEach { d ->
            stamps[d.id] = d.stamp
            if (d.record != null) records[d.id] = d.record
        }
    }

    /**
     * Tell the view where a snapshot came from. Returns true exactly once per session: when the first
     * server-backed snapshot arrives — the moment for the start-up pass.
     */
    @Synchronized
    fun onSource(fromCache: Boolean): Boolean {
        if (fromCache || serverSeen) return false
        serverSeen = true
        return true
    }

    @Synchronized
    fun stampOf(id: Long): Long? = stamps[id]

    /** This device just sent [record]: the cloud is taken to hold it, so it is not sent again. */
    @Synchronized
    fun notePushed(id: Long, stamp: Long, record: T) {
        stamps[id] = stamp
        records[id] = record
    }

    /** Sign-out, sync switched off, another account: forget everything and wait for the server again. */
    @Synchronized
    fun reset() {
        stamps.clear()
        records.clear()
        serverSeen = false
    }

    /** The local records that may go up now. Empty until the server has been heard from. */
    @Synchronized
    fun toPush(local: List<T>, idOf: (T) -> Long, stampOf: (T) -> Long, startupPass: Boolean): List<T> {
        if (!serverSeen) return emptyList()
        return local.filter { rec ->
            val id = idOf(rec)
            shouldPushRecord(stampOf(rec), stamps[id], records[id] == rec, startupPass)
        }
    }
}
