const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

// Run actual Razor handler (synthetic DOM/AJAX, no real network).
const source = fs.readFileSync('Views/Practice/Workspace.cshtml', 'utf8').replace(/\r\n/g, '\n');
const start = source.indexOf('        let closeRequest = null;');
const end = source.indexOf('        // Bài draw.io: lưu ảnh sơ đồ mới nhất', start);
assert.ok(start >= 0 && end > start);
function fixture() {
    const dom = new Map(), requests = [], timers = new Map(), warnings = [];
    let nonce = 0, nextTimer = 0, detached = 0;
    function $(selector) {
        if (!dom.has(selector)) dom.set(selector, {
            disabled: false, display: '', caption: '', hidden: false, handlers: {},
            prop(k, v) { this[k] = v; return this; },
            css(k, v) { this[k] = v; return this; },
            text(v) { this.caption = v; return this; },
            removeClass() { return this; }, addClass() { return this; },
            toggleClass(k, v) { if (k === 'd-none') this.hidden = v; return this; },
            on(k, fn) { this.handlers[k] = fn; return this; }
        });
        return dom.get(selector);
    }
    $.ajax = function (options) {
        requests.push({
            data: options.data,
            success: value => { options.success(value); options.complete(); },
            fail: () => { options.error(); options.complete(); }
        });
    };
    const context = vm.createContext({
        $, closeEndpoint: '/synthetic', indexUrl: '/index', openedGeneration: 'synthetic-generation',
        practiceId: 19, isSessionClosedExplicitly: false, Uint8Array,
        crypto: { getRandomValues: a => a.fill(++nonce) },
        getAntiForgeryToken: () => 'synthetic-token',
        drawing: { detach: () => detached++ },
        Swal: { fire: x => warnings.push(x.text) },
        window: { location: { href: '' } },
        setTimeout: fn => { const id = ++nextTimer; timers.set(id, fn); return id; },
        clearTimeout: id => timers.delete(id)
    });
    vm.runInContext(source.slice(start, end), context);
    return { context, requests, warnings, dom, timers, detached: () => detached,
        clickRetry: () => dom.get('#btn-retry-closure').handlers.click(),
        editorHidden: () => dom.get('#cloud-editor-iframe, #btn-open-practice-tab').display === 'none'
    };
}
const pending = { IsSuccess: false, Data: true, Message: 'Đang khóa tệp; chưa xác nhận đóng hoặc nộp bài. Hãy thử lại để xác nhận.' };
const hold = { IsSuccess: false, Data: true, Message: 'Quyền chỉnh sửa chưa xác minh được an toàn. Bài vẫn chờ khóa; chưa xác nhận đóng hoặc nộp.' };
const f = fixture();
f.context.closePracticeWorkspace(false);
assert.equal(f.requests.length, 1);
const original = f.requests[0].data;
assert.equal(original.markAsSubmitted, false);
assert.equal(original.openedToken, 'synthetic-generation');
assert.ok(original.requestId);
assert.equal(f.editorHidden(), true);
f.context.closePracticeWorkspace(true); // stale timer or button cannot change mode
assert.equal(f.requests.length, 1);
f.requests[0].success(pending);
assert.equal(f.context.window.location.href, '', 'pending is not acknowledged as closed');
assert.equal(f.editorHidden(), true);
f.clickRetry();
assert.equal(f.requests.length, 2);
assert.equal(f.requests[1].data.requestId, original.requestId);
assert.equal(f.requests[1].data.markAsSubmitted, false);
assert.equal(f.requests[1].data.openedToken, original.openedToken);
f.requests[0].success({ IsSuccess: true }); // duplicate stale callback
assert.equal(f.context.window.location.href, '');
f.requests[1].fail();
assert.equal(f.editorHidden(), true, 'lost reply cannot expose editor');
f.clickRetry();
assert.equal(f.requests[2].data.requestId, original.requestId);
f.requests[2].success(hold);
assert.equal(f.context.window.location.href, '');
assert.equal(f.editorHidden(), true);
assert.equal(f.timers.size, 0, 'HOLD does not spam automatic requests');
f.clickRetry();
assert.equal(f.requests[3].data.requestId, original.requestId);
f.requests[3].success({ IsSuccess: true, Data: true });
assert.equal(f.context.window.location.href, '/index');
assert.equal(f.detached(), 1);

const g = fixture();
g.context.closePracticeWorkspace(false);
const firstId = g.requests[0].data.requestId;
g.requests[0].success({ IsSuccess: false, Data: false, Message: 'validation failure' });
assert.equal(g.editorHidden(), false, 'definitive pre-enqueue rejection restores editor');
assert.equal(g.warnings.length, 1);
g.context.closePracticeWorkspace(true);
assert.equal(g.requests[1].data.markAsSubmitted, true);
assert.notEqual(g.requests[1].data.requestId, firstId);

const h = fixture();
h.context.closePracticeWorkspace(false);
h.requests[0].success({ IsSuccess: false, Data: false, Message: pending.Message });
assert.equal(h.editorHidden(), true, 'another active fence also blocks the old editor');
assert.equal(h.timers.size, 0, 'conflicting nonce should not auto retry');
assert.match(source, /formData\.append\('openedToken', openedGeneration\)/);
assert.match(source, /formData\.append\('requestId', automaticCloseId\)/);
console.log('Practice closure immutable nonce/mode/generation, pending/HOLD and stale ACK: PASS');
