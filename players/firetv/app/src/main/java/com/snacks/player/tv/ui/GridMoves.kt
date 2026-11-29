package com.snacks.player.tv.ui

import androidx.compose.foundation.lazy.grid.LazyGridState
import androidx.compose.runtime.withFrameNanos
import androidx.compose.ui.Modifier
import androidx.compose.ui.focus.FocusEventModifierNode
import androidx.compose.ui.focus.FocusRequester
import androidx.compose.ui.focus.FocusRequesterModifierNode
import androidx.compose.ui.focus.FocusState
import androidx.compose.ui.focus.requestFocus
import androidx.compose.ui.node.ModifierNodeElement
import androidx.compose.ui.input.key.Key
import androidx.compose.ui.input.key.KeyEvent
import androidx.compose.ui.input.key.KeyEventType
import androidx.compose.ui.input.key.key
import androidx.compose.ui.input.key.type
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Job
import kotlinx.coroutines.launch

/**
 * A grid's lines of cards, by their indices in the grid, top to bottom (a line's cards left to right; headings and the
 * like are on no line).
 */
class GridLines(val lines: List<IntRange>) {
    /** The line the card at grid index [index] is on, or -1. */
    fun lineOf(index: Int): Int {
        var low = 0
        var high = lines.size - 1
        while (low <= high) {
            val middle = (low + high) / 2
            val line = lines[middle]
            when {
                index < line.first -> high = middle - 1
                index > line.last -> low = middle + 1
                else -> return middle
            }
        }
        return -1
    }

    /** The card on [line] in [column], or that line's last when it is shorter. */
    fun cardAt(line: Int, column: Int): Int = lines[line].let { it.first + minOf(column, it.last - it.first) }

    companion object {
        /** [count] cards from index 0, [columns] to a line. */
        fun even(count: Int, columns: Int) = GridLines((0 until count step columns).map { it until minOf(count, it + columns) })
    }
}

/**
 * A grid's Up and Down: one line a press, in the same column (a shorter line's last card), however fast the presses
 * come. The grid's own focus search, asked for a line not laid out yet (the last press's scroll still bringing it on),
 * laid out the next card only and took it: the first card of that line, another column. Here the card a line down (or up)
 * is known from [lines], and focus goes to it; a line not laid out yet holds the keys (HeldKeys) for the few frames the
 * running scroll takes to bring it on (or the grid is scrolled to it), so every later press acts from the card this one
 * reached. Up from the first line, and keys from anything but a card, go on as before. Past the last line, with more
 * cards to come ([more], a grid's next page), every Down moves or asks for them: the first waits for them (keys held, a
 * bounded while); once that wait has run out for the same cards, a Down asks again (keys not held) unless they are on
 * their way. With none to come, focus stays. Every hold ends: the card reached, the cards in or given up, or the grid
 * gone (its scope cancelled). Right on a line's last card stays on it ([atLineEnd]).
 */
class GridMoves(private val grid: LazyGridState, private val scope: CoroutineScope) {
    var lines = GridLines(emptyList())

    /** Whether this grid is the one on the screen, and whether focus is in it. */
    var active = true
    var inGrid = false

    /** The cards on the screen now, by grid index: how to ask each for focus (true: asked). */
    private val cards = HashMap<Int, () -> Boolean>()

    /** The card at [index] is on the screen ([ask]: how to ask it for focus), or has gone. */
    fun attach(index: Int, ask: () -> Boolean) {
        cards[index] = ask
    }

    fun detach(index: Int, ask: () -> Boolean) {
        if (cards[index] === ask) cards.remove(index)
    }

    /** The grid index now of the card with [key] (it may have moved since it took focus at [hint]). */
    var indexOf: (key: Any, hint: Int) -> Int? = { _, _ -> null }

    /** More cards to come past the last line (a grid's next page); asking for them; whether that is on its way; how many are in. */
    var more: () -> Boolean = { false }
    var askMore: () -> Unit = {}
    var asking: () -> Boolean = { false }
    var loaded: () -> Int = { 0 }

    /** Whether the last asking for more failed (asked again on the next press past the end). */
    var failed: () -> Boolean = { false }

    /** The grid's cards as they are now (a new value whenever cards come in or the grid is loaded again). */
    var cardsNow: () -> Any? = { null }

    /** The grid's first card's key (another grid loaded in its place meanwhile: a move waiting for more ends). */
    var firstKey: () -> Any? = { null }

    private var focusedIndex = -1
    private var focusedKey: Any? = null
    private var moving: Job? = null

    /** The card at [index] ([key]) took focus ([has]) or lost it. */
    fun focus(index: Int, key: Any, has: Boolean) {
        if (has) {
            focusedIndex = index
            focusedKey = key
        } else if (focusedKey == key) {
            focusedKey = null
        }
    }

    fun key(event: KeyEvent): Boolean {
        if (event.type != KeyEventType.KeyDown) return false
        if (event.key == Key.DirectionRight) return atLineEnd()
        val down = event.key == Key.DirectionDown
        if (!down && event.key != Key.DirectionUp) return false
        if (!active || !inGrid) return false
        val from = focusedKey?.let { indexOf(it, focusedIndex) } ?: return false
        // (A press while a move is on its way is kept at the activity meanwhile; one that comes anyway waits.)
        if (moving?.isActive == true) return true
        val line = lines.lineOf(from)
        if (line < 0) return false
        val column = from - lines.lines[line].first
        if (!down) {
            if (line == 0) return false
            go(lines.cardAt(line - 1, column))
        } else if (line + 1 < lines.lines.size) {
            go(lines.cardAt(line + 1, column))
        } else if (more()) {
            if (exhaustedOn == null || cardsNow() !== exhaustedOn) {
                nextCards(line, column)
            } else if (!asking()) {
                // Waited once already for these cards, and nothing is on its way now (the page failed after the wait, or
                // the server sent none): asked for again, keys not held; the next Down moves once it is in.
                askMore()
            }
            // (Otherwise the page asked for is still on its way: it is loading; the next Down moves once it is in.)
        }
        return true
    }

    /**
     * Right on the last card of its line (a short last line, a section's, or a full one's last column): nothing is to its
     * right, so focus stays, as at every far edge. (The grid's own focus search went on to whatever lay right of it
     * anywhere: the filter chips above a short last line.) Elsewhere Right goes to the next card, as before.
     */
    private fun atLineEnd(): Boolean {
        if (!active || !inGrid) return false
        val from = focusedKey?.let { indexOf(it, focusedIndex) } ?: return false
        val line = lines.lineOf(from)
        return line >= 0 && from == lines.lines[line].last
    }

    /**
     * The grid's cards when asking for more last brought none in time (none to come, or still on its way): not waited
     * for again while they are the same (any cards coming in, or the grid loaded again, ends it).
     */
    private var exhaustedOn: Any? = null

    private fun laidOut(index: Int): Boolean =
        cards[index] != null && grid.layoutInfo.visibleItemsInfo.any { it.index == index }

    private fun go(target: Int) {
        if (laidOut(target) && cards[target]?.invoke() == true) return
        moving = scope.launch(start = CoroutineStart.UNDISPATCHED) {
            HeldKeys.hold()
            try {
                arrive(target)
            } finally {
                HeldKeys.release()
            }
        }
    }

    /** Focus to [target] once its line is laid out: the running scroll brings it on within a few frames, else a scroll. */
    private suspend fun arrive(target: Int) {
        var frames = 0
        while (!laidOut(target) && frames++ < LINE_WAIT_FRAMES) withFrameNanos { }
        if (!laidOut(target)) {
            val line = lines.lineOf(target)
            grid.scrollToItem(if (line > 0) lines.lines[line - 1].first else 0)
            repeat(2) { withFrameNanos { } }
        }
        // (Focus gone from the grid meanwhile, by a Back: it stays where it went.)
        if (inGrid) cards[target]?.invoke()
    }

    /** Down past the last line with more to come: the cards asked for (if not on their way), waited for, then the move. */
    private fun nextCards(line: Int, column: Int) {
        moving = scope.launch(start = CoroutineStart.UNDISPATCHED) {
            HeldKeys.hold()
            try {
                val first = firstKey()
                val before = loaded()
                askMore()
                var frames = 0
                while (frames++ < MORE_WAIT_FRAMES) {
                    withFrameNanos { }
                    if (lines.lines.size > line + 1) break
                    // (In, and in the grid at its next frame; or asked for and ended without them.)
                    if (loaded() > before) continue
                    if (!asking() && frames > 2) break
                }
                // Nothing came: none to come (a server counting more than it sends), or not within the wait (the page
                // still on its way). The next Downs at the end stay put, as at the grid's end, until cards come in; a
                // page that failed is asked for again by the next.
                if (loaded() == before && !(failed() && !asking())) exhaustedOn = cardsNow()
                if (firstKey() != first || lines.lines.size <= line + 1) return@launch
                arrive(lines.cardAt(line + 1, column))
            } finally {
                HeldKeys.release()
            }
        }
    }

    private companion object {
        /** At most how many frames a move waits for its line to be laid out before the grid scrolls to it. */
        const val LINE_WAIT_FRAMES = 30

        /** At most how many frames Down past the last line waits for more cards. */
        const val MORE_WAIT_FRAMES = 150
    }
}

/**
 * A grid's card for its moves ([GridMoves]), at grid index [index] ([key]: what it shows): known to them while it is on
 * the screen, focus asked of it there, its taking and losing focus told. One node per card, in place of a requester, an
 * effect and a focus callback (timing builds, `gridrequesters`: those again, to compare).
 */
fun Modifier.gridCard(moves: GridMoves, index: Int, key: Any): Modifier = this then GridCardElement(moves, index, key)

private data class GridCardElement(val moves: GridMoves, val index: Int, val key: Any) : ModifierNodeElement<GridCardNode>() {
    override fun create() = GridCardNode(moves, index, key)

    override fun update(node: GridCardNode) = node.update(moves, index, key)
}

private class GridCardNode(private var moves: GridMoves, private var index: Int, private var key: Any) :
    Modifier.Node(), FocusRequesterModifierNode, FocusEventModifierNode {
    private val ask: () -> Boolean = { isAttached && requestFocus() }

    override fun onAttach() = moves.attach(index, ask)

    override fun onDetach() = moves.detach(index, ask)

    fun update(moves: GridMoves, index: Int, key: Any) {
        if (isAttached && (moves !== this.moves || index != this.index)) {
            this.moves.detach(this.index, ask)
            moves.attach(index, ask)
        }
        this.moves = moves
        this.index = index
        this.key = key
    }

    override fun onFocusEvent(focusState: FocusState) = moves.focus(index, key, focusState.hasFocus)
}
