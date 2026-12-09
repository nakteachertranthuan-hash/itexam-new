const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const view = fs.readFileSync(path.join(__dirname, '../Views/AdminManage/Index.cshtml'), 'utf8');
const start = view.indexOf('const managementRail =');
const end = view.indexOf('const isSuperAdmin =', start);
assert.ok(start >= 0 && end > start);

// Safari 13 only exposes addListener on MediaQueryList. An orientation enhancement
// must not throw and prevent the class/account management code below from starting.
for (const eventApi of ['addEventListener', 'addListener']) {
    let listener;
    let initialized = false;
    const attributes = {};
    const media = { matches: true };
    if (eventApi === 'addEventListener') media.addEventListener = (event, handler) => {
        assert.equal(event, 'change'); listener = handler;
    };
    else media.addListener = handler => { listener = handler; };
    const context = {
        window: { matchMedia(query) { assert.equal(query, '(min-width: 1400px)'); return media; } },
        document: { getElementById(id) { assert.equal(id, 'adminManageTabs'); return {
            setAttribute(name, value) { attributes[name] = value; }
        }; } },
        finishInitialization() { initialized = true; }
    };
    vm.createContext(context);
    vm.runInContext(view.slice(start, end) + '\nfinishInitialization();', context);
    assert.equal(initialized, true, eventApi + ': remaining management script must initialize');
    assert.equal(attributes['aria-orientation'], 'vertical');
    assert.equal(typeof listener, 'function');
    media.matches = false;
    listener();
    assert.equal(attributes['aria-orientation'], 'horizontal');
}
console.log('PASS management navigation: modern and Safari 13 media listeners preserve initialization and responsive ARIA');
