// Classifies GET /libraries for onboarding and the "library preparing" banner. Pure, DOM-free.
//   'no-libraries'  nothing visible to this profile (none exist, or no access)
//   'preparing'     libraries exist, nothing browsable yet, a scan is running
//   'ready'         there is something to watch (a scan may still be running: banner)

/** Pure: classifies GET /libraries for onboarding (used by main.js and views/onboarding.js). */
export function libraryStatus(libraries) {
  const items = libraries?.items ?? [];
  if (!items.length) return { state: 'no-libraries', total: 0, scanning: false };
  let total = 0;
  let found = 0;
  let matched = 0;
  let scanning = false;
  for (const library of items) {
    const counts = library.itemCounts ?? {};
    total += (counts.movie ?? 0) + (counts.show ?? 0) + (counts.album ?? 0) + (counts.artist ?? 0);
    if (library.scan && library.scan.state && library.scan.state !== 'idle') {
      scanning = true;
      found += library.scan.itemsFound ?? 0;
      matched += library.scan.itemsMatched ?? 0;
    }
  }
  if (total === 0) return { state: scanning ? 'preparing' : 'no-libraries', total, scanning, found, matched };
  return { state: 'ready', total, scanning, found, matched };
}

