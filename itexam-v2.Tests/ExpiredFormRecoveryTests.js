const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const script = fs.readFileSync(path.join(__dirname, '../Scripts/expired-form-recovery.js'), 'utf8');
const header = 'X-ITExam-Expired-Form';
const expired = { status: 400, headers: new Headers({ [header]: '1' }) };

function page(storage = new Map(), user = '7', pathname = '/Exam/Result/0') {
    let ready, click, prefilter;
    const calls = [];
    const inputs = ['text', 'textarea', 'password', 'hidden'].map((type, index) => ({
        id: 'field-' + index, type, value: '', defaultValue: '',
        closest: () => null, getClientRects: () => [1]
    }));
    const dialog = {
        open: false, showModal() { this.open = true; },
        addEventListener() {},
        querySelector: () => ({ addEventListener: (_, callback) => { click = callback; } })
    };
    const document = {
        baseURI: 'https://school.test' + pathname,
        body: { dataset: { expiredFormUser: user } },
        getElementById: () => dialog,
        querySelectorAll: () => inputs,
        addEventListener: (_, listener) => { ready = listener; }
    };
    const $ = callback => callback();
    $.ajaxPrefilter = callback => { prefilter = callback; };
    const window = {
        Request, jQuery: $, getComputedStyle: () => ({ visibility: 'visible' }),
        location: { origin: 'https://school.test', pathname, search: '', hash: '', reload: () => calls.push('reload') },
        sessionStorage: {
            getItem: key => storage.get(key),
            setItem: (key, value) => storage.set(key, value),
            removeItem: key => storage.delete(key)
        },
        fetch: async (input, init) => {
            calls.push([input, init]);
            return expired;
        },
        alert: message => calls.push(message)
    };
    vm.runInNewContext(script, { window, document, URL, Headers });
    return {
        window, dialog, calls, inputs, click, ready,
        ajaxError(status, value) {
            const xhr = { status, getResponseHeader: name => name === header && value, fail: callback => callback(xhr) };
            prefilter({}, {}, xhr);
        }
    };
}

test('Only the marked AJAX error opens the dialog; save draft only when reload is clicked', async () => {
    const storage = new Map();
    const first = page(storage);
    first.inputs.forEach((input, index) => { input.value = 'changed-' + index; });
    first.window.itexamExpiredForm.register('grade', { capture: () => ({ attempt: 0 }) });
    first.ajaxError(401, '1');
    first.ajaxError(400, null);
    assert.equal(first.dialog.open, false);
    first.ajaxError(400, '1');
    assert.equal(first.dialog.open, true);
    first.window.alert('generic');
    assert.equal(storage.size, 0);
    first.click();
    assert.deepEqual(first.calls, ['reload']);
    assert.doesNotMatch([...storage.values()][0], /changed-[23]/);

    const otherUser = page(storage, '8');
    await otherUser.ready();
    assert.equal(otherUser.inputs[0].value, '');
    const otherAttempt = page(storage, '7', '/Exam/Result/1');
    await otherAttempt.ready();
    assert.equal(otherAttempt.inputs[0].value, '');

    const reloaded = page(storage);
    let restored;
    reloaded.window.itexamExpiredForm.register('grade', {
        async restore(draft) {
            await Promise.resolve();
            restored = draft.attempt;
        }
    });
    await reloaded.ready();
    assert.equal(restored, 0);
    assert.deepEqual(reloaded.inputs.map(input => input.value), ['changed-0', 'changed-1', '', '']);
    assert.equal(storage.size, 0);
    assert.deepEqual(reloaded.calls, []);
});

test('Fetch identifies same-origin writes as AJAX and exposes the original expired response', async () => {
    const tab = page();
    const request = new Request('https://school.test/Exam/GradePracticeAnswer', { method: 'POST', body: 'score=1' });
    assert.equal(await tab.window.fetch(request), expired);
    assert.equal(tab.calls[0][1].headers.get('X-Requested-With'), 'XMLHttpRequest');
    assert.equal(tab.dialog.open, true);
    await tab.window.fetch('/Exam/AttemptPracticeGradeDetails');
    await tab.window.fetch('https://external.test/submit', { method: 'POST' });
    assert.equal(tab.calls[1][1], undefined);
    assert.equal(tab.calls[2][1].headers, undefined);
});

test('SessionPing can opt out of the dialog without changing its expired response', async () => {
    const tab = page();
    assert.equal(await tab.window.fetch('/LoginAlerts/SessionPing', {
        method: 'POST', recoverExpiredForm: false
    }), expired);
    assert.equal(tab.dialog.open, false);
    await tab.window.fetch('/Account/DecideLoginTransfer', { method: 'POST' });
    assert.equal(tab.dialog.open, true);
});
