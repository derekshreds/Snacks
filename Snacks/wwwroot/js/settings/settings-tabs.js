// The section list is the source of truth for the phone picker, keyboard
// navigation and search. Bootstrap still owns tab activation (including the
// on-demand Media Server loader and shortcuts from other pages).
const $ = id => document.getElementById(id);
const available = () => [...document.querySelectorAll('.settings-tabs .nav-link')]
    .filter(tab => tab.parentElement.style.display !== 'none');

function syncSection() {
    const tab = document.querySelector('.settings-tabs .active');
    if (!tab) return;
    const id = tab.getAttribute('aria-controls');
    $('settingsPicker').value = id;
    const hint = $('settingsHint');
    hint.textContent = '';
    if (['generalTab', 'videoTab', 'audioTab', 'subtitlesTab', 'musicTab'].includes(id))
        hint.textContent = 'Encoding changes save automatically.';
    if (id === 'policiesTab') hint.textContent = 'Use Validate & Apply to save policies.';
    if (id === 'mediaServerTab') hint.textContent = 'The on/off switch takes effect immediately.';
    if (tab.offsetWidth) tab.scrollIntoView({ block: 'nearest' });
}

function buildPicker() {
    const picker = $('settingsPicker');
    if (!picker) return;
    picker.replaceChildren();
    let group;
    for (const tab of available()) {
        if (group?.label !== tab.dataset.group) {
            group = document.createElement('optgroup');
            group.label = tab.dataset.group;
            picker.append(group);
        }
        group.append(new Option(tab.textContent.trim(), tab.getAttribute('aria-controls')));
    }
    syncSection();
}

export function initSettingsTabs() {
    const modal = $('settingsModal');
    const nav = modal?.querySelector('.settings-tabs');
    if (!nav) return;
    buildPicker();
    $('settingsPicker').addEventListener('change', e => {
        $(e.target.value + 'Link').click();
    });
    // Shortcuts from a page that was open during a role change can
    // still target an unavailable section. Leave the visible one selected.
    nav.addEventListener('show.bs.tab', e => {
        if (!available().includes(e.target)) e.preventDefault();
    }, true);
    nav.addEventListener('click', e => {
        if (e.target.closest('.nav-link.active')) modal.querySelector('.tab-content').scrollTop = 0;
    });
    nav.addEventListener('shown.bs.tab', () => {
        modal.querySelector('.tab-content').scrollTop = 0;
        syncSection();
    });
    // Bootstrap's arrow navigation includes hidden tabs. Skip sections that
    // aren't available in this cluster role.
    nav.addEventListener('keydown', e => {
        const tabs = available();
        const index = tabs.indexOf(e.target);
        const next = { ArrowDown: index + 1, ArrowUp: index - 1, ArrowLeft: index - 1,
            ArrowRight: index + 1, Home: 0, End: tabs.length - 1 }[e.key];
        if (index < 0 || next == null) return;
        e.preventDefault();
        e.stopPropagation();
        const tab = tabs[(next + tabs.length) % tabs.length];
        tab.focus();
        tab.click();
    }, true);

    const search = $('settingsSearch');
    const shortcut = $('findSettingsBtn');
    shortcut.querySelector('kbd').textContent = /Mac|iPhone|iPad/.test(navigator.platform) ? '⌘ K' : 'Ctrl K';
    function findSettings() {
        if (!modal.classList.contains('open')) $('openSettingsBtn').click();
        // Give the dialog controller a chance to remember the invoking control.
        queueMicrotask(() => {
            search.focus();
            search.select();
        });
    }
    shortcut.addEventListener('click', findSettings);
    document.addEventListener('keydown', e => {
        if (!(e.metaKey || e.ctrlKey) || e.altKey || e.shiftKey || e.key.toLowerCase() !== 'k') return;
        if (document.querySelector('.snacks-modal-backdrop.open:not(#settingsModal)')) return;
        e.preventDefault();
        const server = $('mediaServerNav')?.querySelector('.server-menu-toggle.show');
        if (server) bootstrap.Dropdown.getInstance(server)?.hide();
        findSettings();
    });

    const resetSearch = initSearch(search, $('settingsMatches'));
    new MutationObserver(() => {
        if (!modal.classList.contains('open')) return resetSearch();
        syncSection();
    }).observe(modal, { attributes: true, attributeFilter: ['class'] });
}

/** A role change may hide the current section, including its search results. */
export function applySettingsRoleVisibility(role) {
    const effective = role || 'standalone';
    document.querySelectorAll('[data-role-visible]').forEach(el => {
        const allowed = el.dataset.roleVisible.split(/\s+/);
        el.style.display = allowed.includes(effective) ? '' : 'none';
    });
    const tabs = available();
    if (!tabs.some(tab => tab.classList.contains('active'))) tabs[0]?.click();
    buildPicker();
    const search = $('settingsSearch');
    if (search && document.activeElement === search) search.dispatchEvent(new Event('input'));
}

// Include terms people use that differ from the control's label. While the
// optional server is off, its settings are loaded only when the tab is shown.
const aliases = {
    generalTab: 'presets output file handling',
    policiesTab: 'advanced video rules recipes templates ffmpeg',
    libraryTab: 'watch folders auto scan exclusions',
    scheduleTab: 'scheduling windows',
    transfersTab: 'networking bandwidth throttling',
    advancedTab: 'maintenance verification logs',
    mediaServerTab: 'streaming playback access remote pin sign-in cache storage metadata thumbnails previews limits',
    settingsHardwareAcceleration: 'gpu nvenc nvidia intel qsv amd videotoolbox',
    settingsCodec: 'h264 h265 hevc av1',
    settingsFormat: 'mkv mp4 webm',
    settingsEncodingMode: 'hybrid remux mux only',
};
const normalize = text => text.toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim();

function titleOf(node) {
    // Keep the hint under a disclosure separate from its title.
    const hint = node.querySelector('small')?.textContent || '';
    return node.textContent.replace(hint, '').trim().replace(/\s+/g, ' ');
}

/** Read labels, never input values. Recompute on demand for dynamically
 * loaded panes. Closed <details> are searchable and open on selection. */
function findMatches(query) {
    const matches = [];
    const term = normalize(query);
    const words = term.split(' ').filter(Boolean);
    if (!words.length) return matches;
    for (const tab of available()) {
        const pane = $(tab.getAttribute('aria-controls'));
        const section = tab.textContent.trim();
        const add = (target, label, context, id) => {
            const name = normalize(label);
            const hint = target.matches('.settings-disclosure > summary') ? target.querySelector('small')?.textContent : '';
            const haystack = normalize([name, section, context, hint, aliases[id]].join(' '));
            if (!words.every(word => haystack.includes(word))) return;
            // Prefer the main form over example inputs in the policy tester.
            const rank = (name === term ? 0 : words.every(word => name.includes(word)) ? 1
                : target === pane ? 3 : 2) + (target.closest('#advancedVideoBody') ? 1 : 0);
            matches.push({ tab, target, label, section, context, rank });
        };
        add(pane, section, '', pane.id);
        for (const node of pane.querySelectorAll('h6, summary, label, .settings-section-title, .preset-name, [data-settings-action]')) {
            if (node.closest('[hidden], .d-none, [style*="display: none"], [style*="display:none"], [data-scheduling-node]')) continue;
            const label = titleOf(node);
            if (!label || label.toLowerCase() === section.toLowerCase()) continue;
            const panel = node.closest('.encoder-panel');
            const heading = node.closest('details:not(.settings-disclosure)')?.querySelector('summary') ??
                node.closest('#advancedVideoWorkspace')?.querySelector('.form-check-label') ??
                panel?.querySelector('h6, summary');
            const context = heading && heading !== node ? titleOf(heading) : '';
            add(node, label, context, node.htmlFor);
        }
    }
    return matches.sort((a, b) => a.rank - b.rank);
}

function initSearch(input, list) {
    let matches = [];
    let active = -1;
    function close() {
        list.hidden = true;
        input.setAttribute('aria-expanded', 'false');
        input.removeAttribute('aria-activedescendant');
        matches = [];
        active = -1;
    }
    function reset() {
        close();
        input.value = '';
    }
    function select(index) {
        if (!matches.length) return;
        list.children[active]?.setAttribute('aria-selected', 'false');
        active = (index + matches.length) % matches.length;
        const option = list.children[active];
        input.setAttribute('aria-activedescendant', option.id);
        option.setAttribute('aria-selected', 'true');
        option.scrollIntoView({ block: 'nearest' });
    }
    function choose(index) {
        const match = matches[index];
        if (!match) return;
        reset();
        const { tab, target } = match;
        tab.click();
        for (let parent = target; parent; parent = parent.parentElement) {
            if (parent.tagName === 'DETAILS') parent.open = true;
        }
        // Never click a field or action just because someone searched for it.
        const field = target.control || target.closest('button')
            || (target.matches('label') && target.nextElementSibling?.matches('input, select, textarea') && target.nextElementSibling)
            || target;
        const focus = field.disabled ? target : field;
        if (focus.tabIndex < 0) focus.tabIndex = -1;
        focus.focus({ preventScroll: true });
        target.scrollIntoView({ block: target.classList.contains('tab-pane') ? 'start' : 'center' });
        if (!target.classList.contains('tab-pane')) {
            target.classList.add('setting-found');
            setTimeout(() => target.classList.remove('setting-found'), 2200);
        }
    }
    function render() {
        if (!input.value.trim()) return close();
        matches = findMatches(input.value);
        list.replaceChildren();
        active = -1;
        input.removeAttribute('aria-activedescendant');
        matches.forEach(({ label, section, context }, i) => {
            const option = document.createElement('div');
            option.id = 'settingMatch' + i;
            option.setAttribute('role', 'option');
            option.textContent = label;
            const path = document.createElement('small');
            path.textContent = label === section ? 'Section' : [section, context].filter(Boolean).join('  ›  ');
            option.append(path);
            option.addEventListener('click', () => choose(i));
            list.append(option);
        });
        if (!matches.length) list.textContent = 'No matching settings';
        list.hidden = false;
        list.scrollTop = 0;
        input.setAttribute('aria-expanded', 'true');
        select(0);
    }
    input.addEventListener('input', render);
    input.addEventListener('focus', render);
    input.addEventListener('blur', close);
    list.addEventListener('mousedown', e => e.preventDefault());
    input.addEventListener('keydown', e => {
        if (e.key === 'Escape' && input.value) {
            e.preventDefault();
            e.stopPropagation();
            reset();
        } else if (!list.hidden && ['Enter', 'ArrowUp', 'ArrowDown'].includes(e.key)) {
            e.preventDefault();
            if (e.key === 'Enter') choose(active);
            else select(active + (e.key === 'ArrowUp' ? -1 : 1));
        }
    });
    return reset;
}
