/* Production theme controller in a DOM, without IIS, credentials or a database. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const script = fs.readFileSync(path.join(__dirname, '../Scripts/workspace-theme.js'), 'utf8');

function fixture({ stored = null, dark = false, blocked = false, style = 'midnight' } = {}) {
    const dom = new JSDOM(`<html data-workspace-style="${style}"><body>
        <button id="workspace-theme-toggle" role="switch" aria-checked="false"><span data-theme-label>Sáng</span></button>
        </body></html>`, { url: 'https://example.test/', runScripts: 'outside-only' });
    const w = dom.window;
    const media = { matches: dark, addEventListener(event, fn) { this.changed = fn; } };
    w.matchMedia = () => media;
    if (stored !== null) w.localStorage.setItem('itexam.workspace.theme', stored);
    if (blocked) Object.defineProperty(w, 'localStorage', { get() { throw new Error('Storage blocked'); } });
    w.eval(script);
    w.document.dispatchEvent(new w.Event('DOMContentLoaded'));
    return { dom, w, media, root: w.document.documentElement, button: w.document.getElementById('workspace-theme-toggle') };
}

for (const dark of [true, false]) {
    const f = fixture({ dark });
    assert.equal(f.root.dataset.theme, dark ? 'dark' : 'light');
    assert.equal(f.button.getAttribute('aria-checked'), String(dark));
    f.button.click();
    assert.equal(f.root.dataset.theme, dark ? 'light' : 'dark');
    assert.equal(f.w.localStorage.getItem('itexam.workspace.theme'), f.root.dataset.theme);
    assert.equal(f.button.textContent.trim(), dark ? 'Sáng' : 'Tối');
    f.dom.window.close();
}
{
    const f = fixture({ stored: 'light', dark: true });
    assert.equal(f.root.dataset.theme, 'light', 'Explicit preference wins over OS');
    f.media.changed();
    assert.equal(f.root.dataset.theme, 'light');
    f.w.dispatchEvent(new f.w.StorageEvent('storage', { key: 'itexam.workspace.theme', newValue: 'dark' }));
    assert.equal(f.root.dataset.theme, 'dark');
    assert.equal(f.button.getAttribute('aria-checked'), 'true');
    f.w.dispatchEvent(new f.w.StorageEvent('storage', { key: 'itexam.workspace.theme', newValue: null }));
    f.media.matches = false;
    f.media.changed();
    assert.equal(f.root.dataset.theme, 'light', 'Removing preference resumes OS changes');
    f.dom.window.close();
}
{
    const f = fixture({ stored: '<invalid>', dark: true });
    assert.equal(f.root.dataset.theme, 'dark');
    f.dom.window.close();
}
{
    const f = fixture({ blocked: true });
    f.button.click();
    assert.equal(f.root.dataset.theme, 'dark', 'Storage-denied browsers retain a working switch');
    f.dom.window.close();
}
{
    const f = fixture({ style: 'classic', dark: true });
    f.button.click();
    assert.equal(f.root.dataset.theme, undefined, 'Classic pages are not recolored');
    f.dom.window.close();
}
const structure = fs.readFileSync(path.join(__dirname, '../Content/workspace-midnight.css'), 'utf8');
assert.doesNotMatch(structure, /#[a-f\d]{3,8}\b|rgba?\(/i, 'New component CSS must use palette tokens');
assert.match(structure, /\.swal2-popup::before,\s*[\r\n]+.*\.swal2-popup::after\s*\{\s*content:\s*none;\s*\}/, 'Midnight SweetAlert2 must disable Site.css white ::after overlay');
assert.match(structure, /\.swal2-icon\.swal2-success\s+:is\(\[class\^="swal2-success-circular-line"\],\s*\.swal2-success-fix\)\s*\{\s*background-color:\s*var\(--bg-surface\)\s*!important;\s*\}/, 'Midnight SweetAlert2 success masks must follow --bg-surface');
assert.match(structure, /:is\(\.swal2-title,\s*\.swal2-html-container\)\s*\{\s*color:\s*var\(--text-main\)\s*!important;\s*\}/, 'Midnight SweetAlert2 title and body text must override Site.css !important colors');
assert.match(structure, /\.workspace-content-ui\s+\.nav-tabs\s*\{[^}]*background:\s*var\(--bg-page\);[^}]*border-bottom:\s*1px solid var\(--border-subtle\);/, 'Midnight nav-tabs must override Site.css light .nav background');
assert.match(structure, /\.workspace-content-ui\s+\.nav-tabs\s+\.nav-link:hover:not\(\.active\)\s*\{\s*color:\s*var\(--text-main\);\s*background:\s*var\(--bg-elevated\);\s*\}/, 'Midnight inactive nav-tabs hover must use palette tokens');
console.log('PASS workspace theme: light/dark, saved/OS preference, cross-tab changes, denied storage, classic isolation, palette-only colors, SweetAlert2 & nav-tabs dark-mode rules');
