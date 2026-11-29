/**
 * Hardware card helpers shared by the cluster dashboard and the Hardware Devices dialog.
 *
 * Detection reports one device per card ("intel:00:02.0", "nvidia:1", "rockchip:0"); older
 * nodes report one device per vendor ("intel"). A node's capabilities carry both lists — `cards`
 * (per card) and `devices` (per vendor, for older masters) — and the per-card one wins when present.
 */

/**
 * The vendor part of a device id: everything before the first ":", or the whole id.
 *
 * @param {string} deviceId
 * @returns {string}
 */
export function vendorOf(deviceId) {
    const id = String(deviceId || '');
    const colon = id.indexOf(':');
    return colon < 0 ? id : id.slice(0, colon);
}

/**
 * A node's devices: one per card when the node reports cards, else its per-vendor list.
 *
 * @param {object|null} caps The node's capabilities payload.
 * @returns {Array}
 */
export function deviceList(caps) {
    const cards = caps?.cards;
    return Array.isArray(cards) && cards.length > 0 ? cards : (caps?.devices || []);
}

/**
 * Short chip labels keyed by device id: the vendor in capitals, plus " #n" (detection order)
 * when the node has more than one card of that vendor — "INTEL", "NVIDIA #1", "NVIDIA #2".
 *
 * @param {Array<{deviceId: string, vendor?: string}>} devices
 * @returns {Object<string, string>}
 */
export function deviceLabels(devices) {
    const vendor = d => d.vendor || vendorOf(d.deviceId);
    const counts = {};
    for (const d of devices) counts[vendor(d)] = (counts[vendor(d)] || 0) + 1;
    const seen = {};
    const labels = {};
    for (const d of devices) {
        const v = vendor(d);
        seen[v] = (seen[v] || 0) + 1;
        labels[d.deviceId] = v.toUpperCase() + (counts[v] > 1 ? ` #${seen[v]}` : '');
    }
    return labels;
}

/**
 * What detection knew about a card: "AMD Radeon RX 6600 · renderD129 · 03:00.0", "NVIDIA GeForce
 * RTX 3080 · GPU 1". Empty for devices that report none of it (older nodes, CPU).
 *
 * @param {{model?: string, devicePath?: string, busId?: string, index?: number, vendor?: string, deviceId: string}} d
 * @returns {string}
 */
export function deviceDetail(d) {
    const parts = [];
    if (d.model) parts.push(d.model);
    if (d.devicePath) parts.push(String(d.devicePath).split('/').pop());
    else if (Number.isInteger(d.index) && (d.vendor || vendorOf(d.deviceId)) === 'nvidia') parts.push(`GPU ${d.index}`);
    else if (Number.isInteger(d.index) && (d.vendor || vendorOf(d.deviceId)) === 'intel') parts.push(`adapter ${d.index}`);
    if (d.busId) parts.push(String(d.busId).replace(/^0000:/, ''));
    return parts.join(' · ');
}
