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
