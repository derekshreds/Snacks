// Builds the native installer for the current OS: vendored renderer assets, then electron-builder, then a read of
// the Electron fuses in what was built: every fuse package.json's build.electronFuses sets must read
// back that way, or packaging fails. The read uses @electron/fuses, which electron-builder itself flips them with.
import { spawnSync } from 'node:child_process';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { createRequire } from 'node:module';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));

// build.electronFuses keys → @electron/fuses FuseV1Options names.
export const FUSE_NAMES = Object.freeze({
  runAsNode: 'RunAsNode',
  enableCookieEncryption: 'EnableCookieEncryption',
  enableNodeOptionsEnvironmentVariable: 'EnableNodeOptionsEnvironmentVariable',
  enableNodeCliInspectArguments: 'EnableNodeCliInspectArguments',
  enableEmbeddedAsarIntegrityValidation: 'EnableEmbeddedAsarIntegrityValidation',
  onlyLoadAppFromAsar: 'OnlyLoadAppFromAsar',
  loadBrowserProcessSpecificV8Snapshot: 'LoadBrowserProcessSpecificV8Snapshot',
  grantFileProtocolExtraPrivileges: 'GrantFileProtocolExtraPrivileges',
});
// build.electronFuses keys that are @electron/fuses OPTIONS, not fuses (nothing to read back): resetAdHocDarwinSignature
// re-signs a macOS binary ad hoc after the flip, so an unsigned local build still passes `codesign --verify` (a signed
// release is signed after the flip anyway: app-builder-lib platformPackager doAddElectronFuses → doSignAfterPack).
export const FUSE_OPTIONS = Object.freeze(new Set(['resetAdHocDarwinSignature']));
const ENABLED = '1'.charCodeAt(0);
const DISABLED = '0'.charCodeAt(0);

/**
 * Fuses that do not read back as configured. `wire` is getCurrentFuseWire()'s answer (index → char code),
 * `options` the FuseV1Options enum. An unknown key or a fuse this Electron lacks is a mismatch too.
 */
export function fuseMismatches(wire, electronFuses, options) {
  const out = [];
  for (const [key, want] of Object.entries(electronFuses ?? {})) {
    if (typeof want !== 'boolean' || FUSE_OPTIONS.has(key)) continue;
    const name = FUSE_NAMES[key];
    const index = name === undefined ? undefined : options[name];
    const raw = index === undefined ? undefined : wire[index];
    const got = raw === ENABLED ? true : raw === DISABLED ? false : null;
    if (got !== want) out.push({ fuse: key, want, got });
  }
  return out;
}

/** The Electron binaries electron-builder left in `dist` for a target: mac app bundles, win/linux unpacked folders. */
export function packagedBinaries(dist, target, { productName = 'Snacks Player' } = {}) {
  let entries;
  try { entries = readdirSync(dist, { withFileTypes: true }); } catch { return []; }
  const out = [];
  for (const entry of entries) {
    if (!entry.isDirectory()) continue;
    const dir = path.join(dist, entry.name);
    if (target === 'mac' && /^mac/.test(entry.name)) {
      for (const app of readdirSync(dir)) if (app.endsWith('.app')) out.push(path.join(dir, app));
    } else if (target === 'win' && /^win-.*unpacked$/.test(entry.name)) {
      out.push(path.join(dir, `${productName}.exe`));
    } else if (target === 'linux' && /^linux-.*unpacked$/.test(entry.name)) {
      // The executable is the one large file without an extension beside chrome-sandbox.
      const candidates = readdirSync(dir).filter(name => !name.includes('.') && name !== 'chrome-sandbox' && name !== 'chrome_crashpad_handler')
        .map(name => path.join(dir, name)).filter(file => statSync(file).isFile());
      out.push(...candidates);
    }
  }
  return out;
}

async function verifyFuses(target) {
  const config = JSON.parse(readFileSync(path.join(root, 'package.json'), 'utf8')).build ?? {};
  if (!config.electronFuses) return;
  // electron-builder's own copy (a dependency of app-builder-lib).
  const require = createRequire(path.join(root, 'node_modules', 'app-builder-lib', 'package.json'));
  const { getCurrentFuseWire, FuseV1Options } = require('@electron/fuses');
  const binaries = packagedBinaries(path.join(root, config.directories?.output ?? 'dist'), target, { productName: config.productName });
  if (!binaries.length) throw new Error('Packaging produced no Electron binary to check the fuses of.');
  for (const binary of binaries) {
    const problems = fuseMismatches(await getCurrentFuseWire(binary), config.electronFuses, FuseV1Options);
    if (problems.length) throw new Error(`Fuses in ${path.relative(root, binary)} do not match package.json: ${JSON.stringify(problems)}`);
    console.log(`Fuses verified: ${path.relative(root, binary)}`);
  }
}

async function main() {
  const native = { darwin: 'mac', win32: 'win', linux: 'linux' }[process.platform];
  const target = process.argv[2] ?? native;
  const arch = process.argv[3] ?? process.arch;
  if (!['mac', 'win', 'linux'].includes(target) || !['arm64', 'x64'].includes(arch)) throw new Error('Usage: npm run package -- [mac|win|linux] [arm64|x64]');
  if (target !== native) throw new Error('Package on the target OS so its native installer and signing tools are available.');

  const env = { ...process.env };
  delete env.ELECTRON_RUN_AS_NODE;
  // A signed Windows build reuses the exe electron-builder signed last time unless its key changes, and that key never
  // includes app.asar (winPackager signAndEditResources looks for it under dist\, not dist\win-unpacked\). The reused exe
  // carries the old asar's integrity hash, so with enableEmbeddedAsarIntegrityValidation it refuses to start.
  env.ELECTRON_BUILDER_DISABLE_BUILD_CACHE = 'true';
  for (const args of [
    [path.join(root, 'scripts', 'prepare-assets.mjs')],
    [path.join(root, 'node_modules', 'electron-builder', 'cli.js'), `--${target}`, `--${arch}`, '--publish', 'never'],
  ]) {
    const result = spawnSync(process.execPath, args, { cwd: root, stdio: 'inherit', shell: false, env });
    if (result.error) throw result.error;
    if (result.status !== 0) process.exit(result.status ?? 1);
  }
  await verifyFuses(target);
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  main().catch(error => {
    console.error(error.message);
    process.exit(1);
  });
}
