// State-preserving DOM moves. DOM-free logic (tests/renderer/dom-move.test.mjs).
//
// lit's repeat() reorders keyed items with insertBefore(), which removes and re-inserts the nodes: a focused tile
// loses focus for a frame (focus.js recovers it), and CSS transitions and running animations on the moved subtree
// restart. Element.moveBefore() (Chromium 133+, so Electron 43) moves a connected node atomically, keeping focus,
// animations, transitions and iframe/video state. render.js routes repeat()'s moves through moveOrInsert().
//
//   moveOrInsert(container, node, ref, insert)   → node   moveBefore when both sides allow it, else insert()

/**
 * Inserts `node` before `ref` in `container`: a move of a node already inside a connected container uses
 * moveBefore() (state kept); a new node, a detached tree or a refused move uses `insert` (insertBefore).
 */
export function moveOrInsert(container, node, ref, insert) {
  if (node?.parentNode === container && container.isConnected && typeof container.moveBefore === 'function') {
    try {
      container.moveBefore(node, ref ?? null);
      return node;
    } catch {
      /* not movable here (another root, an unsupported node type): a plain insert below */
    }
  }
  return insert.call(container, node, ref ?? null);
}
