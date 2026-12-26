const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

// Run the actual Razor view's draw.io picker handler, with fake DOM and AJAX only.
// No HTTP, file data, account or hosting access.
const source = fs.readFileSync('Views/Exam/TakeExam.cshtml', 'utf8').replace(/\r\n/g, '\n');
const start = source.indexOf("            if (isDrawIo) {\n                const $file =");
const stop = source.indexOf('\n            $container.append($status, $preview);', start);
assert.ok(start >= 0 && stop > start);
let picker, upload;
const requests = [];
const states = [];
let previews = 0, nonceSeed = 0;
function element() {
    return {
        0: { files: [] },
        handlers: {},
        disabled: false,
        caption: '',
        attr() { return this; },
        text(s) { this.caption = s; return this; },
        prop(k, v) { this[k] = v; return this; },
        val(v) { if (v === '') this[0].files = []; return this; },
        append() { return this; },
        on(event, fn) { this.handlers[event] = fn; return this; }
    };
}
function $(html) {
    const e = element();
    if (html.includes('data-practice-png-picker')) picker = e;
    else if (html.includes('Nộp ảnh PNG</button>')) upload = e;
    return e;
}
$.ajax = function (options) {
    const request = {
        parts: options.data.parts,
        doneFn: null, failFn: null, alwaysFn: null,
        done(fn) { this.doneFn = fn; return this; },
        fail(fn) { this.failFn = fn; return this; },
        always(fn) { this.alwaysFn = fn; return this; },
        timeout() { this.failFn(); this.alwaysFn(); },
        respond(response) { this.doneFn(response); this.alwaysFn(); }
    };
    requests.push(request);
    return request;
};
const status = element();
vm.runInNewContext(source.slice(start, stop), {
    isDrawIo: true, qId: 17, attemptId: 23, $, $container: element(), $status: status,
    markState: state => states.push(state),
    showUploadedPreview: () => { previews++; },
    getAntiForgeryToken: () => 'synthetic-token',
    FormData: class { constructor() { this.parts = new Map(); } append(k, v) { this.parts.set(k, v); } },
    Uint8Array, crypto: { getRandomValues: a => a.fill(++nonceSeed) }
});
assert.ok(picker && upload, 'actual picker and button created');
function select(file) {
    // Simulate even an unexpected programmatic change while the picker is disabled.
    picker[0].files = [file];
    picker.handlers.change();
}
function click() { upload.handlers.click(); }
const A = Object.freeze({ name: 'A.png', size: 100 });
const B = Object.freeze({ name: 'B.png', size: 101 });
const C = Object.freeze({ name: 'C.png', size: 102 });
const success = { IsSuccess: true };
const rejected = { IsSuccess: false, Message: 'Không lưu được ảnh mới; ảnh đã lưu trước đó không thay đổi.' };
const pending = { IsSuccess: false, Message: 'Ảnh đang được lưu; chưa xác nhận nộp. Hãy giữ ảnh và thử lại.' };

select(A); click();
assert.equal(requests.length, 1);
assert.equal(requests[0].parts.get('image'), A);
const aId = requests[0].parts.get('requestId');
assert.equal(picker.disabled, true, 'freeze picker while image A in-flight');
assert.equal(upload.disabled, true);
select(B); click();
assert.equal(requests.length, 1, 'no competing upload while A is in-flight');
requests[0].timeout();
assert.equal(states.length, 0, 'ambiguous HTTP failure is not an upload ACK');
assert.equal(picker.disabled, true, 'picker stays frozen after lost reply');
assert.equal(upload.disabled, false, 'retry remains available');
assert.match(upload.caption, /Thử lại/);

select(B); click();
assert.equal(requests.length, 2);
assert.equal(requests[1].parts.get('image'), A, 'retry sends the exact frozen A File, not newly selected B');
assert.equal(requests[1].parts.get('requestId'), aId, 'same idempotency nonce');
requests[0].respond(success); // stale response from earlier attempt, even for the same nonce
assert.equal(states.length, 0);
assert.equal(upload.disabled, true, 'stale callback must not release a newer flight');
requests[1].respond(pending);
assert.equal(states.length, 0);
assert.equal(picker.disabled, true);
click();
assert.equal(requests[2].parts.get('image'), A);
assert.equal(requests[2].parts.get('requestId'), aId);
requests[2].respond(success);
assert.deepEqual(states, ['uploaded']);
assert.equal(previews, 1);
assert.equal(picker.disabled, false);
assert.equal(picker[0].files.length, 0, 'terminal success clears picker, requiring a new explicit selection');

select(B); click();
assert.notEqual(requests[3].parts.get('requestId'), aId);
assert.equal(requests[3].parts.get('image'), B);
requests[2].respond(success); // late duplicate success for A cannot ACK image B
assert.deepEqual(states, ['uploaded']);
assert.equal(previews, 1);
assert.equal(upload.disabled, true);
requests[3].respond(rejected);
assert.deepEqual(states, ['uploaded'], 'terminal rejection does not alter acknowledged prior image');
assert.equal(picker.disabled, false);

select({ name: 'too-big.png', size: 5 * 1024 * 1024 + 1 }); click();
assert.equal(requests.length, 4, 'oversize image rejected before any request');
select(C); click();
assert.equal(requests[4].parts.get('image'), C);
requests[4].respond({ IsSuccess: false, Message: 'Vui lòng chọn ảnh PNG xuất từ draw.io (tối đa 5 MB).' });
assert.equal(picker.disabled, false, 'definitive pre-enqueue validation failure permits replacement');
console.log('Exam draw.io frozen retry bytes/nonce, stale callbacks and terminal release: PASS');
