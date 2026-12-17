const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const view = fs.readFileSync(path.join(__dirname, '../Views/Exam/TakeExam.cshtml'), 'utf8');
const guard = view.match(/if \(!isPreviewMode\) \{\s*const pageScrollKeys[\s\S]+?(?=\s*function getAntiForgeryToken)/);
assert.ok(guard);

for (const isPreviewMode of [false, true]) {
    const { window } = new JSDOM(`<body>
        <input id="input"><textarea id="textarea"></textarea><select id="select"></select>
        <div id="editor" contenteditable="true"></div><button><span id="button"></span></button>
        <a id="link" href="#"></a><div role="button"><span id="role"></span></div>
        <dialog open><div id="dialog"></div></dialog>
        <div role="dialog" aria-modal="true"><div id="modal"></div></div>
        <dialog><div id="closed"></div></dialog><div id="plain"></div>
        <iframe id="frame"></iframe>
    </body>`, { runScripts: 'outside-only' });
    const { document } = window;
    window.eval('const isPreviewMode = ' + isPreviewMode + ';\n' + guard[0]);
    const byId = id => document.getElementById(id);
    // jsdom does not implement isContentEditable.
    Object.defineProperty(byId('editor'), 'isContentEditable', { value: true });

    function check(target, key, options, prevented) {
        const event = new window.KeyboardEvent('keydown', { key, ...options, bubbles: true, cancelable: true });
        let atTarget;
        target.addEventListener('keydown', e => { atTarget = e.defaultPrevented; }, { once: true });
        target.dispatchEvent(event);
        assert.equal(atTarget, prevented, key + ': cancellation must occur in capture without stopping propagation');
    }

    for (const key of ['Home', 'End', 'PageUp', 'PageDown', ' ']) {
        for (const options of [{}, { ctrlKey: true }, { shiftKey: true }, { ctrlKey: true, shiftKey: true }]) {
            check(document.body, key, options, !isPreviewMode);
        }
    }
    for (const id of ['input', 'textarea', 'select', 'editor', 'button', 'link', 'role', 'dialog', 'modal', 'frame']) {
        check(byId(id), ' ', {}, false);
    }
    check(byId('closed'), 'Home', {}, !isPreviewMode);
    for (const key of ['Backspace', 'Enter', 'Tab', 'ArrowUp', 'a', 'Process']) {
        check(document.body, key, {}, false);
    }
    check(document.body, 'Home', { isComposing: true }, false);
    check(document.body, 'Home', { keyCode: 229 }, false);
    byId('input').focus();
    check(byId('plain'), 'Home', { ctrlKey: true }, false);
    window.close();
}
console.log('PASS TakeExam scroll guard: capture, student-only scope, and keyboard exceptions');
