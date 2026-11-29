// Loads the vendored hls.js classic build once (it sets globalThis.Hls; proven over snacks:// in
// Electron by B1/B2) and returns the constructor. Only the player imports this, on first play.

let hlsPromise = null;

export function loadHls() {
  hlsPromise ??= import('../../vendor/hls.min.js').then(() => {
    if (typeof globalThis.Hls !== 'function') throw new Error('hls.js failed to load');
    return globalThis.Hls;
  }).catch((error) => {
    hlsPromise = null; // allow a retry (e.g. after a transient load failure)
    throw error;
  });
  return hlsPromise;
}
