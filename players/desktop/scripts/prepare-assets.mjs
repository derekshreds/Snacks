// Copies browser runtimes into the renderer (served at snacks://app/vendor/…).
import { mkdir, copyFile, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import path from 'node:path';

const root = fileURLToPath(new URL('..', import.meta.url));
const modules = path.join(root, 'node_modules');

// ── renderer/vendor (new player UI) ────────────────────────────────────────────────────────
// hls.js: only the classic build the player loads (vendor/hls.min.js through renderer/js/player/hls-loader.js; it sets
// globalThis.Hls and runs its transmuxer in an inline blob: worker, so no workerPath file is needed). The
// ESM build, a second classic copy and the worker file under vendor/hls.js/ are never loaded, so they are not copied
// (≈ 1.3 MB per installer).
// lit-html: production ESM files at the package root and in directives/, layout preserved so
// their relative imports resolve; development/ and node/ builds are skipped.
const vendor = path.join(root, 'renderer', 'vendor');

async function copyInto(directory, files) {
  await mkdir(directory, { recursive: true });
  await Promise.all(files.map(([from, name]) => copyFile(from, path.join(directory, name ?? path.basename(from)))));
}

async function jsFiles(directory) {
  return (await readdir(directory, { withFileTypes: true }))
    .filter(entry => entry.isFile() && entry.name.endsWith('.js'))
    .map(entry => path.join(directory, entry.name));
}

const hls = path.join(modules, 'hls.js');
// Earlier builds copied vendor/hls.js/: remove it so an existing checkout stops shipping it too.
await rm(path.join(vendor, 'hls.js'), { recursive: true, force: true });
await copyInto(vendor, [[path.join(hls, 'dist', 'hls.min.js')], [path.join(hls, 'LICENSE'), 'hls.LICENSE.txt']]);

const lit = path.join(modules, 'lit-html');
await rm(path.join(vendor, 'lit-html'), { recursive: true, force: true });
await copyInto(path.join(vendor, 'lit-html'), [...(await jsFiles(lit)).map(file => [file]), [path.join(lit, 'LICENSE'), 'LICENSE.txt']]);
await copyInto(path.join(vendor, 'lit-html', 'directives'), (await jsFiles(path.join(lit, 'directives'))).map(file => [file]));

// jassub: libass compiled to WebAssembly, for styled ASS/SSA subtitles; renderer/js/player/ass-renderer.js
// imports vendor/jassub/jassub.js on the first styled track. JASSUB 2 ships unbundled ES modules that name their
// dependencies by bare specifier, which neither the page (no import map; an inline one would need a CSP hash) nor a
// module worker (import maps never apply there) can resolve, so the module graph the player loads is copied with each
// bare specifier rewritten to the copied file:
//   page    jassub.js → debug.js → throughput (CommonJS: wrapped as an ES module below), abslink (+ adapters/w3c.js)
//   worker  worker/worker.js → worker/util.js, worker/renderers/{2d,webgl1,webgl2}-renderer.js (+ their bases),
//           wasm/jassub-worker.js (the Emscripten glue), abslink, lfa-ponyfill
//   data    wasm/jassub-worker-modern.wasm (relaxed SIMD) or wasm/jassub-worker.wasm (JASSUB picks at run time),
//           default.woff2 (Liberation Sans, the fallback font)
// Not vendored: rvfc-polyfill (GPL-3.0; its side-effect import is removed: Chromium implements requestVideoFrameCallback,
// which ass-renderer.js checks), the WebGPU renderer and readback helper (never imported), the pre-worker script (the
// glue inlines it), lfa-ponyfill's fonts.json (only read for queryFonts: 'localandremote'), source maps and types.
// Every rewrite must match exactly once and every static import must resolve to a copied file, so an upgrade that
// changes the graph fails here instead of shipping a module that cannot load. The licences: vendor/THIRD-PARTY-NOTICES.txt
// and vendor/jassub/NOTICE.txt (below).
const jassubVendor = path.join(vendor, 'jassub');
const JASSUB_MODULES = [
  // [package file, vendored path, [[exact text, replacement], …]]
  ['jassub/dist/jassub.js', 'jassub.js', [
    ["import 'rvfc-polyfill';", '// rvfc-polyfill (GPL-3.0) is not vendored, never loaded: Chromium implements requestVideoFrameCallback (scripts/prepare-assets.mjs).'],
    ["from 'abslink';", "from './abslink/src/abslink.js';"],
    ["from 'abslink/w3c';", "from './abslink/adapters/w3c.js';"],
  ]],
  ['jassub/dist/debug.js', 'debug.js', [["from 'throughput';", "from './throughput.js';"]]],
  ['jassub/dist/worker/worker.js', 'worker/worker.js', [
    ["from 'abslink';", "from '../abslink/src/abslink.js';"],
    ["from 'abslink/w3c';", "from '../abslink/adapters/w3c.js';"],
    ["from 'lfa-ponyfill';", "from '../lfa-ponyfill/index.js';"],
  ]],
  ['jassub/dist/worker/util.js', 'worker/util.js'],
  ...['2d-renderer', 'canvas-base', 'webgl-base', 'webgl1-renderer', 'webgl2-renderer']
    .map(name => [`jassub/dist/worker/renderers/${name}.js`, `worker/renderers/${name}.js`]),
  ['jassub/dist/wasm/jassub-worker.js', 'wasm/jassub-worker.js'],
  ['abslink/src/abslink.js', 'abslink/src/abslink.js'],
  ['abslink/src/types.js', 'abslink/src/types.js'],
  ['abslink/adapters/w3c.js', 'abslink/adapters/w3c.js'],
  ['lfa-ponyfill/index.js', 'lfa-ponyfill/index.js'],
];
const JASSUB_FILES = [
  ['jassub/dist/wasm/jassub-worker-modern.wasm', 'wasm/jassub-worker-modern.wasm'],
  ['jassub/dist/wasm/jassub-worker.wasm', 'wasm/jassub-worker.wasm'],
  ['jassub/dist/default.woff2', 'default.woff2'],
  ['jassub/LICENSE', 'LICENSE.txt'],
];

async function writeInto(directory, name, data) {
  const file = path.join(directory, name);
  await mkdir(path.dirname(file), { recursive: true });
  await writeFile(file, data);
}

await rm(jassubVendor, { recursive: true, force: true });
const jassubModules = new Map(); // vendored path → text
for (const [from, to, rewrites = []] of JASSUB_MODULES) {
  let text = await readFile(path.join(modules, from), 'utf8');
  for (const [old, replacement] of rewrites) {
    if (text.split(old).length !== 2) throw new Error(`prepare-assets: ${from} no longer contains ${old} exactly once (did a JASSUB upgrade change its imports?)`);
    text = text.replace(old, () => replacement);
  }
  jassubModules.set(to, text);
}
const throughput = await readFile(path.join(modules, 'throughput', 'index.js'), 'utf8');
if (throughput.split('module.exports = ').length !== 2) throw new Error('prepare-assets: throughput/index.js is no longer the CommonJS module it wraps');
jassubModules.set('throughput.js', `// throughput (MIT): CommonJS, wrapped as an ES module by scripts/prepare-assets.mjs.\nconst module = { exports: {} };\n${throughput}\nexport default module.exports;\n`);
const STATIC_IMPORTS = [/^\s*(?:import|export)\s[^;'"`]*?\sfrom\s*['"]([^'"]+)['"]/gm, /^\s*import\s*['"]([^'"]+)['"]/gm];
for (const [name, text] of jassubModules) {
  for (const pattern of STATIC_IMPORTS) {
    for (const [, specifier] of text.matchAll(pattern)) {
      const target = path.posix.join(path.posix.dirname(name), specifier);
      if (!/^\.\.?\//.test(specifier) || !jassubModules.has(target)) throw new Error(`prepare-assets: vendor/jassub/${name} imports ${specifier}, which is not vendored`);
    }
  }
}
await Promise.all([...jassubModules].map(([name, text]) => writeInto(jassubVendor, name, text)));
await Promise.all(JASSUB_FILES.map(async ([from, to]) => writeInto(jassubVendor, to, await readFile(path.join(modules, from)))));
// ── Third-party notices ────────────────────────────────────────────────────────────────────
// renderer/vendor/THIRD-PARTY-NOTICES.txt ships inside the app with the code it covers: every vendored package with the exact
// version and licence expression its package.json states, what of it ships, its own LICENSE file where it has one, what
// JASSUB's WebAssembly links and where that source is, and the full text of every licence an expression names. The texts
// come from the package itself or from THIRD-PARTY-NOTICES/.
// A licence without a text, a vendored package without an entry, or a JASSUB other than the build described here fails
// this script, so an upgrade cannot ship an incomplete notice. vendor/jassub/NOTICE.txt is the short form beside the code.
const NOTICES = path.join(root, 'THIRD-PARTY-NOTICES');
const VENDORED = [
  // [package, what ships from it]
  ['hls.js', 'vendor/hls.min.js (its classic build), vendor/hls.LICENSE.txt'],
  ['lit-html', 'vendor/lit-html/ (its production ES modules)'],
  ['jassub', 'vendor/jassub/: jassub.js, debug.js, worker/, wasm/ (jassub-worker.js and the two .wasm builds), default.woff2, LICENSE.txt'],
  ['abslink', 'vendor/jassub/abslink/'],
  ['lfa-ponyfill', 'vendor/jassub/lfa-ponyfill/index.js'],
  ['throughput', 'vendor/jassub/throughput.js (wrapped as an ES module)'],
];
// jassub 2.5.23 has no git tag. Commit 482a2fed is the one whose package.json says 2.5.23 and whose src/ (all 11 files the
// npm package carries) is byte-identical to the package's; its lib/ submodules are the libraries the wasm links (each at
// its release tag, except libass: 45 commits after 0.17.5).
const JASSUB_BUILD = {
  version: '2.5.23',
  repository: 'https://github.com/ThaUnknown/jassub',
  commit: '482a2fed6c8976550f09383e90d92b6ac3360fc9',
  components: [
    // [name, version, licence, upstream, submodule commit, its licence files in THIRD-PARTY-NOTICES/]
    ['libass', '0.17.5 + 45 commits', 'ISC', 'https://github.com/libass/libass', 'fbe73bf18bd98e3ba14ce6d5e4bd1ba202a25ef4', ['libass-COPYING.txt']],
    ['FriBidi', '1.0.16', 'LGPL-2.1-or-later', 'https://github.com/fribidi/fribidi', '68162babff4f39c4e2dc164a5e825af93bda9983', ['LGPL-2.1.txt']],
    ['FreeType', '2.14.3', 'FTL OR GPL-2.0-or-later, used here under the FTL', 'https://gitlab.freedesktop.org/freetype/freetype', '0a0221a1347e2f1e07c395263540026e9a0aa7c7', ['freetype-LICENSE.txt', 'FTL.txt']],
    ['HarfBuzz', '8.5.0', 'MIT-Modern-Variant', 'https://github.com/harfbuzz/harfbuzz', '30485ee8c3d43c553afb9d78b9924cb71c8d2f19', ['harfbuzz-COPYING.txt']],
    ['Brotli', '1.2.0', 'MIT', 'https://github.com/google/brotli', '028fb5a23661f123017c060daa546b55cf4bde29', ['brotli-LICENSE.txt']],
  ],
};
// SPDX identifier → the texts that state it: a file in THIRD-PARTY-NOTICES/, one `License: …` section of one, or a
// package's own LICENSE (`package:<name>`).
const LICENSE_TEXTS = {
  'Apache-2.0': ['Apache-2.0.txt'],
  'BSD-3-Clause': ['package:lit-html'],
  MIT: ['package:jassub', 'brotli-LICENSE.txt'],
  'LGPL-2.1-or-later': ['LGPL-2.1.txt'],
  FTL: ['FTL.txt'],
  'GPL-2.0-or-later': ['GPL-2.0.txt'],
  'MIT-Modern-Variant': ['harfbuzz-COPYING.txt'],
  ISC: ['libass-COPYING.txt'],
  NTP: ['jassub-license_fullnotice.txt#License: NTP'],
  Zlib: ['jassub-license_fullnotice.txt#License: Zlib'],
  'BSL-1.0': ['jassub-license_fullnotice.txt#License: BSL-1'],
  'OFL-1.1': ['OFL-1.1.txt'],
};
// Headings for the texts in the generated file.
const TEXT_TITLES = {
  'Apache-2.0.txt': 'Apache License 2.0 (Apache-2.0): hls.js, abslink',
  'LGPL-2.1.txt': "GNU Lesser General Public License 2.1 (LGPL-2.1-or-later): FriBidi, in JASSUB's wasm (FriBidi's COPYING)",
  'FTL.txt': "The FreeType Project License (FTL): FreeType, in JASSUB's wasm (FreeType's docs/FTL.TXT)",
  'GPL-2.0.txt': "GNU General Public License 2.0 (GPL-2.0-or-later): FreeType's other licence option (the FTL is the one used)",
  'brotli-LICENSE.txt': "Brotli: LICENSE (MIT), in JASSUB's wasm",
  'harfbuzz-COPYING.txt': "HarfBuzz: COPYING (MIT-Modern-Variant), in JASSUB's wasm",
  'libass-COPYING.txt': "libass: COPYING (ISC), in JASSUB's wasm",
  'jassub-license_fullnotice.txt': "JASSUB build/license_fullnotice (commit 482a2fed): the licence texts for the libraries in its wasm",
  'jassub-license_defaults.txt': 'JASSUB build/license_defaults (commit 482a2fed): each library\'s licence and copyright holders',
  'freetype-LICENSE.txt': 'FreeType: LICENSE.TXT (its two licence options)',
  'OFL-1.1.txt': 'SIL Open Font License 1.1 (OFL-1.1): Liberation Sans (vendor/jassub/default.woff2)',
};
const FONT = { file: 'vendor/jassub/default.woff2 (from jassub dist/default.woff2)', name: 'Liberation Sans', version: '2.00.5', license: 'OFL-1.1',
  copyright: 'Digitized data copyright (c) 2010 Google Corporation. Copyright (c) 2012 Red Hat, Inc.', source: 'https://github.com/liberationfonts/liberation-fonts' };

const lf = (text) => text.replace(/\r\n?/g, '\n');
const licenseIds = (expression) => (expression.match(/[A-Za-z0-9.+-]+/g) ?? []).filter((token) => !['AND', 'OR', 'WITH'].includes(token));
const packages = await Promise.all(VENDORED.map(async ([name, ships]) => {
  const meta = JSON.parse(await readFile(path.join(modules, name, 'package.json'), 'utf8'));
  const own = await readFile(path.join(modules, name, 'LICENSE'), 'utf8').catch((error) => { if (error.code === 'ENOENT') return null; throw error; });
  const repository = String(meta.repository?.url ?? meta.repository ?? '').replace(/^git\+/, '').replace(/\.git$/, '');
  return { name, ships, version: meta.version, license: meta.license, repository, author: meta.author?.name ?? meta.author ?? null, own };
}));
const jassubPackage = packages.find((p) => p.name === 'jassub');
if (jassubPackage.version !== JASSUB_BUILD.version) {
  throw new Error(`prepare-assets: jassub is ${jassubPackage.version}, but the notices describe the ${JASSUB_BUILD.version} build (commit, linked libraries); update JASSUB_BUILD and THIRD-PARTY-NOTICES/`);
}
const textKeys = [];
for (const id of [...packages.flatMap((p) => licenseIds(p.license)), FONT.license]) {
  if (!LICENSE_TEXTS[id]) throw new Error(`prepare-assets: no licence text for ${id}; add it to THIRD-PARTY-NOTICES/ and LICENSE_TEXTS`);
  for (const key of LICENSE_TEXTS[id]) if (!textKeys.includes(key)) textKeys.push(key);
}
for (const [, , , , , files] of JASSUB_BUILD.components) for (const key of files) if (!textKeys.includes(key)) textKeys.push(key);
for (const key of ['jassub-license_defaults.txt', 'jassub-license_fullnotice.txt']) if (!textKeys.includes(key)) textKeys.push(key);
const texts = new Map(); // file → text (a `#section` key only checks that its file has that section)
for (const key of textKeys) {
  const [file, section] = key.split('#');
  if (file.startsWith('package:')) {
    const pkg = packages.find((p) => p.name === file.slice('package:'.length));
    if (!pkg?.own) throw new Error(`prepare-assets: ${key} has no LICENSE file to quote`);
    continue;
  }
  if (!TEXT_TITLES[file]) throw new Error(`prepare-assets: THIRD-PARTY-NOTICES/${file} needs a heading in TEXT_TITLES`);
  if (!texts.has(file)) texts.set(file, lf(await readFile(path.join(NOTICES, file), 'utf8')));
  if (section && !texts.get(file).split('\n').includes(section)) throw new Error(`prepare-assets: THIRD-PARTY-NOTICES/${file} has no "${section}" section`);
}
// The main process's npm packages: the production dependencies in package-lock.json (electron-updater and the packages
// it needs), which electron-builder packs into app.asar's node_modules. Each is listed at the version the lockfile pins
// with its own licence file quoted whole; one that ships no licence file (lazy-val) needs THIRD-PARTY-NOTICES/<name>-LICENSE.txt:
// the licence its package.json names, filled in with the author it gives (no year where none is published). An installed
// version other than the locked one, or a package with neither, fails this script.
const MAIN_TEXTS = { 'lazy-val': 'lazy-val-LICENSE.txt' }; // by package name
const lock = JSON.parse(await readFile(path.join(root, 'package-lock.json'), 'utf8'));
const mainPackages = (await Promise.all(Object.entries(lock.packages)
  .filter(([key, entry]) => key.startsWith('node_modules/') && !entry.dev && !entry.devOptional)
  .map(async ([key, entry]) => {
    const dir = path.join(root, key);
    const meta = JSON.parse(await readFile(path.join(dir, 'package.json'), 'utf8'));
    if (meta.version !== entry.version) throw new Error(`prepare-assets: ${key} is ${meta.version} in node_modules but ${entry.version} in package-lock.json; run npm ci`);
    const ownName = (await readdir(dir)).find((name) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(name)) ?? null;
    const repository = String(meta.repository?.url ?? meta.repository ?? '').replace(/^git\+/, '').replace(/\.git$/, '');
    return { name: meta.name, version: meta.version, license: meta.license, author: meta.author?.name ?? meta.author ?? null,
      repository: /^[\w.-]+\/[\w.-]+$/.test(repository) ? `https://github.com/${repository}` : repository,
      ownName, own: ownName ? await readFile(path.join(dir, ownName), 'utf8') : null };
  }))).sort((a, b) => a.name.localeCompare(b.name));
for (const p of mainPackages.filter((x) => !x.own)) {
  if (!MAIN_TEXTS[p.name]) {
    throw new Error(`prepare-assets: ${p.name} ships no licence file; add THIRD-PARTY-NOTICES/${p.name}-LICENSE.txt (the ${p.license} text `
      + `filled in from its package.json author${p.author ? `, ${p.author}` : ''}) and map it in MAIN_TEXTS`);
  }
  p.noticeText = await readFile(path.join(NOTICES, MAIN_TEXTS[p.name]), 'utf8');
}

const rule = (title) => `\n${'='.repeat(100)}\n${title}\n${'='.repeat(100)}\n`;
const short = (commit) => commit.slice(0, 12);
const notice = [
  'Snacks Player: third-party notices for the code vendored into the app (renderer/vendor/) and the npm packages its main',
  'process ships (app.asar, node_modules/).',
  'Generated by scripts/prepare-assets.mjs from node_modules and THIRD-PARTY-NOTICES/ in the Snacks Player sources; do not edit.',
  'Electron and Chromium are not listed here: their notices are LICENSE and LICENSES.chromium.html in the Electron',
  'distribution, and the installers carry both (as LICENSE.electron.txt and LICENSES.chromium.html: beside the executable',
  'on Windows and Linux, in Snacks Player.app/Contents/Resources/ on macOS).',
  '',
  'FFmpeg in Electron (LGPL-2.1-or-later): Electron 43.8.3, which bundles Chromium 150.0.7871.250, ships the FFmpeg library',
  'built from Chromium (libffmpeg) in object form: on macOS Snacks Player.app/Contents/Frameworks/Electron Framework.framework/',
  'Versions/A/Libraries/libffmpeg.dylib; on Windows ffmpeg.dll, in the folder that holds Snacks Player.exe; on Linux',
  'libffmpeg.so, in the folder that holds the snacks-player executable. Its licence text is the ffmpeg entry in',
  'LICENSES.chromium.html. Its source is Chromium\'s third_party/ffmpeg at Chromium 150.0.7871.250',
  '(https://chromium.googlesource.com/chromium/src, tag 150.0.7871.250), as Electron\'s release tag v43.8.3',
  '(https://github.com/electron/electron) builds it. The written offer for that source, valid for three years, is',
  'LGPL-SOURCE-OFFER.md, which ships inside the app.',
  rule('Packages'),
  ...packages.flatMap((p) => [
    `${p.name} ${p.version}`,
    `  Licence:  ${p.license}`,
    `  Source:   ${p.repository}`,
    `  Ships as: ${p.ships}`,
    `  Licence file: ${p.own ? `its LICENSE, quoted below` : `none in the package (package.json names ${p.license}${p.author ? `, author ${p.author}` : ''}); the ${p.license} terms are in the texts below`}`,
    '',
  ]),
  `${FONT.name} ${FONT.version} (font)`,
  `  Licence:  ${FONT.license} (the font's name table: "Licensed under the SIL Open Font License, Version 1.1")`,
  `  Copyright: ${FONT.copyright}`,
  `  Source:   ${FONT.source}`,
  `  Ships as: ${FONT.file}`,
  rule(`JASSUB ${JASSUB_BUILD.version}: what the WebAssembly links, and where its source is`),
  `JASSUB's JavaScript (jassub.js, debug.js, worker/, wasm/jassub-worker.js) is under the MIT licence (its LICENSE, below).`,
  'vendor/jassub/wasm/jassub-worker.wasm and jassub-worker-modern.wasm (libass compiled to WebAssembly) statically link:',
  ...JASSUB_BUILD.components.map(([name, version, license, upstream, commit]) => `  ${name} ${version}: ${license} (${upstream}, commit ${short(commit)})`),
  'JASSUB\'s licence expression also names NTP, Zlib and BSL-1.0, which individual source files of these libraries carry;',
  'JASSUB\'s own notice for the build (build/license_defaults and build/license_fullnotice, quoted below) has their texts.',
  'Portions of this software are copyright © 2026 The FreeType Project (https://freetype.org). All rights reserved.',
  '',
  'LGPL-2.1 (FriBidi): each .wasm file is a separate file the subtitle worker loads at run time; it is not linked into the',
  'application. You may replace it with your own build, for example one made from modified FriBidi sources: a compatible',
  'build is one whose imports and exports match wasm/jassub-worker.js, the glue that loads it (which stays inside app.asar).',
  'Both .wasm files ship outside the app\'s archive (app.asar), in app.asar.unpacked/, so that you can replace them:',
  '  macOS:   Snacks Player.app/Contents/Resources/app.asar.unpacked/renderer/vendor/jassub/wasm/',
  '  Windows: resources\\app.asar.unpacked\\renderer\\vendor\\jassub\\wasm\\ in the folder that holds Snacks Player.exe',
  '  Linux:   /opt/Snacks Player/resources/app.asar.unpacked/renderer/vendor/jassub/wasm/ for the .deb; the same',
  '           resources/app.asar.unpacked/renderer/vendor/jassub/wasm/ path inside the AppImage, which is read-only',
  '           (extract it, replace the files there, and start the extracted app)',
  `The source of this build: ${JASSUB_BUILD.repository} at commit ${JASSUB_BUILD.commit}`,
  '(git clone --recursive, then its README\'s "How to build"); the libraries\' submodule commits are listed above.',
  'jassub 2.5.23 has no git tag: that commit is the one whose package.json says 2.5.23 and whose src/ is byte-identical to',
  'the npm package\'s. The written offer for this source, valid for three years, is LGPL-SOURCE-OFFER.md, which ships',
  'inside the app.',
  '',
  'Not shipped: rvfc-polyfill (GPL-3.0), a dependency of jassub. Its import is removed from the vendored jassub.js because',
  'Chromium implements requestVideoFrameCallback itself.',
  rule('Main process packages (app.asar, node_modules/): electron-updater and the packages it needs'),
  ...mainPackages.flatMap((p) => [
    `${p.name} ${p.version}`,
    `  Licence:  ${p.license}`,
    `  Source:   ${p.repository}`,
    `  Licence file: ${p.own ? `its ${p.ownName}, quoted below`
      : `none in the package; ${p.license} per its package.json${p.author ? `, author ${p.author}` : ''}; text below`}`,
    '',
  ]),
  rule('Licence texts'),
  ...packages.filter((p) => p.own).flatMap((p) => [`---- ${p.name} ${p.version}: LICENSE (from the package) ----`, '', lf(p.own).trimEnd(), '']),
  ...mainPackages.flatMap((p) => p.own
    ? [`---- ${p.name} ${p.version}: ${p.ownName} (from the package) ----`, '', lf(p.own).trimEnd(), '']
    : [`---- ${p.name} ${p.version}: no licence file in the package; ${p.license} per its package.json${p.author ? `, author ${p.author}` : ''}; text below ----`,
      '', lf(p.noticeText).trimEnd(), '']),
  ...[...texts].flatMap(([file, text]) => [`---- ${TEXT_TITLES[file]} ----`, '', text.trimEnd(), '']),
].join('\n');
await writeInto(vendor, 'THIRD-PARTY-NOTICES.txt', notice);
const describe = (p) => `${p.name} ${p.version}: ${p.license} (${p.repository})`;
await writeInto(jassubVendor, 'NOTICE.txt', [
  'Vendored from node_modules by scripts/prepare-assets.mjs for styled ASS/SSA subtitles (renderer/js/player/ass-renderer.js).',
  'The full notices and licence texts are in ../THIRD-PARTY-NOTICES.txt.',
  '',
  ...packages.filter((p) => ['jassub', 'abslink', 'lfa-ponyfill', 'throughput'].includes(p.name)).map(describe),
  '',
  "jassub's JavaScript is under the MIT licence in LICENSE.txt. The WebAssembly files in wasm/ statically link",
  `${JASSUB_BUILD.components.map(([name, version, license]) => `${name} ${version} (${license.replace(', used here under the FTL', '; FTL elected')})`).join(', ')};`,
  'that is what the licence expression above covers. Each .wasm is a separate, replaceable file the worker loads at run time;',
  `its source is ${JASSUB_BUILD.repository} at commit ${JASSUB_BUILD.commit} (with its lib/ submodules).`,
  `default.woff2: ${FONT.name} ${FONT.version}, ${FONT.copyright} ${FONT.license} (its name table).`,
  'Not vendored (never loaded): rvfc-polyfill (GPL-3.0), whose import is removed: Chromium implements requestVideoFrameCallback.',
  '',
].join('\n'));
