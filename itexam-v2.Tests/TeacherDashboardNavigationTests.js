/* Runs the production hash-navigation function without a browser, server or DB. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../Views/TeacherDashboard/Index.cshtml'), 'utf8');
const start = source.indexOf('function openDashboardTabFromHash()');
const end = source.indexOf("$(window).on('hashchange'", start);
assert.ok(start >= 0 && end > start, 'Production dashboard navigation must be found');

const sections = ['exams', 'practices', 'student-accounts'];
const panes = new Map(sections.map(key => ['#pane-teacher-' + key, { hidden: false }]));
const links = sections.map(key => ({
    attributes: { 'data-desk-tab': key }, active: false,
    getAttribute(name) { return this.attributes[name]; },
    setAttribute(name, value) { this.attributes[name] = value; },
    removeAttribute(name) { delete this.attributes[name]; },
    classList: { toggle(name, value) { links.find(link => link.key === key).active = value; } },
    key
}));
const context = {
    window: { location: { hash: '' } },
    document: { querySelectorAll(selector) { assert.equal(selector, '[data-desk-tab]'); return links; } },
    $(selector) {
        return {
            addClass(name) {
                assert.equal(selector, '.teacher-tab-pane');
                assert.equal(name, 'd-none');
                panes.forEach(pane => { pane.hidden = true; });
            },
            removeClass(name) {
                assert.equal(name, 'd-none');
                assert.ok(panes.has(selector), 'Only a known assessment section can be opened');
                panes.get(selector).hidden = false;
            }
        };
    }
};
vm.createContext(context);
vm.runInContext(source.slice(start, end), context);
// Repeated visits model initial load and browser Back/Forward, including stale/unknown hashes.
for (const hash of ['', '#practices', '#student-accounts', '#exams', '#practices', '#unknown', '#student-accounts']) {
    context.window.location.hash = hash;
    context.openDashboardTabFromHash();
    const expected = sections.includes(hash.slice(1)) ? hash.slice(1) : 'exams';
    assert.equal([...panes.values()].filter(pane => !pane.hidden).length, 1);
    assert.equal(panes.get('#pane-teacher-' + expected).hidden, false);
    assert.deepEqual(links.filter(link => link.active).map(link => link.key), [expected]);
    assert.deepEqual(links.filter(link => link.attributes['aria-current'] === 'page').map(link => link.key), [expected]);
}
console.log('PASS teacher desk: deep links, Back/Forward state, unknown-hash fallback and one accessible current section');
