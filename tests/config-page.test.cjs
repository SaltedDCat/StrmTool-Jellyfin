const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const html = fs.readFileSync(path.join(__dirname, '../Configuration/configPage.html'), 'utf8');
const script = html.match(/<script[^>]*>([\s\S]*?)<\/script>/)[1];
const flush = () => new Promise(setImmediate);
const defaults = { EnableAutoExtract: true, EnableMediaInfoCache: true, VerifyStrmContentHash: true, RefreshDelayMs: 1000, MaxConcurrentExtract: 5, MetadataRestoreTimeoutMinutes: 5 };
function setup() {
    const elements = Object.fromEntries([...html.matchAll(/id="([^"]+)"/g)].map(m => [m[1], {
        value: '', checked: false, hidden: false, disabled: false, textContent: '', listeners: {},
        focus() {}, classList: { add() {}, remove() {} },
        addEventListener(event, handler) { (this.listeners[event] ??= []).push(handler); }
    }]));
    const inputs = [...html.matchAll(/<(?:input|textarea)\b[^>]*id="([^"]+)"/g)].map(m => elements[m[1]]);
    elements.configPage.querySelector = selector => elements[selector.slice(1)];
    elements.configPage.querySelectorAll = () => inputs;
    const requests = [], updates = [], statusRequests = [], listeners = {};
    const context = {
        document: { readyState: 'complete', hidden: false, querySelector: selector => elements[selector.slice(1)], documentElement: { getAttribute: () => 'en' }, addEventListener: (event, handler) => { listeners[event] = handler; } },
        window: {}, navigator: { language: 'en' }, setTimeout() {}, clearTimeout() {},
        ApiClient: {
            getUrl: route => route,
            getJSON: route => new Promise((resolve, reject) => statusRequests.push({ route, resolve, reject })),
            getPluginConfiguration: () => new Promise((resolve, reject) => requests.push({ resolve, reject })),
            updatePluginConfiguration: (_, config) => new Promise((resolve, reject) => updates.push({ config, resolve, reject }))
        }
    };
    vm.createContext(context);
    vm.runInContext(script, context);
    const edit = (id, value) => { elements[id].value = value; for (const handler of elements[id].listeners.input ?? []) handler.call(elements[id]); };
    return { context, elements, requests, updates, statusRequests, listeners, edit };
}
test('load failure blocks writes and supports retry', async () => {
    const s = setup(); s.requests[0].reject(new Error('offline')); await flush();
    assert.equal(s.elements.btnSave.disabled, true);
    assert.equal(s.elements.configLoadError.hidden, false);
    s.context.saveConfig(); assert.equal(s.updates.length, 0);
    s.elements.btnRetryLoad.listeners.click[0](); s.requests[1].resolve(defaults); await flush();
    assert.equal(s.elements.btnSave.disabled, false);
    assert.equal(s.elements.configLoadError.hidden, true);
});
test('visibility changes preserve unsaved edits', async () => {
    const s = setup(); s.requests[0].resolve(defaults); await flush();
    s.edit('txtRefreshDelay', '3500'); s.listeners.visibilitychange();
    assert.equal(s.requests.length, 1); assert.equal(s.elements.txtRefreshDelay.value, '3500');
});
test('older responses and responses arriving after an edit cannot overwrite fields', async () => {
    const s = setup(); s.context.loadConfig(); s.requests[1].resolve({ ...defaults, RefreshDelayMs: 2000 }); await flush();
    s.requests[0].resolve(defaults); await flush(); assert.equal(s.elements.txtRefreshDelay.value, 2000);
    s.context.loadConfig(); s.edit('txtRefreshDelay', '3500'); s.requests[2].resolve(defaults); await flush();
    assert.equal(s.elements.txtRefreshDelay.value, '3500');
});
test('delay is clamped and edits during save remain dirty', async () => {
    const s = setup(); s.requests[0].resolve(defaults); await flush();
    s.edit('txtRefreshDelay', '60000'); s.context.saveConfig();
    assert.equal(s.updates[0].config.RefreshDelayMs, 20000); assert.equal(s.elements.txtRefreshDelay.value, 20000);
    s.context.saveConfig(); assert.equal(s.updates.length, 1);
    s.edit('txtRefreshDelay', '3500'); s.updates[0].resolve(); await flush();
    s.listeners.visibilitychange(); assert.equal(s.requests.length, 1); assert.equal(s.elements.btnSave.disabled, false);
});
test('failed save retains edits and permits retry', async () => {
    const s = setup(); s.requests[0].resolve(defaults); await flush();
    s.edit('txtRefreshDelay', '3500'); s.context.saveConfig(); s.updates[0].reject(new Error('offline')); await flush();
    assert.equal(s.elements.btnSave.disabled, false); s.listeners.visibilitychange(); assert.equal(s.requests.length, 1);
    s.context.saveConfig(); assert.equal(s.updates[1].config.RefreshDelayMs, 3500);
});
test('page translations stay in sync with embedded resources', () => {
    const s = setup();
    const pageTranslations = vm.runInContext('translations', s.context);
    const resources = {
        en: JSON.parse(fs.readFileSync(path.join(__dirname, '../Resources/en.json'), 'utf8')),
        zh: JSON.parse(fs.readFileSync(path.join(__dirname, '../Resources/zh-CN.json'), 'utf8'))
    };
    for (const [lang, resource] of Object.entries(resources)) {
        for (const [key, value] of Object.entries(pageTranslations[lang])) {
            assert.ok(key in resource, `${lang}: resource is missing ${key}`);
            assert.equal(resource[key], value, `${lang}: resource text differs for ${key}`);
        }
    }
});
test('version badge and plugin id match backend sources', () => {
    const csproj = fs.readFileSync(path.join(__dirname, '../StrmTool.csproj'), 'utf8');
    const version = csproj.match(/<AssemblyVersion>([^<]+)<\/AssemblyVersion>/)[1];
    const badge = html.match(/strmtool-version-pill">v([^<]+)</)[1];
    assert.equal(badge, version);

    const pluginSource = fs.readFileSync(path.join(__dirname, '../Plugin.cs'), 'utf8');
    const guid = pluginSource.match(/new Guid\("([0-9a-fA-F-]+)"\)/)[1].toLowerCase();
    const pageId = script.match(/const pluginId = '([0-9a-fA-F-]+)'/)[1].toLowerCase();
    assert.equal(pageId, guid);
    assert.doesNotMatch(script.replace(/const pluginId = '[^']+';/, ''), /[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/);
});

test('domain restriction defaults, validation, persistence and reset', async () => {
    const s = setup();
    s.requests[0].resolve(defaults); await flush();
    assert.equal(s.elements.chkRestrictDomains.checked, true);
    assert.equal(s.elements.txtAllowedDomains.value, '');
    s.context.loadConfig();
    s.requests[1].resolve({ ...defaults, RestrictStrmDomains: false, AllowedStrmDomains: ['nas.example'] }); await flush();
    assert.equal(s.elements.chkRestrictDomains.checked, false);
    assert.equal(s.elements.txtAllowedDomains.value, 'nas.example');
    s.edit('txtAllowedDomains', '*.example');
    s.context.saveConfig();
    assert.equal(s.updates.length, 0);
    s.elements.chkRestrictDomains.checked = true;
    s.edit('txtAllowedDomains', ' MEDIA.Example \nmedia.example\nnas.example');
    s.listeners.visibilitychange();
    assert.equal(s.requests.length, 2);
    s.context.saveConfig();
    assert.deepEqual(Array.from(s.updates[0].config.AllowedStrmDomains), ['media.example', 'nas.example']);
    assert.equal(s.updates[0].config.RestrictStrmDomains, true);
    s.updates[0].resolve(); await flush();
    s.context.resetDefaults();
    s.context.saveConfig();
    assert.equal(s.updates[1].config.RestrictStrmDomains, true);
    assert.equal(s.updates[1].config.AllowedStrmDomains.length, 0);
});

test('patch status reports each feature and distinguishes API failures', async () => {
    const s = setup();
    assert.equal(s.statusRequests[0].route, 'StrmTool/PatchStatus');
    s.statusRequests[0].resolve({ SubtitleStatus: 'Enabled', AudioStatus: 'UnsupportedAudio', HarmonyVersion: '2.4.3.0' });
    await flush();
    assert.equal(s.elements.patchStatusDetails.hidden, false);
    assert.equal(s.elements.subtitlePatchStatus.textContent, 'Enabled');
    assert.match(s.elements.audioPatchStatus.textContent, /incompatible/);
    assert.equal(s.elements.harmonyVersion.textContent, '2.4.3.0');
    s.context.loadPatchStatus();
    s.statusRequests[1].reject(new Error('HTTP 403'));
    await flush();
    assert.equal(s.elements.patchStatusDetails.hidden, true);
    assert.match(s.elements.patchStatusMessage.textContent, /Could not read/);
});
