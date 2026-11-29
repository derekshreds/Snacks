// Packaged-build hardening as a static check of the build block, the fuse read packaging runs after
// electron-builder, and the debugger switches a packaged app refuses; what a packaged app ships:
// no node_modules, and the third-party notices for the vendored code. Packaging itself (writes dist/), the packaged
// smoke and signing are not tested here.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire, builtinModules } from 'node:module';
import { mkdtemp, mkdir, writeFile, rm, readFile } from 'node:fs/promises';
import { existsSync, lstatSync, readdirSync, readFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { fuseMismatches, packagedBinaries, FUSE_NAMES, FUSE_OPTIONS } from '../scripts/package.mjs';

const require = createRequire(import.meta.url);
const ROOT = fileURLToPath(new URL('..', import.meta.url));
const pkg = JSON.parse(await readFile(path.join(ROOT, 'package.json'), 'utf8'));
const { debuggingSwitches } = require('../electron/security.cjs');

/** Packages the main process loads at run time: every require() in electron/**\/*.cjs that is not electron, a Node built-in or relative. */
function mainProcessPackages(root = ROOT) {
  const files = readdirSync(path.join(root, 'electron'), { recursive: true }).filter((name) => name.endsWith('.cjs'));
  const builtins = new Set(builtinModules);
  const out = new Set();
  for (const file of files) {
    // Block comments and whole-line // comments are not code (JSDoc may mention require(…) in prose).
    const text = readFileSync(path.join(root, 'electron', file), 'utf8').replace(/\/\*[\s\S]*?\*\//g, '').replace(/^\s*\/\/.*$/gm, '');
    for (const [, argument] of text.matchAll(/\brequire\s*\(\s*([^)]*?)\s*\)/g)) {
      const specifier = (argument.match(/^(['"])([^'"]+)\1$/) ?? [])[2];
      assert.ok(specifier !== undefined, `electron/${file}: require(${argument}) is not a string literal, so what it loads cannot be checked`);
      if (specifier === 'electron' || specifier.startsWith('node:') || specifier.startsWith('.') || builtins.has(specifier)) continue;
      out.add(specifier.startsWith('@') ? specifier.split('/').slice(0, 2).join('/') : specifier.split('/')[0]);
    }
  }
  return out;
}

test('dependencies: only what the main process requires; the vendored browser code (hls.js, jassub, lit-html) is a devDependency', () => {
  const required = mainProcessPackages();
  const runtime = Object.keys(pkg.dependencies ?? {});
  // electron-builder copies every production dependency (and its dependencies) into app.asar, whatever build.files says.
  for (const name of runtime) assert.ok(required.has(name), `"${name}" is a production dependency the main process never requires: it would ship in app.asar`);
  for (const name of required) assert.ok(runtime.includes(name), `electron/ requires "${name}", so the packaged app needs it as a production dependency`);
  for (const name of ['hls.js', 'jassub', 'lit-html']) assert.ok(pkg.devDependencies?.[name], `${name} is vendored by scripts/prepare-assets.mjs, a devDependency`);
});

test('build.files keeps the vendored and build-time node_modules out of app.asar, by electron-builder\'s own node-module matcher; the self-updater ships', () => {
  // The one production dependency, electron-updater (electron/updater.cjs), and its own dependencies must ship; every
  // vendored browser package and build tool stays out, whatever electron-builder's dependency walk finds.
  assert.ok(pkg.build.files.some((pattern) => /^!node_modules\/\{[^}]*\bjassub\b[^}]*\}\/\*\*$/.test(pattern)), 'build.files excludes the vendored packages');
  // app-builder-lib applies only the `!` patterns of build.files to production dependencies (fileMatcher.js
  // getNodeModuleFileMatcher), against node_modules/<package>/<file> (NodeModuleCopyHelper's moduleFullFilePath).
  const builder = createRequire(path.join(ROOT, 'node_modules', 'app-builder-lib', 'package.json'));
  const { getNodeModuleFileMatcher, FileMatcher } = builder('./out/fileMatcher.js');
  const appDir = ROOT;
  const destination = path.join(os.tmpdir(), 'app');
  const expand = (pattern) => pattern;
  const matcher = getNodeModuleFileMatcher(appDir, destination, expand, {}, { config: pkg.build, debugLogger: { isEnabled: false } });
  for (const [name, file] of [['jassub', 'dist/wasm/jassub-worker.wasm'], ['rvfc-polyfill', 'index.js'], ['hls.js', 'dist/hls.min.js'], ['lit-html', 'package.json']]) {
    const depDir = path.join(ROOT, 'node_modules', name);
    const moduleMatcher = new FileMatcher(depDir, path.join(destination, 'node_modules', name), expand, matcher.patterns);
    const filter = moduleMatcher.isEmpty() ? null : moduleMatcher.createFilter();
    const stat = { isDirectory: () => false, isFile: () => true, isSymbolicLink: () => false, moduleFullFilePath: path.join('node_modules', name, file) };
    const copied = filter === null || filter(path.join(depDir, file), stat);
    assert.equal(copied, false, `node_modules/${name}/${file} would be copied into app.asar`);
  }
  for (const [name, file] of [['electron-updater', 'out/main.js'], ['builder-util-runtime', 'out/index.js'], ['js-yaml', 'index.js']]) {
    const depDir = path.join(ROOT, 'node_modules', name);
    const moduleMatcher = new FileMatcher(depDir, path.join(destination, 'node_modules', name), expand, matcher.patterns);
    const filter = moduleMatcher.isEmpty() ? null : moduleMatcher.createFilter();
    const stat = { isDirectory: () => false, isFile: () => true, isSymbolicLink: () => false, moduleFullFilePath: path.join('node_modules', name, file) };
    assert.equal(filter === null || filter(path.join(depDir, file), stat), true, `node_modules/${name}/${file} ships: the self-updater needs it`);
  }
});

// Where each file in renderer/vendor/ (and vendor/jassub/) comes from; a file not listed here fails the notices case.
const VENDOR_SOURCES = {
  'hls.min.js': 'hls.js', 'hls.LICENSE.txt': 'hls.js', 'lit-html': 'lit-html', jassub: 'jassub', 'THIRD-PARTY-NOTICES.txt': null,
};
const JASSUB_VENDOR_SOURCES = {
  abslink: 'abslink', 'lfa-ponyfill': 'lfa-ponyfill', 'throughput.js': 'throughput',
  'jassub.js': 'jassub', 'debug.js': 'jassub', worker: 'jassub', wasm: 'jassub', 'default.woff2': 'jassub', 'LICENSE.txt': 'jassub', 'NOTICE.txt': 'jassub',
};
// Phrases that only the full text of each licence has (an SPDX name or a link is not a text).
const LICENSE_FINGERPRINTS = {
  'Apache-2.0': ['Apache License', 'Version 2.0, January 2004', 'END OF TERMS AND CONDITIONS'],
  'BSD-3-Clause': ['Redistribution and use in source and binary forms', 'Neither the name of'],
  MIT: ['Permission is hereby granted, free of charge', 'THE SOFTWARE IS PROVIDED "AS IS"'],
  'LGPL-2.1-or-later': ['GNU LESSER GENERAL PUBLIC LICENSE', 'Version 2.1, February 1999', 'How to Apply These Terms to Your New Libraries'],
  FTL: ['The FreeType Project LICENSE', 'Legal Terms', '--- end of FTL.TXT ---'],
  'GPL-2.0-or-later': ['GNU GENERAL PUBLIC LICENSE', 'Version 2, June 1991', 'How to Apply These Terms to Your New Programs'],
  'MIT-Modern-Variant': ['Permission is hereby granted, without written agreement and without', 'SPECIFICALLY DISCLAIMS ANY WARRANTIES'],
  ISC: ['Permission to use, copy, modify, and/or distribute this software for any', 'libass contributors'],
  NTP: ['License: NTP', 'makes no representations about the suitability'],
  Zlib: ['License: Zlib', 'The origin of this software must not be misrepresented'],
  'BSL-1.0': ['Boost Software License - Version 1.0', 'machine-executable object code generated by'],
  'OFL-1.1': ['SIL OPEN FONT LICENSE Version 1.1', 'PERMISSION & CONDITIONS', 'DISCLAIMER'],
};
const lf = (text) => text.replace(/\r\n?/g, '\n').trimEnd();

test('prepare-assets writes the third-party notices: every vendored package, its exact version and licence, and every licence text', () => {
  const vendor = path.join(ROOT, 'renderer', 'vendor');
  const noticeFile = path.join(vendor, 'THIRD-PARTY-NOTICES.txt');
  assert.ok(existsSync(noticeFile), 'renderer/vendor/THIRD-PARTY-NOTICES.txt (scripts/prepare-assets.mjs) ships with the vendored code');
  const notice = readFileSync(noticeFile, 'utf8');
  const packages = new Set();
  for (const [dir, sources] of [[vendor, VENDOR_SOURCES], [path.join(vendor, 'jassub'), JASSUB_VENDOR_SOURCES]]) {
    for (const name of readdirSync(dir)) {
      assert.ok(name in sources, `${path.relative(ROOT, path.join(dir, name))} is vendored but no package is known for it: add it here and to the notices`);
      if (sources[name]) packages.add(sources[name]);
    }
  }
  assert.deepEqual([...packages].sort(), ['abslink', 'hls.js', 'jassub', 'lfa-ponyfill', 'lit-html', 'throughput']);
  const ids = new Set(['OFL-1.1']); // vendor/jassub/default.woff2, Liberation Sans
  for (const name of packages) {
    const meta = JSON.parse(readFileSync(path.join(ROOT, 'node_modules', name, 'package.json'), 'utf8'));
    assert.ok(notice.includes(`\n${name} ${meta.version}\n  Licence:  ${meta.license}\n`), `${name} ${meta.version} (${meta.license}) is listed`);
    const own = path.join(ROOT, 'node_modules', name, 'LICENSE');
    if (existsSync(own)) assert.ok(notice.includes(lf(readFileSync(own, 'utf8'))), `${name}'s own LICENSE is quoted in full`);
    for (const id of meta.license.match(/[A-Za-z0-9.+-]+/g).filter((token) => !['AND', 'OR', 'WITH'].includes(token))) ids.add(id);
  }
  for (const id of ids) {
    assert.ok(LICENSE_FINGERPRINTS[id], `no fingerprint for ${id}: a vendored package names a licence this case does not know`);
    for (const phrase of LICENSE_FINGERPRINTS[id]) assert.ok(notice.includes(phrase), `the ${id} text is in the notices ("${phrase}")`);
  }
  // Every text kept in THIRD-PARTY-NOTICES/ is shipped whole.
  for (const file of readdirSync(path.join(ROOT, 'THIRD-PARTY-NOTICES')).filter((name) => name.endsWith('.txt'))) {
    assert.ok(notice.includes(lf(readFileSync(path.join(ROOT, 'THIRD-PARTY-NOTICES', file), 'utf8'))), `THIRD-PARTY-NOTICES/${file} is in the shipped notices`);
  }
  // LGPL-2.1: the wasm is a separately loaded, replaceable file, and the notice says where its source is.
  assert.match(notice, /each \.wasm file is a separate file the subtitle worker loads at run time/);
  assert.match(notice, /https:\/\/github\.com\/ThaUnknown\/jassub at commit [0-9a-f]{40}/);
  assert.match(notice, /FriBidi 1\.0\.16: LGPL-2\.1-or-later/);
  assert.match(notice, /Portions of this software are copyright © \d{4} The FreeType Project/, 'the FTL credit');
  assert.match(readFileSync(path.join(vendor, 'jassub', 'NOTICE.txt'), 'utf8'), /\.\.\/THIRD-PARTY-NOTICES\.txt/);
});

test('the notices also cover the main process: every production npm package at its locked version, with its licence text', () => {
  const notice = readFileSync(path.join(ROOT, 'renderer', 'vendor', 'THIRD-PARTY-NOTICES.txt'), 'utf8');
  const lock = JSON.parse(readFileSync(path.join(ROOT, 'package-lock.json'), 'utf8'));
  const shipped = Object.entries(lock.packages).filter(([key, entry]) => key.startsWith('node_modules/') && !entry.dev && !entry.devOptional);
  assert.ok(shipped.some(([key]) => key === 'node_modules/electron-updater'), 'electron-updater is a production dependency');
  for (const [key, entry] of shipped) {
    const meta = JSON.parse(readFileSync(path.join(ROOT, key, 'package.json'), 'utf8'));
    assert.ok(notice.includes(`\n${meta.name} ${entry.version}\n  Licence:  ${meta.license}\n`), `${meta.name} ${entry.version} (${meta.license}) is listed`);
    const own = readdirSync(path.join(ROOT, key)).find((name) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(name));
    if (own) assert.ok(notice.includes(lf(readFileSync(path.join(ROOT, key, own), 'utf8'))), `${meta.name}'s ${own} is quoted whole`);
    else assert.ok(notice.includes(lf(readFileSync(path.join(ROOT, 'THIRD-PARTY-NOTICES', `${meta.name}-LICENSE.txt`), 'utf8'))), `THIRD-PARTY-NOTICES/${meta.name}-LICENSE.txt for ${meta.name}, which ships no licence file`);
  }
  assert.ok(notice.includes('---- lazy-val 1.0.5: no licence file in the package; MIT per its package.json, author Vladimir Krivosheev; text below ----'));
  assert.ok(notice.includes('\nMIT License\n\nCopyright (c) Vladimir Krivosheev\n'), "lazy-val's MIT text names its author");
  assert.ok(!/^Copyright \(c\) <year> <copyright holders>$/m.test(notice), 'no unfilled MIT template');
});

test('build.electronFuses: no run-as-node, no Node inspector or NODE_OPTIONS, asar only and integrity-checked, no file:// privileges', () => {
  assert.deepEqual(pkg.build.electronFuses, {
    runAsNode: false,
    enableCookieEncryption: false,
    enableNodeOptionsEnvironmentVariable: false,
    enableNodeCliInspectArguments: false,
    enableEmbeddedAsarIntegrityValidation: true,
    onlyLoadAppFromAsar: true,
    grantFileProtocolExtraPrivileges: false,
    // Not a fuse: @electron/fuses re-signs the binary ad hoc after flipping (without it an unsigned local arm64 build fails
    // `codesign --verify` — "code has no resources but signature indicates they must be present").
    resetAdHocDarwinSignature: true,
  });
  for (const key of Object.keys(pkg.build.electronFuses)) assert.ok(FUSE_NAMES[key] || FUSE_OPTIONS.has(key), `the fuse read knows ${key}`);
  assert.deepEqual(fuseMismatches({}, { resetAdHocDarwinSignature: true }, {}), [], 'an option is never read back as a fuse');
  assert.notEqual(pkg.build.asar, false, 'onlyLoadAppFromAsar needs an asar');
});

test('macOS entitlements: hardened runtime with allow-jit only', async () => {
  assert.equal(pkg.build.mac.hardenedRuntime, true);
  assert.equal(pkg.build.mac.entitlements, 'build/entitlements.mac.plist');
  assert.equal(pkg.build.mac.entitlementsInherit, 'build/entitlements.mac.plist');
  const plist = await readFile(path.join(ROOT, pkg.build.mac.entitlements), 'utf8');
  const keys = [...plist.matchAll(/<key>([^<]+)<\/key>\s*<(true|false)\/>/g)].map(([, key, value]) => [key, value]);
  assert.deepEqual(keys, [['com.apple.security.cs.allow-jit', 'true']]);
  for (const absent of ['allow-unsigned-executable-memory', 'disable-library-validation', 'allow-dyld-environment-variables']) {
    assert.equal(plist.includes(`<key>com.apple.security.cs.${absent}</key>`), false, absent);
  }
  assert.equal(pkg.build.files.some(pattern => pattern.startsWith('build')), false, 'build resources are not shipped in the app');
});

test('engines: Node 22 or newer (node --test with globs)', () => {
  assert.deepEqual(pkg.engines, { node: '>=22' });
});

test('the post-package fuse read: every configured fuse must read back as set', () => {
  const options = { RunAsNode: 0, EnableCookieEncryption: 1, EnableNodeOptionsEnvironmentVariable: 2, EnableNodeCliInspectArguments: 3, EnableEmbeddedAsarIntegrityValidation: 4, OnlyLoadAppFromAsar: 5, LoadBrowserProcessSpecificV8Snapshot: 6, GrantFileProtocolExtraPrivileges: 7 };
  const wire = (chars) => Object.fromEntries([...chars].map((c, i) => [i, c.charCodeAt(0)]));
  // Flipped as configured: 0 run-as-node, 0 cookies, 0 NODE_OPTIONS, 0 inspect, 1 integrity, 1 asar-only, 0 snapshot, 0 file://.
  assert.deepEqual(fuseMismatches(wire('00001100'), pkg.build.electronFuses, options), []);
  // A stock Electron: six problems.
  assert.deepEqual(fuseMismatches(wire('10110001'), pkg.build.electronFuses, options).map((p) => p.fuse), [
    'runAsNode', 'enableNodeOptionsEnvironmentVariable', 'enableNodeCliInspectArguments', 'enableEmbeddedAsarIntegrityValidation', 'onlyLoadAppFromAsar', 'grantFileProtocolExtraPrivileges',
  ]);
  // A fuse this Electron does not have, or a removed one ('r'), is a mismatch, not a pass.
  assert.deepEqual(fuseMismatches(wire('0000110'), pkg.build.electronFuses, options), [{ fuse: 'grantFileProtocolExtraPrivileges', want: false, got: null }]);
  assert.deepEqual(fuseMismatches(wire('r0001100'), { runAsNode: false }, options), [{ fuse: 'runAsNode', want: false, got: null }]);
});

test('the fuse read finds what electron-builder left in dist/', async () => {
  const dist = await mkdtemp(path.join(os.tmpdir(), 'snacks-dist-test-'));
  try {
    await mkdir(path.join(dist, 'mac-arm64', 'Snacks Player.app'), { recursive: true });
    await mkdir(path.join(dist, 'win-unpacked'), { recursive: true });
    await mkdir(path.join(dist, 'linux-unpacked'), { recursive: true });
    for (const name of ['snacks-player', 'chrome-sandbox', 'libffmpeg.so', 'resources.pak']) await writeFile(path.join(dist, 'linux-unpacked', name), 'x');
    await writeFile(path.join(dist, 'Snacks-Player-1.0.0-mac-arm64.dmg'), 'x');
    assert.deepEqual(packagedBinaries(dist, 'mac'), [path.join(dist, 'mac-arm64', 'Snacks Player.app')]);
    assert.deepEqual(packagedBinaries(dist, 'win'), [path.join(dist, 'win-unpacked', 'Snacks Player.exe')]);
    assert.deepEqual(packagedBinaries(dist, 'win', { productName: pkg.build.productName }), [path.join(dist, 'win-unpacked', 'Snacks Player.exe')], 'as verifyFuses asks');
    assert.deepEqual(packagedBinaries(dist, 'linux'), [path.join(dist, 'linux-unpacked', 'snacks-player')]);
    assert.deepEqual(packagedBinaries(path.join(dist, 'missing'), 'mac'), []);
  } finally {
    await rm(dist, { recursive: true, force: true });
  }
});

test('debugger switches a packaged build refuses; the test launcher\'s switches only matter unpackaged', async () => {
  const argv = ['/Applications/Snacks.app/Contents/MacOS/Snacks', '--inspect=0', '--remote-debugging-port=0', '--use-mock-keychain',
    '--inspect-brk', '--inspect-port=9229', '--remote-debugging-pipe', '--force-device-scale-factor=1', '--debug-print', '/path/to/app'];
  assert.deepEqual(debuggingSwitches(argv), ['--inspect=0', '--remote-debugging-port=0', '--inspect-brk', '--inspect-port=9229', '--remote-debugging-pipe']);
  assert.deepEqual(debuggingSwitches(['--use-mock-keychain', '--password-store=basic']), []);
  assert.deepEqual(debuggingSwitches(null), []);
  // Chromium takes `-name` too, and `/name` on Windows (`-remote-debugging-port=N` would open a DevTools port).
  assert.deepEqual(debuggingSwitches(['-remote-debugging-port=1', '-inspect', '-Remote-Debugging-Pipe'], { platform: 'darwin' }), ['-remote-debugging-port=1', '-inspect', '-Remote-Debugging-Pipe']);
  assert.deepEqual(debuggingSwitches(['C:\\Snacks\\Snacks.exe', '/remote-debugging-port=1', '/inspect-brk'], { platform: 'win32' }), ['/remote-debugging-port=1', '/inspect-brk']);
  assert.deepEqual(debuggingSwitches(['/remote-debugging-port=1', '/path/to/app'], { platform: 'darwin' }), [], 'elsewhere `/…` is a path');
  assert.deepEqual(debuggingSwitches(['--debug-print', '-d', '--inspector-colors'], { platform: 'darwin' }), [], 'only the debugger names');
  // And whatever Chromium itself parsed (app.commandLine.hasSwitch), once per switch, as `--name`.
  const parsed = new Set(['remote-debugging-port', 'remote-debugging-address']);
  assert.deepEqual(debuggingSwitches(['Snacks'], { hasSwitch: (name) => parsed.has(name) }), ['--remote-debugging-port', '--remote-debugging-address']);
  assert.deepEqual(debuggingSwitches(['-remote-debugging-port=9'], { hasSwitch: (name) => name === 'remote-debugging-port' }), ['-remote-debugging-port=9'], 'not listed twice');
  assert.deepEqual(debuggingSwitches([], { hasSwitch: () => { throw new Error('x'); } }), [], 'a throwing parser refuses nothing extra');
  // main.cjs applies it to packaged builds only (Playwright launches unpackaged with --inspect / --remote-debugging-port),
  // with Chromium's parser.
  const main = await readFile(path.join(ROOT, 'electron', 'main.cjs'), 'utf8');
  assert.match(main, /const refusedSwitches = app\.isPackaged \? debuggingSwitches\(process\.argv, \{ hasSwitch: name => app\.commandLine\.hasSwitch\(name\) \}\) : \[\];/);
});

// ---- What electron-builder puts in the package, by its own file-set resolution (so a build that excluded the notices
// cannot pass) — and Electron's own licences in macOS builds ----

/** The app files electron-builder would put in app.asar for `platform` ('mac' | 'win' | 'linux'): its own matchers
 *  (app-builder-lib fileMatcher.js getMainFileMatchers, the defaults it adds included) applied to this tree. */
function packagedAppFiles(platform) {
  const builder = createRequire(path.join(ROOT, 'node_modules', 'app-builder-lib', 'package.json'));
  const { getMainFileMatchers } = builder('./out/fileMatcher.js');
  const config = structuredClone(pkg.build);
  const info = { projectDir: ROOT, buildResourcesDir: config.directories?.buildResources ?? 'build', config, isPrepackedAppAsar: false, debugLogger: { isEnabled: false, add() {} } };
  const outDir = path.join(ROOT, config.directories?.output ?? 'dist');
  const matchers = getMainFileMatchers(ROOT, path.join(os.tmpdir(), 'app'), (s) => s, config[platform] ?? {}, { info }, outDir, false);
  const files = new Set();
  const walk = (dir) => {
    for (const entry of readdirSync(dir, { withFileTypes: true })) {
      const full = path.join(dir, entry.name);
      const stat = { isDirectory: () => entry.isDirectory(), isFile: () => entry.isFile(), isSymbolicLink: () => entry.isSymbolicLink() };
      for (const matcher of matchers) {
        if (!matcher.createFilter()(full, stat)) continue;
        if (entry.isDirectory()) walk(full);
        else files.add(path.relative(matcher.from, full).split(path.sep).join('/'));
        break;
      }
    }
  };
  walk(ROOT);
  return files;
}

test('the packaged file set, as electron-builder resolves build.files: the notices and every vendored licence are in it; node_modules, the smoke page, tests, scripts, build resources and dist are not', () => {
  for (const platform of ['mac', 'win', 'linux']) {
    const files = packagedAppFiles(platform);
    for (const notice of ['renderer/vendor/THIRD-PARTY-NOTICES.txt', 'renderer/vendor/hls.LICENSE.txt', 'renderer/vendor/jassub/LICENSE.txt', 'renderer/vendor/jassub/NOTICE.txt', 'renderer/vendor/lit-html/LICENSE.txt']) {
      assert.ok(files.has(notice), `${platform}: ${notice} ships in app.asar`);
    }
    for (const needed of ['package.json', 'electron/main.cjs', 'renderer/index.html', 'renderer/vendor/hls.min.js']) assert.ok(files.has(needed), `${platform}: ${needed}`);
    for (const file of files) {
      assert.doesNotMatch(file, /^(node_modules|tests|scripts|build|dist|electron\/smoke|THIRD-PARTY-NOTICES\/)(\/|$)/, `${platform}: ${file} is not part of the app`);
    }
  }
});

test('Snacks Player 1.0.0 release: the app is named "Snacks Player" in both places, and its own MIT licence and the LGPL source offer ship in app.asar; the demo, its data, docs and release notes do not', () => {
  assert.equal(pkg.productName, 'Snacks Player');
  assert.equal(pkg.build.productName, pkg.productName, 'build.productName names the app (bundle, executable, installer)');
  assert.equal(pkg.build.nsis.shortcutName, pkg.productName, 'the Windows shortcut');
  assert.equal(pkg.license, 'MIT');
  assert.match(readFileSync(path.join(ROOT, 'LICENSE'), 'utf8'), /^MIT License\n/);
  assert.match(readFileSync(path.join(ROOT, 'LGPL-SOURCE-OFFER.md'), 'utf8'), /FriBidi 1\.0\.16/);
  for (const platform of ['mac', 'win', 'linux']) {
    const files = packagedAppFiles(platform);
    for (const needed of ['LICENSE', 'LGPL-SOURCE-OFFER.md']) assert.ok(files.has(needed), `${platform}: ${needed} ships in app.asar`);
    for (const file of files) assert.doesNotMatch(file, /^(demo|\.demo|docs|release-notes)(\/|$)/, `${platform}: ${file} is not part of the app`);
  }
});

test('macOS builds carry Electron\'s and Chromium\'s own licences (electron-builder drops them there, app-builder-lib electronMac.js): Contents/Resources/LICENSE.electron.txt and LICENSES.chromium.html, the names Windows and Linux builds use', () => {
  const resources = pkg.build.mac.extraResources;
  assert.deepEqual(resources.map(({ to }) => to).sort(), ['LICENSE.electron.txt', 'LICENSES.chromium.html']);
  for (const { from } of resources) {
    assert.ok(from.startsWith('node_modules/electron/dist/'), `${from}: the Electron distribution's own copy`);
    assert.ok(existsSync(path.join(ROOT, from)), `${from} exists in the Electron this tree builds with`);
  }
  assert.match(readFileSync(path.join(ROOT, 'node_modules/electron/dist/LICENSE'), 'utf8'), /Copyright \(c\) Electron contributors/);
  // electron-builder's own extraResources matchers (fileMatcher.js getFileMatchers) copy each one into Resources.
  const builder = createRequire(path.join(ROOT, 'node_modules', 'app-builder-lib', 'package.json'));
  const { getFileMatchers } = builder('./out/fileMatcher.js');
  const resourcesDir = path.join(os.tmpdir(), 'Snacks.app', 'Contents', 'Resources');
  const matchers = getFileMatchers(pkg.build, 'extraResources', resourcesDir, { macroExpander: (s) => s, customBuildOptions: pkg.build.mac, globalOutDir: path.join(ROOT, 'dist'), defaultSrc: ROOT });
  assert.deepEqual(matchers.map((m) => [path.relative(ROOT, m.from), path.relative(resourcesDir, m.to)]).sort(), [
    ['node_modules/electron/dist/LICENSE', 'LICENSE.electron.txt'],
    ['node_modules/electron/dist/LICENSES.chromium.html', 'LICENSES.chromium.html'],
  ]);
  for (const platform of ['win', 'linux']) assert.equal(pkg.build[platform].extraResources, undefined, `${platform}: electron-builder keeps them already`);
});

// ---- Snacks Player 1.0.0 LGPL follow-up: JASSUB's WebAssembly (it links FriBidi, LGPL-2.1) ships outside app.asar, in
// app.asar.unpacked/, so a user can replace it with a compatible build (LGPL-2.1 §6); nothing else is unpacked ----

test('asarUnpack: JASSUB\'s two .wasm builds, and nothing else, ship in app.asar.unpacked/, by electron-builder\'s own asarUnpack matcher and asar packer, for mac, win and linux (LGPL-2.1 §6)', async () => {
  const builder = createRequire(path.join(ROOT, 'node_modules', 'app-builder-lib', 'package.json'));
  const { getFileMatchers } = builder('./out/fileMatcher.js');
  const { AsarPackager } = builder('./out/asar/asarUtil.js');
  const appDir = path.resolve(ROOT);
  const absolute = (file) => path.join(appDir, ...file.split('/'));
  // What the subtitle worker loads: ass-renderer.js hands JASSUB both builds (it picks -modern where relaxed SIMD works).
  const wasm = readdirSync(path.join(ROOT, 'renderer/vendor/jassub/wasm')).filter((name) => name.endsWith('.wasm')).map((name) => `renderer/vendor/jassub/wasm/${name}`).sort();
  assert.deepEqual(wasm, ['renderer/vendor/jassub/wasm/jassub-worker-modern.wasm', 'renderer/vendor/jassub/wasm/jassub-worker.wasm']);
  const assRenderer = readFileSync(path.join(ROOT, 'renderer/js/player/ass-renderer.js'), 'utf8');
  for (const [option, name] of [['wasmUrl', 'jassub-worker.wasm'], ['modernWasmUrl', 'jassub-worker-modern.wasm']]) {
    assert.ok(assRenderer.includes(`${option}: absolute(\`\${VENDOR}wasm/${name}\`)`), `ass-renderer.js loads ${name} from snacks://app/vendor/jassub/wasm/`);
  }
  for (const platform of ['mac', 'win', 'linux']) {
    const config = structuredClone(pkg.build);
    const destination = path.join(os.tmpdir(), 'app');
    const packaged = [...packagedAppFiles(platform)].sort();
    for (const file of wasm) assert.ok(packaged.includes(file), `${platform}: ${file} is packaged`);
    // platformPackager.js: the matcher electron-builder hands its asar packer, getFileMatchers(config, "asarUnpack", …)[0].
    const matchers = getFileMatchers(config, 'asarUnpack', destination, { macroExpander: (s) => s, customBuildOptions: config[platform] ?? {}, globalOutDir: path.join(ROOT, 'dist'), defaultSrc: appDir });
    assert.ok(matchers, `${platform}: build.asarUnpack is set`);
    const unpackPattern = matchers[0].createFilter();
    const matched = packaged.filter((file) => unpackPattern(absolute(file), lstatSync(absolute(file))));
    assert.deepEqual(matched, wasm, `${platform}: asarUnpack matches JASSUB's .wasm files and no other packaged file`);
    // asarUtil.js AsarPackager.processFileSets: how each archive entry is marked, directories (an unpacked directory unpacks
    // every file in it) and the smart unpack of native node modules included, with the asar options {} that
    // computeAsarOptions returns for an unset build.asar.
    const files = packaged.map(absolute);
    const fileSet = { src: appDir, destination, files, metadata: new Map(files.map((file) => [file, lstatSync(file)])) };
    const packer = new AsarPackager({ info: { getWorkspaceRoot: async () => appDir } }, { defaultDestination: destination, resourcePath: path.join(os.tmpdir(), 'resources'), options: {}, unpackPattern });
    const entries = await packer.processFileSets([packer.orderFileSet(fileSet)]);
    const unpacked = entries.filter((entry) => entry.unpacked).map((entry) => entry.path.split(path.sep).join('/')).sort();
    assert.deepEqual(unpacked, wasm, `${platform}: app.asar.unpacked/ gets JASSUB's .wasm files and nothing else`);
  }
  assert.equal(pkg.build.asar, undefined, 'build.asar is unset: an asar with electron-builder\'s default options');
});

test('the Linux AppImage starts without Chromium\'s sandbox only when the launcher had to, and the same note module ships in both apps', () => {
  const { runsUnsandboxed } = require('../electron/linux-sandbox.cjs');
  const base = { platform: 'linux', appImage: true, noSandbox: true };
  assert.equal(runsUnsandboxed(base), true, 'electron-builder\'s AppRun added --no-sandbox: start, and note it once');
  assert.equal(runsUnsandboxed({ ...base, noSandbox: false }), false, 'a sandbox-capable host never sees the note');
  assert.equal(runsUnsandboxed({ ...base, appImage: false }), false, 'the .deb and tar.gz are not concerned');
  assert.equal(runsUnsandboxed({ ...base, platform: 'win32' }), false);
  const shared = path.join(ROOT, '..', '..', 'electron-app', 'linux-sandbox.js');
  if (existsSync(shared)) assert.equal(readFileSync(path.join(ROOT, 'electron', 'linux-sandbox.cjs'), 'utf8'), readFileSync(shared, 'utf8'), 'the same file in both apps');
});
