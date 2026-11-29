const assert = require('node:assert/strict');
const { readFile } = require('node:fs/promises');
const path = require('node:path');
const test = require('node:test');
const { pathToFileURL } = require('node:url');

const repoRoot = path.resolve(__dirname, '..', '..');

async function importBrowserModule(relativePath) {
    const source = await readFile(path.join(repoRoot, relativePath), 'utf8');
    const dataUrl = `data:text/javascript;base64,${Buffer.from(source).toString('base64')}`;
    return import(`${dataUrl}#${Date.now()}-${Math.random()}`);
}

test('escapeHtml protects both text and attribute contexts', async () => {
    const { escapeHtml } = await importBrowserModule('Snacks/wwwroot/js/utils/dom.js');

    assert.equal(escapeHtml(null), '');
    assert.equal(
        escapeHtml(`<img src=x onerror="alert('x')">&`),
        '&lt;img src=x onerror=&quot;alert(&#39;x&#39;)&quot;&gt;&amp;');
});

test('queue API serializes pagination, status, and retry payloads', async () => {
    const requests = [];
    global.fetch = async (url, options = {}) => {
        requests.push({ url, options });
        return { ok: true, json: async () => ({ success: true }) };
    };

    const { queueApi } = await importBrowserModule('Snacks/wwwroot/js/api.js');
    await queueApi.getItems(50, 100, 'Pending');
    await queueApi.retry('/media/A & B.mkv');

    assert.equal(requests[0].url, '/api/queue/items?limit=50&skip=100&status=Pending');
    assert.equal(requests[0].options.method, undefined);
    assert.equal(requests[1].url, '/api/queue/retry');
    assert.equal(requests[1].options.method, 'POST');
    assert.deepEqual(JSON.parse(requests[1].options.body), { filePath: '/media/A & B.mkv' });
});

test('API helpers reject non-success responses with actionable context', async () => {
    global.fetch = async () => ({ ok: false, status: 503 });
    const { settingsApi } = await importBrowserModule('Snacks/wwwroot/js/api.js');

    await assert.rejects(settingsApi.get(), /GET \/api\/settings → 503/);
});

test('library paths are URL encoded before browsing', async () => {
    let requestedUrl = null;
    global.fetch = async url => {
        requestedUrl = url;
        return { ok: true, json: async () => ({}) };
    };
    const { libraryApi } = await importBrowserModule('Snacks/wwwroot/js/api.js');

    await libraryApi.getSubdirectories('/media/TV & Movies');
    assert.equal(
        requestedUrl,
        '/api/library/subdirectories?directoryPath=%2Fmedia%2FTV%20%26%20Movies');
});

test('Luna status is never cached and capability labels are pluralized correctly', async () => {
    const requests = [];
    global.fetch = async (url, options = {}) => {
        requests.push({ url, options });
        return { ok: true, json: async () => ({ connected: true, online: true, capabilities: [] }) };
    };

    const { integrationsApi } = await importBrowserModule('Snacks/wwwroot/js/api.js');
    await integrationsApi.getLunaStatus();
    assert.equal(requests[0].url, '/api/integrations/luna/status');
    assert.equal(requests[0].options.cache, 'no-store');

    const { formatLunaCapabilitySummary } = await importBrowserModule(
        'Snacks/wwwroot/js/settings/luna-status.js');
    assert.equal(formatLunaCapabilitySummary([]), '0 capabilities enabled');
    assert.equal(formatLunaCapabilitySummary(['radarr.catalog.search']), '1 capability enabled');
    assert.equal(
        formatLunaCapabilitySummary(['radarr.catalog.search', 'radarr.library.read']),
        '2 capabilities enabled');
});

test('the public Luna settings UI is pinned to the official endpoint', async () => {
    const [model, view, panel, styles] = await Promise.all([
        readFile(path.join(repoRoot, 'Snacks/Models/IntegrationConfig.cs'), 'utf8'),
        readFile(path.join(repoRoot, 'Snacks/Views/Shared/_IntegrationSettings.cshtml'), 'utf8'),
        readFile(path.join(repoRoot, 'Snacks/wwwroot/js/settings/panels/integrations-panel.js'), 'utf8'),
        readFile(path.join(repoRoot, 'Snacks/wwwroot/css/site.css'), 'utf8'),
    ]);

    assert.ok(model.includes('https://veryluna.com'));
    assert.ok(view.includes('Official VeryLuna integration'));
    assert.ok(view.includes('id="lunaServiceEndpoint"'));
    assert.ok(view.includes('href="https://veryluna.com"'));
    assert.ok(view.includes('class="luna-service-link"'));
    assert.ok(view.includes('rel="noopener noreferrer"'));
    assert.ok(view.includes('Sign in below to connect Snacks with your VeryLuna account.'));
    assert.ok(!view.includes('not configurable'));
    assert.ok(!view.includes('id="lunaBaseUrl"'));
    assert.ok(panel.includes('_lunaCustomUrlAllowed'));
    assert.ok(panel.includes('lunaServiceEndpoint.href = officialLunaUrl'));
    assert.ok(!panel.includes('Private local-testing endpoint supplied outside the Snacks UI'));
    assert.ok(!panel.includes("val('lunaBaseUrl')"));
    assert.ok(styles.includes('.luna-service-link:visited'));
    assert.ok(styles.includes('color: var(--primary)'));
});

// The settings pane's envWarnings.
// The pane is loaded with its imports stubbed and a minimal DOM: each environment value the server cannot use is listed at the top of the
// pane by its variable, and a note goes beside its field (a locked one, or an editable one whose variable was skipped); a reload
// without warnings clears them.
function minimalDom(ids) {
    class Text {
        constructor(text) { this.textContent = String(text); this.children = []; }
    }
    class Element {
        constructor(tag) {
            this.tagName = tag.toUpperCase();
            this.children = [];
            this.parent = null;
            this.attributes = {};
            this.className = '';
            this.id = '';
            this.type = '';
            this.value = '';
            this.checked = false;
            this.disabled = false;
            this.dataset = {};
            this.ownText = '';
            this.classList = { add() {}, remove() {}, toggle() {}, contains: () => false };
            this.listeners = {};
        }
        get parentElement() { return this.parent; }
        get textContent() { return this.ownText + this.children.map((child) => child.textContent).join(''); }
        set textContent(value) { this.ownText = String(value); this.children = []; }
        setAttribute(name, value) { this.attributes[name] = String(value); }
        getAttribute(name) { return this.attributes[name] ?? null; }
        removeAttribute(name) { delete this.attributes[name]; }
        hasAttribute(name) { return name in this.attributes; }
        appendChild(node) { node.parent = this; this.children.push(node); return node; }
        prepend(node) { node.parent = this; this.children.unshift(node); }
        remove() { if (this.parent) this.parent.children = this.parent.children.filter((child) => child !== this); this.parent = null; }
        insertAdjacentElement(where, node) {
            assert.equal(where, 'afterend');
            const siblings = this.parent.children;
            node.parent = this.parent;
            siblings.splice(siblings.indexOf(this) + 1, 0, node);
            return node;
        }
        closest() { return null; }
        querySelectorAll(selector) {
            // `.class`, or `.class[data-for="id"]` as the pane's inline errors are found.
            const parsed = /^\.([\w-]+)(?:\[data-for="([^"]+)"\])?$/.exec(selector);
            const wanted = parsed ? parsed[1] : null;
            const forId = parsed ? parsed[2] : undefined;
            const found = [];
            const walk = (node) => {
                for (const child of node.children ?? []) {
                    if (wanted && typeof child.className === 'string' && child.className.split(/\s+/).includes(wanted)
                        && (forId === undefined || child.dataset?.for === forId)) found.push(child);
                    walk(child);
                }
            };
            walk(this);
            return found;
        }
        querySelector(selector) { return this.querySelectorAll(selector)[0] ?? null; }
        addEventListener(type, listener) { (this.listeners[type] ??= []).push(listener); }
        focus() {}
    }
    const byId = new Map();
    const panel = new Element('div');
    panel.id = 'mediaServerSettingsPanel';
    byId.set(panel.id, panel);
    for (const id of ids) {
        const input = new Element('input');
        input.id = id;
        input.type = 'number';
        panel.appendChild(input);
        byId.set(id, input);
    }
    return {
        panel,
        document: {
            getElementById: (id) => byId.get(id) ?? null,
            createElement: (tag) => new Element(tag),
            createTextNode: (text) => new Text(text),
            querySelector: () => null,
        },
    };
}

test('the media server pane shows every environment warning at its top and beside its field, and clears them on a reload without', async () => {
    const source = await readFile(path.join(repoRoot, 'Snacks/wwwroot/js/settings/panels/media-server-panel.js'), 'utf8');
    const stubs = [
        'const mediaServerApi = { getSettings: async () => globalThis.__mediaServerPanelData, saveSettings: async () => globalThis.__mediaServerPanelData };',
        'const setMediaServerNavVisible = async () => {};',
        'const applyEnvLocks = () => false;',
        'const addEnvLockNote = () => {};',
        "const escapeHtml = (value) => String(value ?? '');",
    ].join('\n');
    const stubbed = source.replace(/^import .*;$/gm, '');
    assert.equal((stubbed.match(/^import /gm) ?? []).length, 0, 'every import stubbed');
    const { panel, document } = minimalDom(['mediaServerPinLockoutInitialSeconds', 'mediaServerAccessTokenLifetimeMinutes']);
    global.document = document;
    const url = `data:text/javascript;base64,${Buffer.from(stubs + '\n' + stubbed).toString('base64')}#${Date.now()}-${Math.random()}`;
    const { loadMediaServerPanel } = await import(url);

    const status = { state: 'off', enabled: false, storage: {}, database: {} };
    globalThis.__mediaServerPanelData = {
        settings: { pinLockoutInitialSeconds: 5, accessTokenLifetimeMinutes: 720 },
        envLocked: ['accessTokenLifetimeMinutes'],
        envWarnings: [
            { variable: 'SNACKS_MEDIA_AccessTokenLifetimeMinutes', field: 'accessTokenLifetimeMinutes', value: '1',
              message: 'Player sign-in lifetime (minutes) must be between 3 and 10080.', using: 720 },
            { variable: 'SNACKS_MEDIA_PinLockoutInitialSeconds', field: 'pinLockoutInitialSeconds', value: 'abc',
              message: 'Not a value of this setting: it must be a whole number. The saved value of this setting applies.', using: 5 },
        ],
        defaults: {},
        status,
    };
    await loadMediaServerPanel();
    const box = panel.children[0];
    assert.equal(box.id, 'mediaServerEnvWarnings', 'the list is at the top of the pane');
    const items = box.querySelectorAll('.mb-0')[0].children.map((item) => item.textContent);
    assert.equal(items.length, 2);
    assert.ok(items[0].startsWith('SNACKS_MEDIA_AccessTokenLifetimeMinutes=1: '));
    assert.ok(items[0].endsWith('Using 720.'));
    assert.ok(items[1].startsWith('SNACKS_MEDIA_PinLockoutInitialSeconds=abc: '));
    for (const [id, variable] of [['mediaServerAccessTokenLifetimeMinutes', 'SNACKS_MEDIA_AccessTokenLifetimeMinutes'],
                                  ['mediaServerPinLockoutInitialSeconds', 'SNACKS_MEDIA_PinLockoutInitialSeconds']]) {
        const field = document.getElementById(id);
        const note = panel.children[panel.children.indexOf(field) + 1];
        assert.ok(note && note.className.includes('media-server-env-warning'), `a note beside ${id}`);
        assert.ok(note.textContent.startsWith(variable + '='), `the note beside ${id} names its variable`);
    }

    globalThis.__mediaServerPanelData = { ...globalThis.__mediaServerPanelData, envLocked: [], envWarnings: [] };
    await loadMediaServerPanel();
    assert.equal(panel.querySelectorAll('.media-server-env-warning').length, 0, 'a reload without warnings clears them');
    delete global.document;
    delete globalThis.__mediaServerPanelData;
});

// A save the server refuses with `fieldErrors` (a 400 naming
// the submitted field, e.g. a first PIN lock longer than an environment's longest lock) shows the refusal beside that field — the field marked
// invalid, its message right after it — not only "see the highlighted fields" with nothing highlighted; editing the field clears it.
test('the media server pane shows a refused save beside the field the server names, and editing the field clears it', async () => {
    const source = await readFile(path.join(repoRoot, 'Snacks/wwwroot/js/settings/panels/media-server-panel.js'), 'utf8');
    const message = 'Must be no longer than the longest lock (SNACKS_MEDIA_PinLockoutMaxMinutes=0 sets pinLockoutMaxMinutes; the server runs 15.)';
    const stubs = [
        'const mediaServerApi = { getSettings: async () => globalThis.__mediaServerPanelData, saveSettings: async () => { '
            + 'throw Object.assign(new Error("Settings not saved."), { fieldErrors: globalThis.__mediaServerFieldErrors }); } };',
        'const setMediaServerNavVisible = async () => {};',
        'const applyEnvLocks = () => false;',
        'const addEnvLockNote = () => {};',
        "const escapeHtml = (value) => String(value ?? '');",
    ].join('\n');
    const stubbed = source.replace(/^import .*;$/gm, '');
    const { panel, document } = minimalDom(['mediaServerPinLockoutInitialSeconds', 'mediaServerAccessTokenLifetimeMinutes', 'mediaServerSaveBtn', 'mediaServerSaveStatus']);
    global.document = document;
    const url = `data:text/javascript;base64,${Buffer.from(stubs + '\n' + stubbed).toString('base64')}#${Date.now()}-${Math.random()}`;
    const { initMediaServerPanel, loadMediaServerPanel } = await import(url);

    globalThis.__mediaServerPanelData = {
        settings: { pinLockoutInitialSeconds: 5, accessTokenLifetimeMinutes: 720 },
        envLocked: [], envWarnings: [], defaults: {},
        status: { state: 'off', enabled: false, storage: {}, database: {} },
    };
    globalThis.__mediaServerFieldErrors = { pinLockoutInitialSeconds: message };
    initMediaServerPanel();
    await loadMediaServerPanel();
    const field = document.getElementById('mediaServerPinLockoutInitialSeconds');
    field.value = '1000';
    const save = document.getElementById('mediaServerSaveBtn').listeners.click;
    assert.equal(save?.length, 1, 'the save button is bound');
    await save[0]();

    assert.equal(field.getAttribute('aria-invalid'), 'true', 'the field the server named is marked invalid');
    const feedback = panel.children[panel.children.indexOf(field) + 1];
    assert.ok(feedback && feedback.className.includes('invalid-feedback'), 'the refusal sits right after its field');
    assert.equal(feedback.textContent, message, 'with the server\'s own message');
    assert.equal(field.getAttribute('aria-describedby'), feedback.id);
    const other = document.getElementById('mediaServerAccessTokenLifetimeMinutes');
    assert.equal(other.getAttribute('aria-invalid'), null, 'a field the server did not name is left alone');
    assert.equal(document.getElementById('mediaServerSaveStatus').textContent, 'Not saved — see the highlighted fields.');

    for (const listener of field.listeners.input ?? []) listener();
    assert.equal(field.getAttribute('aria-invalid'), null, 'editing the field clears its refusal');
    assert.equal(panel.querySelectorAll('.invalid-feedback').length, 0);
    delete global.document;
    delete globalThis.__mediaServerPanelData;
    delete globalThis.__mediaServerFieldErrors;
});

test('the catalog status names the provider of each type filter, each only while its switch is on', async () => {
    const source = await readFile(path.join(repoRoot, 'Snacks/wwwroot/js/media-server/catalog.js'), 'utf8');
    const stubs = [
        'const registerPage = () => {};',
        'const mediaServerApi = {};',
        "const escapeHtml = (value) => String(value ?? '');",
        'const openModal = () => {}, closeModal = () => {}, showConfirmModal = async () => false;',
    ].join('\n');
    const stubbed = source.replace(/^import .*;$/gm, '');
    assert.equal((stubbed.match(/^import /gm) ?? []).length, 0, 'every import stubbed');
    const url = `data:text/javascript;base64,${Buffer.from(stubs + '\n' + stubbed).toString('base64')}#${Date.now()}-${Math.random()}`;
    const { catalogSources } = await import(url);

    const view = await readFile(path.join(repoRoot, 'Snacks/Views/MediaServer/Catalog.cshtml'), 'utf8');
    const select = view.match(/<select[^>]*id="mediaServerCatalogTypeFilter"[^>]*>([\s\S]*?)<\/select>/)[1];
    const options = [...select.matchAll(/<option value="([^"]+)">([^<]+)<\/option>/g)].map(([, value, text]) => [value, text]);
    const expected = {
        'Movies &amp; shows': 'TMDB', 'Movies': 'TMDB', 'Shows': 'TMDB',
        'Albums': 'MusicBrainz', 'Artists': 'MusicBrainz', 'Albums &amp; artists': 'MusicBrainz',
        'All types': 'TMDB · MusicBrainz',
    };
    assert.deepEqual(options.map(([, text]) => text).sort(), Object.keys(expected).sort(), 'every type option is covered');
    const without = (label, name) => label.split(' · ').filter((source) => source !== name).join(' · ');
    for (const [value, text] of options) {
        assert.equal(catalogSources(value, { tmdbOn: true, musicOn: true }).label, expected[text], `${text} with both switches on`);
        assert.equal(catalogSources(value, { tmdbOn: false, musicOn: true }).label, without(expected[text], 'TMDB'), `${text} with TMDB off`);
        assert.equal(catalogSources(value, { tmdbOn: true, musicOn: false }).label, without(expected[text], 'MusicBrainz'), `${text} with music off`);
        assert.equal(catalogSources(value, { tmdbOn: false, musicOn: false }).label, '', `${text} with both off names nothing`);
    }
    assert.equal(catalogSources('movie,show,album,artist', { tmdbOn: true, tmdbName: 'Demo fixtures (no network)', musicOn: true }).label,
        'Demo fixtures (no network) · MusicBrainz', 'the demo fixtures stand in for TMDB');
});
