'use strict';
// Quit flush: before the window closes, the renderer gets a `flush-request`
// event to send its final saves (DELETE /playback/sessions/{id}, pending state writes) while the
// proxy is still alive, and answers with flushDone(). Main waits at most `timeoutMs`.

function createFlushCoordinator({ send, timeoutMs = 3000 }) {
  let listening = false; // the renderer subscribed to shell events, so it can answer
  let pending = null;

  function request() {
    if (!listening) return Promise.resolve('skipped');
    if (pending) return pending.promise;
    let resolve;
    const promise = new Promise(done => { resolve = done; });
    const timer = setTimeout(() => finish('timeout'), timeoutMs);
    function finish(result) {
      clearTimeout(timer);
      if (pending && pending.promise === promise) pending = null;
      resolve(result);
    }
    pending = { promise, finish };
    try { send({ type: 'flush-request' }); } catch { finish('failed'); }
    return promise;
  }

  return {
    request,
    done() { if (pending) pending.finish('done'); },
    setListening(value) { listening = Boolean(value); },
  };
}

module.exports = { createFlushCoordinator };
