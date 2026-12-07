package com.snacks.player.tv.ui

import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.neverEqualPolicy
import androidx.compose.runtime.snapshots.Snapshot
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.flow

/**
 * Compose's snapshotFlow, woken only by changes to what its own block read.
 *
 * Otherwise the same flow: [block] runs in a read-only snapshot and its value is sent; after a change to a state it read
 * is applied (several applied before it runs again: once), it runs again, and its value is sent when it differs.
 * Compose 1.7's snapshotFlow marks every state any snapshotFlow has read, and on every applied change to a marked state
 * (or to any SnapshotStateList or SnapshotStateMap) wakes every live snapshotFlow: a channel send, a coroutine resumed,
 * its reads checked. One state written in most frames of a move and read by one flow (the light's) so woke all of Home's
 * flows, about 59, in most frames. This one marks nothing and wakes only itself. (Timing builds' `snapshotflow`:
 * Compose's own again, for an A/B.)
 */
fun <T> snapshotChanges(block: () -> T): Flow<T> {
    if (com.snacks.player.tv.PerfSwitches.composeFlows) return androidx.compose.runtime.snapshotFlow(block)
    return flow {
        // What the block read when it last ran, and what it reads while it runs again: a change to any of these wakes it.
        val reads = HashSet<Any>()
        var running = false
        // (Changes applied while it runs: checked against what it read once the run ends.)
        val during = ArrayList<Set<Any>>()
        val readObserver: (Any) -> Unit = { state -> synchronized(reads) { reads.add(state) } }
        val applied = Channel<Unit>(Channel.CONFLATED)
        // (Registered before the first run, as snapshotFlow does, so no change between the two is missed. A change applied
        // while the block runs is kept, and wakes it once the run ends if the run read what it changed, as snapshotFlow
        // checks the changes queued meanwhile.)
        val watch = Snapshot.registerApplyObserver { changed, _ ->
            val woken = synchronized(reads) {
                if (running) during.add(changed)
                !running && reads.any { it in changed }
            }
            if (woken) applied.trySend(Unit)
        }
        fun run(): T {
            synchronized(reads) {
                reads.clear()
                running = true
            }
            try {
                val snapshot = Snapshot.takeSnapshot(readObserver)
                try {
                    return snapshot.enter(block)
                } finally {
                    snapshot.dispose()
                }
            } finally {
                val late = synchronized(reads) {
                    running = false
                    val read = during.any { changed -> reads.any { it in changed } }
                    during.clear()
                    read
                }
                if (late) applied.trySend(Unit)
            }
        }
        try {
            var last = run()
            emit(last)
            while (true) {
                applied.receive()
                val next = run()
                if (next != last) {
                    last = next
                    emit(next)
                }
            }
        } finally {
            watch.dispose()
        }
    }
}

/**
 * A list read and changed as a SnapshotStateList is, kept in one MutableState (a new list on each change). Compose 1.7
 * wakes every live snapshotFlow on any change to any SnapshotStateList (it cannot tell whether one ever read it); a
 * change to this list wakes only the flows that read it. Reading it ([size], [get], iterating) is a read of its state;
 * changing it is not. (Timing builds' `snapshotflow`: a SnapshotStateList inside, as before.)
 */
class SnapshotList<T> : AbstractMutableList<T>() {
    private val before = if (com.snacks.player.tv.PerfSwitches.composeFlows) mutableStateListOf<T>() else null
    private val held = mutableStateOf(emptyList<T>(), neverEqualPolicy())

    private fun now(): List<T> = Snapshot.withoutReadObservation { held.value }

    override val size: Int get() = before?.size ?: held.value.size

    override fun get(index: Int): T = if (before != null) before[index] else held.value[index]

    override fun add(index: Int, element: T) {
        if (before != null) return before.add(index, element)
        held.value = now().toMutableList().apply { add(index, element) }
    }

    override fun removeAt(index: Int): T {
        if (before != null) return before.removeAt(index)
        val was = now()
        held.value = was.toMutableList().apply { removeAt(index) }
        return was[index]
    }

    override fun set(index: Int, element: T): T {
        if (before != null) return before.set(index, element)
        val was = now()
        held.value = was.toMutableList().apply { set(index, element) }
        return was[index]
    }
}
