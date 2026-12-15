const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function run(script, globals) {
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../Scripts', script), 'utf8'), globals);
}

const frameWindow = {};
const status = { textContent: '' };
let fullscreenRequests = 0;
let click;
let onMessage;
let onLoad;
const frame = {
    contentWindow: frameWindow,
    height: 680,
    dataset: { frameUrl: '/Lesson/InteractiveFrame?token=test' },
    addEventListener: (type, listener) => { onLoad = listener; },
    requestFullscreen: () => {
        fullscreenRequests++;
        return Promise.resolve();
    }
};
const selectors = {
    '[data-interactive-frame]': {
        content: { querySelector: () => ({ cloneNode: () => frame }) },
        replaceWith: element => { assert.equal(element.src, frame.dataset.frameUrl); }
    },
    '[data-interactive-status]': status,
    '[data-interactive-fullscreen]': { addEventListener: (type, listener) => { click = listener; } }
};
run('lesson-interactive-viewer.js', {
    document: { fullscreenEnabled: true, querySelectorAll: () => [{ querySelector: selector => selectors[selector] }] },
    window: { innerHeight: 800, addEventListener: (type, listener) => { onMessage = listener; } }
});

assert.equal(frame.src, frame.dataset.frameUrl);
onLoad();
assert.equal(frame.src, frame.dataset.frameUrl);
onMessage({ source: {}, origin: 'null', data: { type: 'itexam:resize', height: 900 } });
onMessage({ source: {}, origin: 'null', data: { type: 'itexam:finish' } });
onMessage({ source: {}, origin: 'null', data: { type: 'itexam:checkpoint', id: 'other' } });
assert.equal(frame.height, 680);
assert.equal(status.textContent, '');
onMessage({ source: frameWindow, origin: 'null', data: { type: 'itexam:resize', height: 10000 } });
assert.equal(frame.height, 1600);
onMessage({ source: frameWindow, origin: 'null', data: { type: 'itexam:resize', height: 1 } });
assert.equal(frame.height, 600);
onMessage({ source: frameWindow, origin: 'null', data: { type: 'itexam:resize', height: Infinity } });
assert.equal(frame.height, 600);
click();
assert.equal(fullscreenRequests, 1);

let onReady;
const types = [];
const body = { scrollHeight: 20, getBoundingClientRect: () => ({ height: 20, top: 0 }) };
const window = {
    scrollY: 0,
    addEventListener() {},
    parent: {
        postMessage(data, target) {
            assert.equal(target, '*');
            types.push(data.type);
            onMessage({ source: frameWindow, origin: 'null', data });
        }
    }
};
run('itexam-lesson.js', { window, document: { body, documentElement: { scrollHeight: 730 },
    addEventListener: (type, listener) => { onReady = listener; } } });
onReady();
assert.equal(frame.height, 730);
window.ITExamLesson.checkpoint('first', ['a']);
window.ITExamLesson.checkpoint('first', ['b']);
assert.match(status.textContent, /1 checkpoint/);
window.ITExamLesson.finish();
assert.match(status.textContent, /chưa được xác minh/);
assert.deepEqual(types, ['itexam:resize', 'itexam:checkpoint', 'itexam:checkpoint', 'itexam:finish']);
onLoad();
assert.equal(frame.src, 'about:blank');
assert.equal(frame.hidden, true);
assert.match(status.textContent, /Bài học đã cố chuyển sang trang khác/);
onLoad();
onMessage({ source: frameWindow, data: { type: 'itexam:finish' } });
assert.match(status.textContent, /Bài học đã cố chuyển sang trang khác/);
console.log('PASS interactive lesson viewer: verified frame source, bounded resize, fullscreen, and unverified checkpoint messages');

async function checkStudentSubmission() {
    function classes() {
        const values = new Set();
        return {
            add: value => values.add(value),
            contains: value => values.has(value),
            toggle: (value, force) => force ? values.add(value) : values.delete(value)
        };
    }
    const progress = { value: 0, max: 1 };
    const count = { textContent: '0 / 1', classList: classes() };
    const pendingIcon = { hidden: false };
    const doneIcon = { hidden: true };
    const retry = { hidden: true, textContent: 'Chưa đúng — hãy thử lại' };
    const stateParts = {
        '[data-checkpoint-pending]': pendingIcon,
        '[data-checkpoint-done]': doneIcon,
        '[data-checkpoint-retry]': retry
    };
    const state = { dataset: { checkpointKey: 'first', verified: '0' }, classList: classes(),
        querySelector: selector => stateParts[selector] };
    const details = { hidden: true };
    let toggleClick;
    const toggleAttributes = { 'aria-expanded': 'false' };
    const toggle = { textContent: 'Xem chi tiết',
        addEventListener: (type, listener) => { assert.equal(type, 'click'); toggleClick = listener; },
        setAttribute: (name, value) => { toggleAttributes[name] = value; } };
    let submission;
    let resultMessage;
    let frameListener;
    let callback;
    const parent = {};
    const studentFrame = {
        ...frame,
        contentWindow: {
            postMessage(data, target) {
                assert.equal(target, '*');
                resultMessage = data;
                frameListener({ source: parent, data });
            }
        }
    };
    const studentSelectors = { ...selectors, '[data-interactive-frame]': {
        content: { querySelector: () => ({ cloneNode: () => studentFrame }) },
        replaceWith() {}
    }, '[data-interactive-progress]': progress,
        '[data-interactive-count]': count,
        '[data-interactive-details]': details,
        '[data-interactive-details-toggle]': toggle };
    const lessonWindow = { parent, addEventListener: (type, listener) => { frameListener = listener; } };
    run('itexam-lesson.js', { window: lessonWindow, document: { addEventListener() {} } });
    lessonWindow.ITExamLesson.onCheckpointResult = result => { callback = result; };
    frameListener({ source: {}, data: { type: 'itexam:checkpoint-result' } });
    assert.equal(callback, undefined);
    const studyView = fs.readFileSync(path.join(__dirname, '../Views/Lesson/Study.cshtml'), 'utf8');
    const [, badgeListener] = studyView.match(/<script>\s*(document\.addEventListener\('itexam:lesson-completed',[\s\S]*?)<\/script>/);
    assert.match(studyView, /<template id="lesson-completed-badge">@CompletedLessonBadge\("Vừa xong"\)<\/template>/);
    const completedBadge = {};
    let displayedBadge = 'in-progress';
    const badgeTemplate = {
        content: { cloneNode: deep => { assert.equal(deep, true); return completedBadge; } },
        parentNode: { replaceChildren: badge => { displayedBadge = badge; } }
    };
    const document = Object.assign(new EventTarget(), {
        fullscreenEnabled: true,
        getElementById: id => id === 'lesson-completed-badge' && displayedBadge === 'in-progress' ? badgeTemplate : null,
        querySelector: () => ({ value: 'anti-forgery' }),
        querySelectorAll: () => [{
            dataset: { submitUrl: '/Lesson/SubmitCheckpoint', lessonId: '0', version: '2' },
            querySelector: selector => studentSelectors[selector],
            querySelectorAll: () => [state]
        }]
    });
    vm.runInNewContext(badgeListener, { document });
    run('lesson-interactive-viewer.js', {
        document, Event,
        window: { addEventListener: (type, listener) => { onMessage = listener; } },
        URLSearchParams,
        fetch: async (url, options) => {
            submission = { url, ...options };
            if (options.body.get('AnswerJson') === 'null') {
                return { json: async () => ({ IsSuccess: false, Message: 'Không thể kiểm tra câu trả lời.' }) };
            }
            const correct = options.body.get('AnswerJson') === '5';
            return { json: async () => ({ IsSuccess: true, Data: { Verified: correct, VerifiedCount: +correct, Completed: correct } }) };
        }
    });
    const send = async (answer, source = studentFrame.contentWindow) => {
        onMessage({ source, data: { type: 'itexam:checkpoint', id: 'first', answer } });
        await new Promise(resolve => setImmediate(resolve));
    };
    assert.equal(details.hidden, true);
    toggleClick();
    assert.equal(details.hidden, false);
    assert.equal(toggleAttributes['aria-expanded'], 'true');
    assert.equal(toggle.textContent, 'Thu gọn');
    toggleClick();
    assert.equal(details.hidden, true);
    assert.equal(toggleAttributes['aria-expanded'], 'false');
    assert.equal(toggle.textContent, 'Xem chi tiết');
    console.log('PASS checkpoint details open and close with synchronized button and aria-expanded');
    await send(8, {});
    assert.equal(submission, undefined);
    await send(null);
    assert.equal(retry.hidden, true);
    assert.equal(callback.error, 'Không thể kiểm tra câu trả lời.');
    await send(8);
    assert.equal(retry.hidden, false);
    assert.match(retry.textContent, /Chưa đúng/);
    assert.equal(state.dataset.verified, '0');
    assert.equal(state.classList.contains('text-success'), false);
    assert.equal(pendingIcon.hidden, false);
    assert.equal(doneIcon.hidden, true);
    assert.equal(progress.value, 0);
    assert.equal(count.classList.contains('text-success'), false);
    assert.equal(displayedBadge, 'in-progress');
    assert.equal(callback.verified, false);
    assert.equal(submission.url, '/Lesson/SubmitCheckpoint');
    assert.equal(submission.body.get('__RequestVerificationToken'), 'anti-forgery');
    assert.equal(submission.body.get('LessonId'), '0');
    assert.equal(submission.body.get('Version'), '2');
    await send(5);
    assert.equal(state.dataset.verified, '1');
    assert.equal(state.classList.contains('text-success'), true);
    assert.equal(pendingIcon.hidden, true);
    assert.equal(doneIcon.hidden, false);
    assert.equal(retry.hidden, true);
    assert.equal(progress.value, 1);
    assert.equal(count.textContent, '1 / 1');
    assert.equal(count.classList.contains('text-success'), true);
    assert.equal(resultMessage.completed, true);
    assert.equal(callback, resultMessage);
    assert.equal(displayedBadge, completedBadge);
    console.log('PASS student checkpoint viewer: protected POST, incorrect/verified progress, and frame callback');
    console.log('PASS HTML checkpoint completion replaces the Study status badge');
}

checkStudentSubmission().catch(error => { console.error(error); process.exitCode = 1; });
