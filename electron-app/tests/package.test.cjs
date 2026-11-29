const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { readFileSync, readdirSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');

const app = path.resolve(__dirname, '..');
const pkg = require('../package.json');
const lf = (text) => text.replace(/\r\n?/g, '\n').trimEnd();

test('THIRD-PARTY-NOTICES.txt is current and names every npm package the app ships, with its licence text', () => {
    const check = spawnSync(process.execPath, [path.join(app, 'scripts', 'third-party-notices.mjs'), '--check'], { encoding: 'utf8' });
    assert.equal(check.status, 0, `scripts/third-party-notices.mjs --check: ${check.stderr || check.stdout}`);

    const notice = readFileSync(path.join(app, 'THIRD-PARTY-NOTICES.txt'), 'utf8');
    const lock = require('../package-lock.json');
    const shipped = Object.entries(lock.packages).filter(([key, entry]) => key.startsWith('node_modules/') && !entry.dev && !entry.devOptional);
    assert.ok(shipped.some(([key]) => key === 'node_modules/electron-updater'), 'electron-updater is a production dependency');
    for (const [key, entry] of shipped) {
        const meta = require(path.join(app, key, 'package.json'));
        assert.ok(notice.includes(`\n${meta.name} ${entry.version}\n  Licence:  ${meta.license}\n`), `${meta.name} ${entry.version} (${meta.license}) is listed`);
        const own = readdirSync(path.join(app, key)).find((name) => /^(licen[cs]e|copying)(\.(md|txt))?$/i.test(name));
        if (own) assert.ok(notice.includes(lf(readFileSync(path.join(app, key, own), 'utf8'))), `${meta.name}'s ${own} is quoted whole`);
        else assert.ok(notice.includes(lf(readFileSync(path.join(app, 'licenses', `${meta.name}-LICENSE.txt`), 'utf8'))), `licenses/${meta.name}-LICENSE.txt for ${meta.name}, which ships no licence file`);
    }
    assert.ok(notice.includes('---- lazy-val 1.0.5: no licence file in the package; MIT per its package.json, author Vladimir Krivosheev; text below ----'));
    assert.ok(notice.includes('\nMIT License\n\nCopyright (c) Vladimir Krivosheev\n'), "lazy-val's MIT text names its author");
    assert.ok(!/^Copyright \(c\) <year> <copyright holders>$/m.test(notice), 'no unfilled MIT template');
});

test('the notices ship in the app resources on every platform, the Linux packages included', () => {
    assert.ok(pkg.build.extraResources.some((r) => r.from === 'THIRD-PARTY-NOTICES.txt' && r.to === 'THIRD-PARTY-NOTICES.txt'));
    const saved = process.env.SNACKS_LINUX_ARCH;
    try {
        for (const arch of ['x64', 'arm64']) {
            process.env.SNACKS_LINUX_ARCH = arch;
            delete require.cache[require.resolve('../electron-builder.linux.cjs')];
            const linux = require('../electron-builder.linux.cjs');
            assert.deepEqual(linux.extraResources.map((r) => [r.from, r.to]), [
                [`stage/linux-${arch}/backend`, 'backend'],
                [`stage/linux-${arch}/ffmpeg`, 'ffmpeg'],
                ['THIRD-PARTY-NOTICES.txt', 'THIRD-PARTY-NOTICES.txt'],
            ]);
        }
    } finally {
        if (saved === undefined) delete process.env.SNACKS_LINUX_ARCH; else process.env.SNACKS_LINUX_ARCH = saved;
        delete require.cache[require.resolve('../electron-builder.linux.cjs')];
    }
});

test('the Mac and Windows FFmpeg notices are written beside the binaries, which ship whole in resources/ffmpeg', () => {
    const ffmpeg = pkg.build.extraResources.find((r) => r.from === 'ffmpeg');
    assert.deepEqual([ffmpeg.to, ffmpeg.filter], ['ffmpeg', ['**/*']], 'the whole ffmpeg folder ships, licenses/ included');

    const gpl = readFileSync(path.join(app, 'licenses', 'GPL-3.0.txt'));
    const sha = require('node:crypto').createHash('sha256').update(gpl).digest('hex');
    const mac = readFileSync(path.join(app, 'scripts', 'ffmpeg-notices-mac.mjs'), 'utf8');
    assert.ok(mac.includes(`const GPL3_SHA256 = '${sha}'`), 'ffmpeg-notices-mac.mjs pins the SHA-256 of licenses/GPL-3.0.txt');
    for (const written of ["'LICENSE.txt'", "'SOURCE.txt'", "'licenses'"]) assert.ok(mac.includes(written), `the Mac notices write ${written}`);
    assert.match(readFileSync(path.join(app, 'scripts', 'bundle-ffmpeg-mac.sh'), 'utf8'), /\nnode .*\/ffmpeg-notices-mac\.mjs" "\$TARGET"\n/);

    const win = readFileSync(path.join(app, 'scripts', 'ffmpeg-notices-win.bat'), 'utf8');
    assert.match(win, /if exist "%FFDIR%\\LICENSE" set "FFLIC=LICENSE"/);
    assert.match(win, /if exist "%FFDIR%\\LICENSE\.txt" set "FFLIC=LICENSE\.txt"/);
    assert.match(win, /if not exist "%FFDIR%\\README\.txt" goto missing/);
    assert.match(win, /> "%FFDIR%\\SOURCE\.txt"/);
    for (const script of ['build-installer.bat', 'build-electron.bat']) {
        const text = readFileSync(path.join(app, '..', script), 'utf8');
        assert.match(text, /call electron-app\\scripts\\ffmpeg-notices-win\.bat\r?\nif %errorlevel% neq 0 \(/, `${script} stops when the notices are missing`);
    }
});

test('the Linux FFmpeg carries the GPL-3.0 text: gnu.org\'s copy, written beside SOURCE.txt and packed with it', () => {
    const gpl = readFileSync(path.join(app, 'licenses', 'GPL-3.0.txt'));
    const sha = require('node:crypto').createHash('sha256').update(gpl).digest('hex');
    const fetch = readFileSync(path.join(app, 'scripts', 'fetch-ffmpeg-linux.sh'), 'utf8');
    assert.ok(fetch.includes(`GPL3_SHA256="${sha}"`), 'fetch-ffmpeg-linux.sh pins the SHA-256 of licenses/GPL-3.0.txt');
    assert.match(fetch, /cp "\$GPL3_TEXT" "\$dest\/LICENSE\.txt"/);
    assert.match(gpl.toString('utf8'), /^\s*GNU GENERAL PUBLIC LICENSE\n\s*Version 3, 29 June 2007\n/);
    const build = readFileSync(path.join(app, '..', 'build-linux.sh'), 'utf8');
    assert.match(build, /cp "\$src\/LICENSE\.txt" "\$stage\/ffmpeg\/"/, 'build-linux.sh packs LICENSE.txt with the binaries');
});
