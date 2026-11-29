// Quality choices (the Player API's quality rules: Auto = hls.js ABR with the custom controller; a rung = a
// client-side level lock; "Original" missing from the master, or a lower rung the server has not
// listed, = PATCH {quality}). DOM-free, unit-tested.
//
// Every picture is grouped by its ladder class (480/720/1080/2160, and 4320 above that), the server's
// one quality rule (its QualityClass): the height of the smallest standard 16:9 box (854×480,
// 1280×720, 1920×1080, 3840×2160) that holds its displayed size. From the 1080 box up, a picture of
// the box's height that is wider still belongs to it (2560×1080 is 1080, 4096×1716 is 2160); below it,
// a wider one is the next box's (1920×696 is 1080, 1024×436 is 720). That applies alike to
//   a rung       its id is its actual height and each rung is the source's display shape fitted into
//                its box, so a 2.39:1 film's 1080p rung is "804" (1920×804) and its 720p rung
//                "536"; its width comes from the master (hls.js level RESOLUTION), else its height and
//                the source's aspect; the server's `variants[].quality` wins when it sends one.
//   the Original by the same box rule (its width from the master's RESOLUTION, else the played
//                version's video size, else its height and the source's aspect): the server keeps the
//                Original for a numeric quality exactly when its class is at or below it, so a
//                1920×696 Original is 1080p and a 2560×1440 one 2160.
//   the source   (no Original in the session) the class of its size; its transcoded rungs reach at most
//                the 1080 box, so lower rungs are offered only up to 1080.

const LADDER = ['2160', '1080', '720', '480'];
// The server's standard boxes [height, width], smallest first (QualityClass.Boxes).
const BOXES = [[480, 854], [720, 1280], [1080, 1920], [2160, 3840]];
const TOP_RUNG_CLASS = 1080; // transcoded rungs never exceed the 1080 box (TranscodeRungPlanner.MaxRungHeight)
const ABOVE_TOP_BOX = 4320; // taller than the 2160 box (8K)
// Rung sizes are rounded to even numbers, and a width rebuilt from height × aspect is off by a few
// pixels more; 1 % absorbs that (the boxes are ≥ 50 % apart).
const SLACK = 1.01;

const isOriginal = (variant) => variant?.id === 'orig';
const isHeight = (value) => LADDER.includes(String(value));

/**
 * Ladder class of a width × height picture (as displayed; width unknown = 16:9): the height of the
 * smallest standard box that holds it, with one line and 1 % of the width of slack. From the 1080 box
 * up, a picture no taller than the box stays in it however wide it is; above 2160 lines it is 4320.
 */
export function classOfSize(width, height) {
  const h = Number(height) || 0;
  if (h <= 0) return null;
  const w = Number(width) > 0 ? Number(width) : Math.round((h * 16) / 9);
  for (const [boxHeight, boxWidth] of BOXES) {
    if (h <= boxHeight + 1 && (w <= boxWidth * SLACK || boxHeight >= TOP_RUNG_CLASS)) return boxHeight;
  }
  return ABOVE_TOP_BOX;
}

/** Session variants with each rung's width from the parsed master (levels: [{ variantId, width }]). */
export function withLevelWidths(variants, levels = []) {
  const list = Array.isArray(variants) ? variants : [];
  if (!levels?.length) return list;
  const widths = new Map(levels.filter((level) => Number(level.width) > 0).map((level) => [level.variantId, Number(level.width)]));
  return list.map((variant) => (widths.has(variant.id) && !(variant.width > 0) ? { ...variant, width: widths.get(variant.id) } : variant));
}

/**
 * Display aspect of the source: a rung's size from the master (rungs keep the display shape), else the
 * Original's, else the played version's video size, else 16:9.
 */
export function sourceAspect(variants, item = null, versionId = null) {
  const list = Array.isArray(variants) ? variants : [];
  const sized = (variant) => Number(variant.width) > 0 && Number(variant.height) > 0;
  const shaped = list.find((variant) => !isOriginal(variant) && sized(variant)) ?? list.find(sized);
  if (shaped) return shaped.width / shaped.height;
  const video = item?.versions?.find((entry) => entry.id === versionId)?.video;
  if (Number(video?.width) > 0 && Number(video?.height) > 0) return video.width / video.height;
  return 16 / 9;
}

/**
 * Ladder class (a number) of a session variant: a rung's server `quality` when sent, else the box rule
 * on its size (the width from the master, else its height × the source's aspect) — the Original too.
 */
export function variantClass(variant, aspect = 16 / 9) {
  if (!isOriginal(variant) && isHeight(variant?.quality)) return Number(variant.quality);
  const height = Number(variant?.height) || 0;
  if (!height) return null;
  return classOfSize(Number(variant.width) > 0 ? variant.width : Math.round(height * aspect), height);
}

/** Short label of a variant: "Original", or its class ("1080p" for an 804-line scope rung). */
export function variantLabel(variant, aspect = 16 / 9) {
  if (!variant) return null;
  if (isOriginal(variant)) return 'Original';
  const rungClass = variantClass(variant, aspect);
  return rungClass ? `${rungClass}p` : variant.label ?? null;
}

/**
 * The session variant a quality preference maps to, or null (= Auto).
 *   'original'  → the copy rung ('orig') when the master has it
 *   '1080' etc. → the rung of that class, else the best class below it (Original counts when its
 *                 class is not above, e.g. a 1080p source has no separate 1080 rung)
 */
export function variantForQuality(variants, quality, aspect = 16 / 9) {
  const list = Array.isArray(variants) ? variants : [];
  if (!quality || quality === 'auto') return null;
  if (quality === 'original') return list.find(isOriginal)?.id ?? null;
  const target = Number(quality);
  if (!Number.isFinite(target)) return null;
  const fitting = list
    .map((variant) => ({ variant, rungClass: variantClass(variant, aspect) }))
    .filter((entry) => entry.rungClass !== null && entry.rungClass <= target)
    .sort((a, b) => b.rungClass - a.rungClass || (isOriginal(a.variant) ? -1 : isOriginal(b.variant) ? 1 : 0) || Number(b.variant.bitrate) - Number(a.variant.bitrate));
  return fitting[0]?.variant.id ?? null;
}

/** The `quality` value to send when recreating a session that had `variantId` locked: its class. */
export function qualityForVariant(variants, variantId, aspect = 16 / 9) {
  if (!variantId) return 'auto';
  if (variantId === 'orig') return 'original';
  const variant = (variants ?? []).find((entry) => entry.id === variantId);
  const rungClass = variantClass(variant, aspect);
  return rungClass ? String(rungClass) : 'auto';
}

/** "1.2 Mb/s" / "850 kb/s" for the cap row. */
export function capLabel(bitsPerSecond) {
  const value = Number(bitsPerSecond) || 0;
  if (value >= 1_000_000) return `${(Math.round(value / 100_000) / 10).toString()} Mb/s`;
  return `${Math.max(1, Math.round(value / 1000))} kb/s`;
}

/**
 * Picture-in-Picture: the hls.js level index to cap Auto at for a window `deviceHeight` device pixels tall —
 * the smallest rung at least that tall (of several that tall, the last: hls.js caps by index, levels by bitrate), or -1
 * (no cap) when no rung is that tall or the height is unknown. levels: hls.js levels ({ height, bitrate }).
 */
export function pipCapLevel(levels, deviceHeight) {
  const need = Number(deviceHeight) || 0;
  const list = Array.isArray(levels) ? levels : [];
  if (!(need > 0) || !list.length) return -1;
  let height = Infinity;
  for (const level of list) {
    const tall = Number(level?.height) || 0;
    if (tall >= need && tall < height) height = tall;
  }
  if (!Number.isFinite(height)) return -1;
  let cap = -1;
  list.forEach((level, index) => {
    if ((Number(level?.height) || 0) === height) cap = Math.max(cap, index);
  });
  // A cap at the top level caps nothing.
  return cap >= list.length - 1 ? -1 : cap;
}

/** Menu entries: the rungs from the session, Original first, then by class (best first). */
export function qualityOptions(variants, aspect = 16 / 9) {
  return [...(variants ?? [])]
    .map((variant) => ({ variant, rungClass: variantClass(variant, aspect) ?? 0 }))
    .sort((a, b) => (isOriginal(b.variant) - isOriginal(a.variant)) || b.rungClass - a.rungClass
      || Number(b.variant.height) - Number(a.variant.height) || Number(b.variant.bitrate) - Number(a.variant.bitrate))
    .map(({ variant, rungClass }) => ({
      id: variant.id,
      label: isOriginal(variant) ? variant.label ?? 'Original' : rungClass ? `${rungClass}p` : variant.label,
      bitrate: variant.bitrate,
      height: variant.height,
      rungClass,
      original: isOriginal(variant),
    }));
}

/** Short label for the Auto entry, e.g. "Auto · 720p". */
export function autoLabel(variants, playingVariantId, aspect = 16 / 9) {
  const playing = (variants ?? []).find((variant) => variant.id === playingVariantId);
  if (!playing) return 'Auto';
  return `Auto · ${variantLabel(playing, aspect)}`;
}

/** The source's height: the played version's video height when known, else the tallest variant. */
export function sourceHeightOf(session, item = null) {
  const version = item?.versions?.find((entry) => entry.id === session?.versionId);
  const fromVersion = Number(version?.video?.height) || 0;
  const fromVariants = Math.max(0, ...(session?.variants ?? []).map((variant) => Number(variant.height) || 0));
  return Math.max(fromVersion, fromVariants);
}

/**
 * The source's ladder class, which a quality below it caps: the box rule on its size. The height is
 * sourceHeight (optional), else the Original's, else the played version's video height; the width is
 * the Original's from the master (RESOLUTION), else the version's video width (when it is that
 * picture), else the height × the source's aspect. Without any height: the best class the session lists.
 */
export function sourceClassOf(session, item = null, levels = [], sourceHeight = null) {
  const variants = withLevelWidths(session?.variants, levels);
  const original = variants.find(isOriginal);
  const video = item?.versions?.find((entry) => entry.id === session?.versionId)?.video;
  const aspect = sourceAspect(variants, item, session?.versionId);
  const height = Number(sourceHeight) > 0 ? Number(sourceHeight) : Number(original?.height) > 0 ? Number(original.height) : Number(video?.height) || 0;
  if (!height) return Math.max(0, ...variants.map((variant) => variantClass(variant, aspect) ?? 0));
  const width = Number(sourceHeight) > 0 ? 0
    : original && Number(original.width) > 0 ? Number(original.width)
      : Number(video?.width) > 0 && Number(video?.height) === height ? Number(video.width) : 0;
  return classOfSize(width || Math.round(height * aspect), height);
}

/**
 * Lower rungs the server can make on request: ladder classes below the source's, up to the 1080 box
 * (no rung is ever taller), that the session does not list yet (whatever their ids). A full ladder
 * (every permitted rung in the master) leaves nothing here; a Direct Play or Direct Stream session with
 * a short ladder offers the rest as a PATCH {quality}.
 */
export function requestableRungs(variants, sourceClass, aspect = 16 / 9) {
  const listed = new Set((variants ?? []).filter((variant) => !isOriginal(variant)).map((variant) => variantClass(variant, aspect)));
  return LADDER.filter((height) => Number(height) < sourceClass && Number(height) <= TOP_RUNG_CLASS && !listed.has(Number(height)));
}

/**
 * Rows of the Quality panel, best first:
 *   { key, label, hint, checked, action: { type: 'auto' | 'lock' | 'patch' | 'uncap', value } }
 * quality: the controller's { auto, locked, requested, cap } — `cap`: a slow-link bitrate cap (a row that lifts it);
 * `requested` is the quality the session was
 * created or patched with; a class there below the source's means the server capped the ladder, so
 * Auto and Original go back to the server (PATCH) instead of only unlocking hls.js.
 * levels: hls.js levels ({ variantId, width }) for exact rung shapes; item: for the source's size.
 * sourceHeight (optional) overrides the source's height (sourceClassOf).
 * removed: variant ids a `no_encoder` answer took out of the session: no row (no encoder online makes them),
 * and their class is not offered as a PATCH either (the same encoders would be asked).
 */
export function qualityMenu({ session, item = null, levels = [], sourceHeight, quality = {}, playing = null, removed = [] } = {}) {
  const listed = withLevelWidths(session?.variants, levels);
  const gone = new Set(removed ?? []);
  const variants = listed.filter((variant) => !gone.has(variant.id));
  const aspect = sourceAspect(variants, item, session?.versionId);
  const sourceClass = sourceClassOf(session, item, levels, sourceHeight);
  const rows = [];
  const capped = isHeight(quality.requested) && Number(quality.requested) < sourceClass;
  // The bitrate cap the player asked for on a slow link (stall-model.js): first, and selecting it lifts the cap.
  if (Number(quality.cap) > 0) {
    rows.push({ key: 'q-cap', label: `Limited to ${capLabel(quality.cap)}`, hint: 'For your connection · Select to remove', checked: false, action: { type: 'uncap', value: null } });
  }
  if (session?.method === 'directPlay') {
    rows.push({ key: 'q-orig', label: variants.find(isOriginal)?.label ?? 'Original', hint: 'The file as it is', checked: true, action: null });
  } else {
    rows.push({
      key: 'q-auto',
      label: autoLabel(variants, playing, aspect),
      // One variant (an HDR Original listed alone, or one rung under a slow-link cap): Auto has nothing to adjust
      // between.
      hint: capped ? 'Restarts the stream' : variants.length <= 1 ? (variants.some(isOriginal) ? 'Original only' : 'One quality only') : 'Adjusts to your network',
      checked: Boolean(quality.auto) && !capped,
      action: { type: capped ? 'patch' : 'auto', value: 'auto' },
    });
    if (!variants.some(isOriginal)) rows.push({ key: 'q-original', label: 'Original', hint: 'Restarts the stream', checked: false, action: { type: 'patch', value: 'original' } });
    for (const option of qualityOptions(variants, aspect)) {
      rows.push({
        key: `q-${option.id}`,
        label: option.label,
        bitrate: option.bitrate,
        checked: !quality.auto && quality.locked === option.id,
        action: { type: 'lock', value: option.id },
      });
    }
  }
  for (const height of requestableRungs(listed, sourceClass, aspect)) {
    rows.push({ key: `q-get-${height}`, label: `${height}p`, hint: 'Transcoded', checked: false, action: { type: 'patch', value: height } });
  }
  return rows;
}
