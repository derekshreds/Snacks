package com.snacks.player.tv.ui.home

import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp

/**
 * The Home stage's geometry on a 960 × 540 dp screen (1920 × 1080 px). The hero is a fixed box from [RAISE] above the top
 * bar's foot (it never shrinks or moves); the rail of rows starts at its foot. The current row settles at one height whatever its
 * kind ([PIVOT]): its heading under the rail's soft top edge, its tiles under that, and the next row's heading and the
 * tops of its tiles below it, so there is always a sign of more below. Pure: unit-tested.
 */
object HomeFit {
    /** The hero's box: the logo (or name), facts, reason, progress, overview and people, set at its foot. */
    val HERO = 232.dp
    /** The rail's soft top edge: rows rolling up out of the rail fade into it, never cut. */
    val RAIL_FADE = 12.dp
    /** The rail's soft foot: the row below softens into the screen's bottom edge. */
    val RAIL_FOOT_FADE = 8.dp
    /** A row's heading line. */
    val ROW_HEADER = 22.dp
    /** Above a row's tiles: room for the current tile's rise. */
    val ROW_PAD_TOP = 8.dp
    /** Below a row's tiles (the current tile's shadow falls over the gap below). */
    val ROW_PAD_BOTTOM = 2.dp
    /** Between one row and the next row's heading. */
    val ROW_GAP = 10.dp
    /** Where the current row's tiles settle, below the rail's top: its soft edge, the heading and the rise room. */
    val PIVOT = RAIL_FADE + ROW_HEADER + ROW_PAD_TOP
    /** Above the stage's buttons when they show (under the hero), and the room they take: the rail moves down by it. */
    val ACTIONS_GAP = 10.dp
    val ACTIONS_BUTTONS = 29.dp
    val ACTIONS_ROOM = ACTIONS_GAP + ACTIONS_BUTTONS
    /** The current tile always ends at least this far above the screen's foot. */
    val SAFE_BOTTOM = 27.dp
    /** How far Home's stage (the hero's box and the rail, together) sits up into the top bar's place: the bar slides away
     *  while focus is in the rows, and the room shows the tops of the next row's cards. Kept small enough that, with the
     *  bar showing, the tallest hero still starts [BAR_CLEARANCE] below the bar's pills. */
    val RAISE = 24.dp
    /** About the height of a tab page's header (its title and filter bar) over its grid. */
    val PAGE_HEADER = 56.dp
    /** The tallest hero content, as measured on the TV (Spirited Away: logo, facts, time left, progress and two lines of
     *  overview, 160 px to 564 px at 1080p); its top sits at HERO - HERO_FULL in the hero's box. */
    val HERO_FULL = 202.dp
    /** The least room between the top bar's pills and the hero's content when the bar shows. */
    val BAR_CLEARANCE = 16.dp

    enum class Kind(val width: Dp, val height: Dp) {
        /** Continue watching: 400 × 225 px. */
        Landscape(200.dp, 112.5.dp),
        /** Films and shows: 232 × 348 px. */
        Poster(116.dp, 174.dp),
        /** Albums and artists: 348 × 348 px. */
        Square(174.dp, 174.dp),
    }

    fun kindOf(rowKind: String, firstItemType: String?): Kind = when {
        rowKind == "continue" -> Kind.Landscape
        firstItemType == "album" || firstItemType == "artist" || firstItemType == "track" -> Kind.Square
        else -> Kind.Poster
    }

    /** A row's full height: its heading, then its tiles at their current (largest) size with room for the rise. */
    fun rowHeight(kind: Kind): Dp = ROW_HEADER + ROW_PAD_TOP + kind.height + ROW_PAD_BOTTOM

    /** Where a current row of [kind] lies on screen, in dp from the top, for a rail starting at [railTop]. */
    data class Placement(val heading: Dp, val tileTop: Dp, val tileBottom: Dp, val nextHeading: Dp, val nextTileTop: Dp)

    fun placement(railTop: Dp, kind: Kind): Placement {
        val tileTop = railTop + PIVOT
        val tileBottom = tileTop + kind.height
        val nextHeading = tileBottom + ROW_PAD_BOTTOM + ROW_GAP
        return Placement(tileTop - ROW_PAD_TOP - ROW_HEADER, tileTop, tileBottom, nextHeading, nextHeading + ROW_HEADER + ROW_PAD_TOP)
    }
}

/**
 * Home's page: the top bar, composed first and always in this one place, then either the stage (Home's tab with its rows)
 * or the tab's own page. Because the bar never moves in the tree, a tab chosen in it keeps focus while the page below
 * changes. The stage starts [HomeFit.RAISE] above the bar's foot (the hero's box and the rail raised together, the rail
 * still running to the screen's foot), and the bar draws over it; a tab's own page starts at the bar's foot.
 */
@androidx.compose.runtime.Composable
internal fun HomeLayout(
    bar: @androidx.compose.runtime.Composable () -> Unit,
    stage: (@androidx.compose.runtime.Composable androidx.compose.foundation.layout.ColumnScope.() -> Unit)?,
    page: @androidx.compose.runtime.Composable androidx.compose.foundation.layout.ColumnScope.() -> Unit,
    /** (Timing builds, `tabahead`:) content composed and measured where a tab's grid would be, never placed or drawn. */
    ahead: (@androidx.compose.runtime.Composable () -> Unit)? = null,
) {
    val raised = stage != null
    androidx.compose.ui.layout.Layout(
        content = {
            androidx.compose.foundation.layout.Box { bar() }
            androidx.compose.foundation.layout.Column(androidx.compose.ui.Modifier.fillMaxSize()) { if (stage != null) stage() else page() }
            if (ahead != null) androidx.compose.foundation.layout.Box { ahead() }
        },
        modifier = androidx.compose.ui.Modifier.fillMaxSize(),
    ) { measurables, constraints ->
        val width = constraints.maxWidth
        val height = constraints.maxHeight
        val barPlaced = measurables[0].measure(constraints.copy(minWidth = 0, minHeight = 0))
        val raise = if (com.snacks.player.tv.PerfSwitches.raise0) 0 else HomeFit.RAISE.roundToPx()
        val top = if (raised) (barPlaced.height - raise).coerceAtLeast(0) else barPlaced.height
        // Measured only (its lists compose what a screenful shows), at about the grid's size under a page's header.
        measurables.getOrNull(2)?.measure(
            androidx.compose.ui.unit.Constraints.fixed(width, (height - barPlaced.height - HomeFit.PAGE_HEADER.roundToPx()).coerceAtLeast(0)),
        )
        val body = measurables[1].measure(androidx.compose.ui.unit.Constraints.fixed(width, (height - top).coerceAtLeast(0)))
        layout(width, height) {
            body.place(0, top)
            barPlaced.place(0, 0, zIndex = 1f)
        }
    }
}
