// Writes the licence notices that ship beside the Mac app's FFmpeg. electron-app/ffmpeg/ is packed whole into
// Snacks.app/Contents/Resources/ffmpeg/, so these travel with the binaries:
//   LICENSE.txt  the GPL-3.0 text (FFmpeg is configured with --enable-gpl --enable-version3): gnu.org's copy,
//                electron-app/licenses/GPL-3.0.txt, checked against its SHA-256;
//   SOURCE.txt   the FFmpeg version and its release source, the configuration the binary reports (the build folder
//                shortened to ~), how it was built, and every bundled library with its Homebrew formula, version,
//                licence and source (from the formula Homebrew installed it with);
//   licenses/    each bundled library's own licence files, copied from its Homebrew keg (licenses/<formula>/).
// A bundled library whose formula or licence file can't be found fails this script, so the notice is never partial.
//
// Usage: node electron-app/scripts/ffmpeg-notices-mac.mjs <ffmpeg-dir>   (run by bundle-ffmpeg-mac.sh)
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, readdirSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const fail = (message) => { console.error(`ffmpeg-notices-mac: ${message}`); process.exit(1); };
const target = process.argv[2] ? path.resolve(process.argv[2]) : fail('usage: ffmpeg-notices-mac.mjs <ffmpeg-dir>');
const repo = fileURLToPath(new URL('../..', import.meta.url));
const GPL3 = path.join(repo, 'electron-app', 'licenses', 'GPL-3.0.txt');
const GPL3_SHA256 = '3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986'; // https://www.gnu.org/licenses/gpl-3.0.txt
const BREW = process.env.HOMEBREW_PREFIX || '/opt/homebrew';
const FFMPEG_OWN = /^lib(avcodec|avdevice|avfilter|avformat|avutil|postproc|swresample|swscale)\./;
const LICENCE_FILE = /^(licen[cs]e|copying|notice|patents)([.-][\w.-]*)?$/i;

if (!existsSync(GPL3) || createHash('sha256').update(readFileSync(GPL3)).digest('hex') !== GPL3_SHA256) {
    fail(`${GPL3} is missing or is not gnu.org's GPL-3.0 text`);
}
const run = spawnSync(path.join(target, 'ffmpeg'), ['-hide_banner', '-version'], { encoding: 'utf8' });
if (run.status !== 0) fail(`${target}/ffmpeg -version failed: ${run.stderr || run.error}`);
const version = run.stdout.split('\n')[0].split(/\s+/)[2];
const configuration = (run.stdout.match(/^configuration: (.*)$/m)?.[1] ?? fail('ffmpeg reports no configuration'))
    .split(os.homedir()).join('~');

// Every bundled library that is not FFmpeg's own → the Homebrew formula whose lib/ holds a file of that name.
const formulas = readdirSync(path.join(BREW, 'opt')).sort();
const libraries = readdirSync(target).filter((name) => name.endsWith('.dylib') && !FFMPEG_OWN.test(name)).sort().map((lib) => {
    const opt = formulas.find((f) => existsSync(path.join(BREW, 'opt', f, 'lib', lib)))
        ?? fail(`no Homebrew formula in ${BREW}/opt has lib/${lib}`);
    const keg = realpathSync(path.join(BREW, 'opt', opt));
    // The formula Homebrew installed the keg with (opt/ also holds aliases, such as openssl → openssl@4).
    const rbName = readdirSync(path.join(keg, '.brew')).find((name) => name.endsWith('.rb')) ?? fail(`${keg}/.brew has no formula`);
    const formula = rbName.slice(0, -'.rb'.length);
    const rb = readFileSync(path.join(keg, '.brew', rbName), 'utf8');
    const url = rb.match(/^\s+url\s+"([^"]+)"(?:,\s*(?:tag|revision):\s*"([^"]+)")?/m) ?? fail(`${formula}.rb has no url`);
    const licence = (rb.match(/^\s+license\s+(.+)$/m)?.[1] ?? fail(`${formula}.rb has no license`)).replace(/"/g, '');
    const files = readdirSync(keg).filter((name) => LICENCE_FILE.test(name)).sort();
    if (files.length === 0) fail(`${formula} ${path.basename(keg)} (${lib}) has no licence file in ${keg}`);
    return { lib, formula, version: path.basename(keg), keg, source: url[2] ? `${url[1]} at ${url[2]}` : url[1], licence, files };
});

copyFileSync(GPL3, path.join(target, 'LICENSE.txt'));
rmSync(path.join(target, 'licenses'), { recursive: true, force: true });
for (const { formula, keg, files } of libraries) {
    mkdirSync(path.join(target, 'licenses', formula), { recursive: true });
    for (const file of files) copyFileSync(path.join(keg, file), path.join(target, 'licenses', formula, file));
}
const kegs = [...new Map(libraries.map((l) => [l.formula, l])).values()];
writeFileSync(path.join(target, 'SOURCE.txt'), [
    `FFmpeg in this folder: FFmpeg ${version}, built from its release source`,
    `  https://ffmpeg.org/releases/ffmpeg-${version}.tar.xz`,
    'by electron-app/scripts/build-ffmpeg-mac.sh in the Snacks sources (https://github.com/derekshreds/Snacks), with the',
    'configuration the binary reports:',
    `  ${configuration}`,
    '',
    'It links GPL libraries (x264, x265) and is configured with --enable-gpl --enable-version3, so it is licensed under the',
    'GNU General Public License, version 3 or later: the licence text is LICENSE.txt beside this file. Its complete',
    'corresponding source is the FFmpeg release source above, that build script, and the library sources below.',
    '',
    'Libraries bundled beside the executables, from Homebrew (each formula\'s own licence files are in licenses/<formula>/):',
    ...kegs.flatMap((k) => [
        `  ${k.formula} ${k.version} (${k.licence}): ${libraries.filter((l) => l.formula === k.formula).map((l) => l.lib).join(', ')}`,
        `    source: ${k.source}`,
        `    licence files: ${k.files.map((f) => `licenses/${k.formula}/${f}`).join(', ')}`,
    ]),
    '',
].join('\n'));
console.log(`  wrote LICENSE.txt, SOURCE.txt and licenses/ (${kegs.length} Homebrew formulas) into ${target}`);
