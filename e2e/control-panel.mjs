// Browser smoke test for an isolated standalone Snacks instance with sign-in
// off. Run with the media server on or off. The browser blocks API writes.
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const { chromium } = require(process.env.E2E_PLAYWRIGHT_CORE || '../players/desktop/node_modules/playwright-core');
const base = new URL(process.argv[2]);
const browser = await chromium.launch({ executablePath: process.env.E2E_CHROMIUM });
const desktop = { width: 1360, height: 820 };
const phone = { width: 390, height: 844 };
const errors = [];
const writes = [];

try {
    const page = await browser.newPage({ viewport: desktop, reducedMotion: 'reduce', hasTouch: true });
    const $ = selector => page.locator(selector);
    page.setDefaultTimeout(8000);
    page.on('pageerror', error => errors.push(error.message));
    const encodes = Array.from({length: 25}, (_, i) => ({
        fileName: i % 2 ? 'A short movie.mkv' : 'LongSeriesName'.repeat(8) + ' - Part 2 (2025).mkv',
        originalSizeBytes: 32000000000, encodedSizeBytes: 12100000000, bytesSaved: 19900000000,
        originalCodec: 'h264', encodedCodec: 'hevc', deviceId: 'nvidia', completedAt: '2025-11-29T12:00:00Z',
    }));
    await page.route('**/api/**', route => {
        const request = route.request();
        const path = new URL(request.url()).pathname;
        if (request.method() === 'GET' && path === '/api/dashboard/top-savings') return route.fulfill({json: encodes.slice(0, 10)});
        if (request.method() === 'GET' && path === '/api/dashboard/recent') return route.fulfill({json: encodes});
        if (request.method() === 'GET' && path === '/api/notifications/config') {
            const url = 'https://example.invalid/webhooks/' + '1234567890'.repeat(16);
            return route.fulfill({ json: { destinations: [
                { type: 'webhook', name: 'Discord', url, enabled: true, hasSecret: true },
                { type: 'webhook', name: 'Long'.repeat(40), url, enabled: false },
                { type: 'ntfy', name: 'Updates', url, enabled: true },
                { type: 'apprise', name: '', url, enabled: true },
            ] } });
        }
        if (request.method() === 'GET') return route.continue();
        writes.push(request.method() + ' ' + path);
        return route.abort();
    });
    await page.goto(base.origin);
    assert.equal(await $('.app-brand').innerText(), 'snacks');
    assert.equal(await $('.app-footer strong').innerText(), 'snacks');
    assert((await page.title()).endsWith('· snacks'));
    await $('#clusterSummary span').first().waitFor();
    // An alert triggered by a toolbar action must leave the next action usable.
    await $('#pauseResumeBtn').hover();
    await page.evaluate(() => window.showToast('Queue paused — current encode will finish', 'info'));
    await $('#toast-container .toast.show').waitFor();
    await $('#openLibraryBtn').click({timeout: 1500});
    await $('#libraryModal.open').waitFor();
    await page.keyboard.press('Escape');
    assert(await $('#clusterPanelBody').isHidden(), 'cluster starts with a compact summary');
    if (await $('#queuePreset').isVisible()) {
        await $('[data-onboard=preset]').click();
        await $('#generalTab.active').waitFor();
        await page.keyboard.press('Escape');
        await $('[data-onboard=watch]').click();
        await $('#libraryTab.active').waitFor();
        await page.keyboard.press('Escape');
    }
    await $('#clusterToggle').click();
    await $('#clusterNodesContainer .local-node').waitFor();
    await $('#clusterPanelBody.show').waitFor();
    const links = await $('.nav-pages a').evaluateAll(nodes => nodes.map(a => a.pathname));
    const enabled = await $('#mediaServerNav').isVisible();
    assert.equal(links.length, enabled ? 13 : 4);
    for (const path of links) {
        await page.setViewportSize(desktop);
        if (path.startsWith('/media-server')) await $('.server-menu-toggle').click();
        await $('.nav-pages a[href="' + path + '"]').click();
        await page.waitForURL(new URL(path, base).href);
        if (path === '/media-server') await $('#mediaServerOverviewLive').waitFor();
        if (path === '/dashboard') {
            await $('#savingsChart').waitFor();
            assert.equal(await $('.dashboard-hero .hero-card').count(), 4);
            assert.equal(await $('.dashboard-hero .hero-spark').count(), 4);
            // A narrow desktop column still has one full-width row per file. Hovering a
            // row, including after scrolling past the sticky header, must not reflow it.
            const table = $('#topSavingsTable');
            const rows = table.locator('tbody tr');
            await rows.nth(9).waitFor();
            await page.evaluate(() => document.fonts.ready);
            const layout = () => table.evaluate(t => [...t.tBodies[0].rows].map(row =>
                [row.offsetTop, row.offsetWidth, row.offsetHeight, ...[...row.cells].map(cell => cell.offsetLeft)]));
            for (const width of [1200, 1360, 390, 1280]) {
                await page.setViewportSize({width, height: 844});
                await page.mouse.move(1, 1);
                const before = await layout();
                assert.equal(await table.locator('thead').isVisible(), width >= 460, 'savings header at ' + width);
                assert(await table.evaluate(t => [...t.tBodies[0].rows].every(row => {
                    if (Math.abs(row.offsetWidth - t.clientWidth) > 1) return false;
                    if (!t.tHead.offsetHeight) return true;
                    return [...row.cells].every((cell, i) => Math.abs(cell.offsetLeft - t.tHead.rows[0].cells[i].offsetLeft) <= 1);
                })), 'savings rows must match the table at ' + width);
                for (const index of [0, 4, 9]) {
                    await rows.nth(index).evaluate(r => r.scrollIntoView({block: 'center', behavior: 'instant'}));
                    await rows.nth(index).hover();
                    assert.deepEqual(await layout(), before, 'hover moved savings rows at ' + width);
                }
                if (width >= 736) assert(await $('#recentTable .dash-when').first().evaluate(cell => {
                    const range = document.createRange();
                    range.selectNodeContents(cell);
                    return range.getClientRects().length === 1;
                }), 'recent encode dates stay on one line');
            }
        }
        await $('.page-heading h1').waitFor();
        assert.equal(await $('.bar-tools #openLibraryBtn:visible').count(), 1);
        assert.equal(await $('.bar-tools #pauseResumeBtn:visible').count(), 1);
        assert.equal(await $('.nav-pages [aria-current]').getAttribute('href'), path);
        for (const width of [1360, 992, 768, 390, 320]) {
            await page.setViewportSize({ width, height: 844 });
            assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), path + ' at ' + width);
        }
    }

    await page.setViewportSize(phone);
    const checkMobileNav = async () => assert(await $('#appNav').evaluate(nav => {
        const controls = nav.querySelector('.nav-pages').getBoundingClientRect();
        const { clientWidth, clientHeight } = document.documentElement; // exclude the browser's scrollbars
        return controls.bottom <= clientHeight && controls.height >= 44 &&
            [1, clientWidth / 2, clientWidth - 2].every(x => nav.contains(document.elementFromPoint(x, clientHeight - 1)));
    }), 'controls stay visible and the nav covers the bottom pixel across the screen');
    await checkMobileNav();
    if (enabled) {
        await $('.server-menu-toggle').tap();
        await $('#serverMenu a[href="/media-server/now-playing"]').tap();
        await page.waitForURL(new URL('/media-server/now-playing', base).href);
        await $('#serverMenu').waitFor({state:'hidden'});
    }
    await $('.nav-pages a[href="/"]').tap();
    await $('#clusterNodesContainer .local-node').waitFor();
    assert(await $('#clusterPanelBody').isVisible(), 'expanded cluster survives navigation');
    await $('#clusterToggle').tap();
    await $('#clusterPanelBody').waitFor({ state: 'hidden' });
    await $('#queueFilterTabs button').first().waitFor();
    await $('#queueFilterTabs [data-filter="Failed"]').tap();
    await $('#queueFilterTabs [data-filter="Failed"][aria-pressed=true]').waitFor();
    assert.equal(await $('#failedCount').count(), 1);
    await $('.filter-clear').tap();
    await $('.queue-panel[data-view=""]').waitFor();
    await $('#openLibraryBtn').tap();
    await $('#libraryModal.open').waitFor();
    await page.keyboard.press('Escape');
    await $('#openSettingsBtn').tap();
    const sections = await $('#settingsPicker option').evaluateAll(options => options.map(o => o.value));
    assert.equal(sections.length, 15);
    for (const id of sections) {
        await $('#settingsPicker').selectOption(id);
        await $('#' + id + '.active').waitFor();
        if (id === 'mediaServerTab') await $('#mediaServerSettingsPanel').waitFor();
        if (id === 'integrationsTab') {
            const rows = $('#notificationDestinations .notification-dest-row');
            await $('#integrationsTab details:has(#notificationDestinations) > summary').tap();
            await rows.last().waitFor();
            assert.equal(await rows.count(), 4);
            assert.equal(await rows.locator('[data-secret]').count(), 2);
            assert.equal(await rows.first().locator('.dest-name').innerText(), 'Discord');
            await $('#plexTestResult').evaluate(el => {
                el.closest('details').open = true;
                el.textContent = 'Connection failed at https://example.invalid/' + 'x'.repeat(150);
            });
            for (const width of [320, 390, 768, 992, 1024, 1360]) {
                await page.setViewportSize({ width, height: 844 });
                assert(await rows.evaluateAll(items => items.every((row, i) => {
                    const name = row.querySelector('.dest-name');
                    const secret = row.querySelector('[data-secret]');
                    return row.scrollWidth <= row.clientWidth + 1
                        && name.offsetHeight <= parseFloat(getComputedStyle(name).lineHeight) + 1
                        && (i === 1 || name.scrollWidth <= name.clientWidth + 1)
                        && row.querySelector('.dest-url').clientWidth > 80
                        && (!secret || secret.clientWidth >= 180)
                        && [...row.querySelectorAll('button')].every(b => b.offsetWidth >= 32);
                })), 'destination labels and controls at ' + width);
                assert(await $('#testPlex').evaluate(b => b.offsetHeight < 50 && b.scrollWidth <= b.clientWidth + 1),
                    'a long connection error must leave the Test button intact at ' + width);
            }
            await page.setViewportSize(phone);
            await $('#integrationsTab details[open]').evaluateAll(details => details.forEach(d => { d.open = false; }));
        }
        assert(await $('#settingsModal .tab-content').evaluate(el => el.scrollWidth <= el.clientWidth + 1), id);
    }

    // Go directly into collapsed groups. Search and section changes must
    // never mutate the settings (the app auto-saves encoder form input).
    const search = $('#settingsSearch');
    for (const [query, id] of [['target bitrate', 'settingsTargetBitrate'], ['Plex token', 'plexToken'],
                               ['wrong PIN', 'mediaServerPinLockoutFreeFailures']]) {
        await search.fill(query);
        await $('#settingsMatches [role=option]').first().tap();
        await $('#' + id).waitFor();
        assert.equal(await page.evaluate(() => document.activeElement.id), id);
    }
    await page.keyboard.press('Escape');
    await page.setViewportSize(desktop);
    await page.keyboard.press('Control+k');
    await search.fill('video policies');
    await search.press('Enter');
    await $('#policiesTab.active').waitFor();
    await $('[data-policy-target="policyImpact"]').click();
    assert(await $('#policyImpact').evaluate(el => el.getBoundingClientRect().top < innerHeight));

    // Simulate the same role notification the cluster dashboard delivers.
    // No cluster configuration is written.
    await page.evaluate(async () => {
        const { applySettingsRoleVisibility } = await import('/js/settings/settings-tabs.js');
        applySettingsRoleVisibility('node');
    });
    assert.deepEqual(await $('#settingsPicker option').evaluateAll(options => options.map(o => o.value)),
        ['integrationsTab', 'clusterTab', 'systemTab', 'updatesTab', 'advancedTab']);
    await $('#integrationsTab.active #nodeSyncStatus').waitFor();
    await $('#clusterTabLink').press('ArrowDown');
    await $('#systemTab.active').waitFor();
    await search.fill('target bitrate');
    assert.equal(await $('#settingsMatches [role=option]').count(), 0);
    await page.waitForTimeout(800); // allow the 600 ms encoder auto-save debounce to fire if miswired
    // Job inspection uses the existing queue response, even when it is a
    // pending row with only a path and creation time. Keep test names local.
    const sample = {
        id: 'mf-123', status: 'Pending', kind: 'Video', size: 300000,
        path: '/Films/One & Two/<title>.mkv', fileName: 'One & Two.mkv',
        createdAt: '2026-03-05T12:15:00Z', bitrate: 3000, length: 900,
    };
    const active = {
        ...sample, id: 'ui-active', path: '/Films/Other.mkv', status: 'Processing', progress: 37,
        fileName: 'Long title ' + '2160p.WebRip.HEVC10.'.repeat(8) + 'mkv',
        videoProfileName: 'Main10', videoRuleName: 'High resolution <4K>', videoEncoderName: 'libx265',
    };
    await page.route('**/api/queue/stats', route =>
        route.fulfill({ json: { pending: 1, processing: 1, completed: 0, failed: 0, total: 2 } }));
    await page.route('**/api/queue/items?*', route =>
        route.fulfill({ json: { items: [sample], total: 1, processing: [active] } }));
    await page.setViewportSize(phone);
    await page.reload();
    const file = $('#work-item-mf-123 .work-file');
    await file.waitFor();
    assert.equal(await file.getAttribute('title'), sample.fileName);
    assert.equal(await file.locator('.work-extension').textContent(), '.mkv');
    await file.tap();
    assert.equal(await $('#job-facts-mf-123 h2').textContent(), sample.fileName);
    assert.equal(await file.getAttribute('aria-expanded'), 'true');
    assert.equal(await $('#job-facts-mf-123 .source-path dd').textContent(), sample.path);
    assert(await $('#job-facts-mf-123').getByText('Added', {exact: true}).isVisible());
    await page.keyboard.press('Escape');
    assert(await $('#job-facts-mf-123').isHidden());

    const transfer = $('#work-item-ui-active');
    assert.equal(await transfer.locator('.progress-label').textContent(), '37%');
    assert.equal(await transfer.getByRole('progressbar').getAttribute('aria-valuenow'), '37');

    // Reduced motion masks Bootstrap's backwards stripe animation. Only
    // the highlight should move while the reported percentage is steady.
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    await $('#work-item-ui-active[data-in-view]').waitFor();
    const motion = await transfer.getByRole('progressbar').evaluate(bar => ({
        fill: getComputedStyle(bar).animationName,
        highlight: getComputedStyle(bar, '::after').animationName,
    }));
    assert.deepEqual(motion, { fill: 'none', highlight: 'loading-shine' });
    await page.emulateMedia({ reducedMotion: 'reduce' });

    assert.equal(await $('#processingCount').textContent(), '1');
    assert.equal(await $('#pendingCount').textContent(), '1');
    assert(await transfer.locator('.work-summary [data-action="log"]').isVisible());
    assert(await file.locator('..').locator('[data-action="prioritize"]').isVisible());
    await $('#queueFilterTabs [data-filter="Active"]').tap();
    await $('#activeFilter').fill('other encode');
    await $('#activeEmpty').waitFor();
    assert(await transfer.isHidden());
    await $('#activeFilter').fill('libx265');
    await transfer.waitFor();
    assert(await file.isHidden());
    await $('.filter-clear').tap();
    assert(await transfer.locator('.work-facts').isHidden());
    await transfer.locator('.work-file').tap();
    assert(await transfer.locator('.work-facts').getByText(active.videoProfileName, {exact: true}).isVisible());
    assert(await transfer.getByText(active.videoRuleName, {exact: true}).isVisible());
    assert(await transfer.locator('.work-facts').getByRole('button', {name: 'View log'}).isVisible());
    assert(await transfer.locator('.work-facts').getByRole('button', {name: 'Stop or cancel'}).isVisible());
    assert(await transfer.locator('.work-facts').getByText(active.videoEncoderName, {exact: true}).isVisible());
    await page.setViewportSize({ width: 320, height: 700 });
    assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    await transfer.getByRole('button', {name: 'Close job details'}).tap();
    assert(await transfer.locator('.work-facts').isHidden());
    await page.evaluate(async job => {
        const { updateWorkItemDom } = await import('/js/queue/work-item-renderer.js');
        const row = document.getElementById('work-item-ui-active');
        updateWorkItemDom(row, { ...job, status: 'Downloading', transferProgress: 81 });
        row.dataset.status = 'Downloading';
    }, active);
    assert.equal(await transfer.locator('.progress-label').textContent(), '81%');
    assert.equal(await transfer.getByRole('progressbar').getAttribute('aria-valuenow'), '81');
    assert.equal(await transfer.getByRole('progressbar').getAttribute('aria-label'), 'Downloading');

    // Dispatch hands a database-backed pending row a new job id. Keep
    // its disclosure open and remove the stale pending row.
    await file.tap();
    await page.evaluate(async item => {
        const { QueueManager } = await import('/js/queue/queue-manager.js');
        const manager = new QueueManager({ pauseControl: { loadFromServer() {} } });
        await manager.loadItems();
        manager.updateItem({ ...item, id: 'live-job', status: 'Processing', progress: 11 });
    }, sample);
    assert.equal(await $('#work-item-mf-123').count(), 0);
    assert.equal(await $('#work-item-live-job .work-file').getAttribute('aria-controls'), 'job-facts-live-job');
    assert(await $('#job-facts-live-job').isVisible());
    assert.equal(await $('#pendingCount').textContent(), '0');
    assert.equal(await $('#processingCount').textContent(), '2');
    // All live rows remain compact, including on a large cluster.
    const jobs = Array.from({length: 120}, (_, n) => ({
        ...active, id: 'worker-job-' + n, assignedNodeName: 'node-' + n,
        fileName: 'Film ' + (n + 1) + '.mkv', progress: n % 101,
    }));
    await page.route('**/api/queue/stats', route =>
        route.fulfill({json: {pending: 120000, processing: jobs.length, total: jobs.length + 120000}}));
    await page.route('**/api/queue/items?*', route =>
        route.fulfill({json: {items: [sample], total: 120000, processing: jobs}}));
    await page.reload();
    await $('#work-item-worker-job-119').waitFor({state: 'attached'});
    for (const viewport of [desktop, phone, { width: 320, height: 720 }]) {
        await page.setViewportSize(viewport);
        const visible = await page.evaluate(() => {
            const tabs = document.getElementById('appNav');
            const bottom = getComputedStyle(tabs).position === 'fixed' ? tabs.getBoundingClientRect().top : innerHeight;
            const rows = Array.from(document.querySelectorAll('#processingContainer .work-summary'));
            return rows.filter(row => row.getBoundingClientRect().bottom <= bottom).length;
        });
        assert(visible >= (viewport.width === desktop.width ? 12 : viewport.width === phone.width ? 4 : 3));
        assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
    await $('#queueFilterTabs [data-filter="Active"]').tap();
    await $('.queue-panel[data-view="Active"]').waitFor();
    await $('#activeFilter').fill('node-119');
    assert.equal(await $('#processingContainer .work-item:visible').count(), 1);

    // Full queue pages fill both grid widths. An expanded cluster scrolls
    // away with the page while the main navigation stays in reach.
    const pending = Array.from({ length: 87 }, (_, n) => ({ ...sample, id: 'mf-' + n }));
    await page.route('**/api/queue/stats', route =>
        route.fulfill({ json: { pending: pending.length, processing: 2, total: pending.length + 2 } }));
    await page.route('**/api/queue/items?*', route => {
        const params = new URL(route.request().url()).searchParams;
        const skip = Number(params.get('skip'));
        const items = pending.slice(skip, skip + Number(params.get('limit')));
        return route.fulfill({ json: { items, total: pending.length, processing: jobs.slice(0, 2) } });
    });
    await page.setViewportSize(desktop);
    await page.reload();
    await $('#work-item-mf-0').waitFor();
    const queued = $('#workItemsContainer .work-item');
    assert.equal(await queued.count(), 24);
    const checkPagerGap = async () => assert(await page.evaluate(() => {
        const grid = document.getElementById('workItemsContainer');
        const pager = document.querySelector('#queuePagination nav');
        return pager.getBoundingClientRect().top - grid.getBoundingClientRect().bottom
            >= parseFloat(getComputedStyle(grid).rowGap) - 0.1;
    }), 'the paginator clears the last row by at least one card gap');
    await checkPagerGap();
    await $('#clusterToggle').click();
    await $('#clusterPanelBody.show').waitFor();
    await $('#queuePagination').scrollIntoViewIfNeeded();
    assert(await $('.queue-overview').evaluate(el => el.getBoundingClientRect().bottom <= 0));
    let releasePage;
    const nextPage = new Promise(resolve => { releasePage = resolve; });
    await page.route('**/api/queue/items?*skip=24', async route => {
        await nextPage;
        return route.fallback();
    }, {times: 1});
    const next = $('[data-page-action="next"]');
    await next.click();
    const checkPending = async button => assert(await button.evaluate(el =>
        el.getAttribute('aria-busy') === 'true' && parseFloat(getComputedStyle(el, '::after').height) > 0));
    await checkPending(next);
    assert(await $('#work-item-mf-0').isVisible());
    releasePage();
    await $('#work-item-mf-24').waitFor();
    assert.equal(await $('.queue-panel [aria-busy]').count(), 0);
    assert.equal(await queued.count(), 24);
    await $('[data-page-action="last"]').click();
    await $('#work-item-mf-72').waitFor();
    assert.equal(await queued.count(), 15);
    assert.equal(await $('#processingContainer .work-item').count(), 2);
    await page.setViewportSize(phone);
    await checkPagerGap();

    // A mobile toolbar can shift the compositor's fixed layer by a few pixels.
    // Check the actual box, including while bright pending cards scroll behind it.
    await $('#appNav').evaluate(nav => { nav.style.translate = '0 -2.5px'; });
    for (const top of [250, 620, 0]) {
        await page.evaluate(y => scrollTo({ top: y, behavior: 'instant' }), top);
        await checkMobileNav();
    }
    await $('#appNav').evaluate(nav => { nav.style.translate = ''; });

    // Hold Completed in flight. Active has a hidden page of pending jobs and
    // a paginator. Neither may surface, even if Failed finishes first.
    let releaseCompleted;
    const delayed = new Promise(resolve => { releaseCompleted = resolve; });
    await page.route('**/api/queue/items?*', async route => {
        const status = new URL(route.request().url()).searchParams.get('status');
        if (!status) return route.fallback();
        if (status === 'Completed') await delayed;
        return route.fulfill({ json: {
            items: [{ ...sample, id: 'test-' + status, status }], total: 1, processing: jobs.slice(0, 2),
        } });
    });
    await $('#queueFilterTabs [data-filter="Active"]').tap();
    await $('.queue-panel[data-view="Active"]').waitFor();
    const request = page.waitForRequest('**/api/queue/items?*status=Completed');
    await $('#queueFilterTabs [data-filter="Completed"]').tap();
    const slow = await request;
    const nextPaint = () => page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
    await nextPaint();
    await checkPending($('#queueFilterTabs [data-filter="Completed"]'));
    assert(await $('#waitingSection').isHidden());
    assert.equal(await $('#processingContainer .work-item:visible').count(), 2);
    await $('#queueFilterTabs [data-filter="Failed"]').tap();
    await $('#work-item-test-Failed').waitFor();
    assert.equal(await $('.queue-panel [aria-busy]').count(), 0);
    releaseCompleted();
    await (await slow.response()).finished();
    await nextPaint();
    assert.equal(await $('#queueTitle').textContent(), 'Failed');
    assert.deepEqual(await queued.evaluateAll(rows => rows.map(row => row.dataset.status)), ['Failed']);
    assert.equal(await $('#queuePagination nav').count(), 0);

    // Abbreviations must not replace the accessible totals. A diagnostic
    // with no line breaks must not force the job, dialog or page wider.
    const failure = {
        ...sample, id: 'big-error', status: 'Failed',
        fileName: 'Media.part.'.repeat(24) + 'mkv',
        errorMessage: 'Transcoder failed.\n' + 'a'.repeat(5000) + ' <end>',
    };
    await page.route('**/api/queue/stats', route => route.fulfill({
        json: {pending: 123456789, processing: 0, completed: 1098765432, failed: 34567890, total: 1256790111}
    }));
    await page.route('**/api/queue/items?*', route => route.fulfill({
        json: {items: [failure], processing: [], total: 34567890}
    }));
    await page.reload();
    const message = $('#work-item-big-error .work-info .job-notice');
    await message.waitFor();
    const completed = $('#queueFilterTabs [data-filter="Completed"]');
    assert((await completed.getAttribute('aria-label')).includes(await page.evaluate(() => (1098765432).toLocaleString())));
    for (const width of [320, 390, 768, 961, 992, 1280]) {
        await page.setViewportSize({width, height: 780});
        assert(await page.evaluate(() => {
            const elements = document.querySelectorAll('#queueFilterTabs button,.work-info,.work-summary,.queue-summary');
            return document.documentElement.scrollWidth <= innerWidth &&
                [...elements].every(el => el.scrollWidth <= el.clientWidth + 1);
        }), 'count or card overflow at width ' + width);
    }
    await page.setViewportSize({width: 320, height: 710});
    await $('#queueFilterTabs [data-filter="Failed"]').tap();
    await $('.queue-panel[data-view="Failed"]').waitFor();
    assert.equal(await $('#queueTitle').getAttribute('data-count'), await page.evaluate(() => (34567890).toLocaleString()));
    await message.tap();
    const diagnostic = $('.work-facts.open .job-notice');
    assert.equal(await diagnostic.textContent(), failure.errorMessage);
    assert(await diagnostic.evaluate(el => el.scrollHeight > el.clientHeight && el.scrollWidth <= el.clientWidth + 1));
    assert(await $('.work-facts.open .retry-btn').isVisible());
    await page.keyboard.press('Escape');
    assert.deepEqual(writes, []);
    assert.deepEqual(errors, []);
    console.log(`Passed: ${links.length} pages, ${sections.length} settings sections, touch, keyboard and worker visibility.`);
} finally {
    await browser.close();
}
