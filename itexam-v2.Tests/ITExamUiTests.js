const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const read = file => fs.readFileSync(path.join(__dirname, '..', file), 'utf8');
const source = read('Scripts/itexam-ui.js');
const layout = read('Views/Shared/_Layout.cshtml');
assert.match(layout, /if \(!isHomeIndex && !isLoginPage\)\s*\{\s*<link[^>]+itexam-ui\.css[^>]+>\s*<script[^>]+itexam-ui\.js/);
assert.match(layout, /if \(useWorkspaceContentTheme && !isLoginPage\)\s*\{\s*<link[^>]+workspace-studio\.css/);
assert.match(read('Views/Account/Login.cshtml'), /Không gian nhỏ\.<br \/>Tri thức lớn\./);
assert.doesNotMatch(read('Content/itexam-ui.css'), /itexam-brand-|itexam-wordmark|workspace-brand/);
const dom = new JSDOM(`
    <nav class="workspace-menu"><a href="/Lesson">Học lý thuyết</a>
        <a href="/Exam">Kiểm tra</a><a href="https://example.com/">External</a></nav>
    <div class="workspace-topbar-actions"></div>
    <div id="workspace-main">
        <div class="studio-overview"></div>
        <div class="itx-search" hidden><input><span role="status"></span><button hidden></button></div>
        <div data-itx-title="Tính điểm trung bình"></div><div data-itx-title="Mạng máy tính"></div>
        <div class="itx-zoom" hidden><button></button><button></button><button></button></div>
        <div class="itx-reading"></div>
        <div hidden><output id="itx-score"></output></div><span id="exam-total-score">6</span>
        <progress hidden id="itx-answer-progress"></progress><span id="answered-counter">1/3 đã làm</span>
        <nav id="adminManageTabs"><button id="admin-tab-users"></button></nav>
    </div>`, { url: 'https://example.test/AdminManage#users', runScripts: 'outside-only' });
const { window } = dom;
const doc = window.document;
const find = selector => doc.querySelector(selector);
window.HTMLDialogElement.prototype.showModal = function () { this.open = true; };
let selected = false;
find('#admin-tab-users').onclick = () => { selected = true; };
window.eval(source);
window.dispatchEvent(new window.Event('load'));
assert.equal(selected, true);
function type(selector, text) {
    find(selector).value = text;
    find(selector).dispatchEvent(new window.Event('input'));
}
type('.itx-search input', 'trung DIEM');
assert.deepEqual([...doc.querySelectorAll('[data-itx-title]')].map(x => x.hidden), [false, true]);
type('.itx-search input', 'zzzz');
assert.match(find('[role=status]').textContent, /Không tìm/);
find('.itx-search button').click();
assert.equal(doc.querySelectorAll('[data-itx-title][hidden]').length, 0);
find('.itx-open').click();
assert.equal(doc.querySelectorAll('dialog a').length, 2);
assert.ok(find('.itx-mobile-find'));
find('#itx-find-input').dispatchEvent(new window.KeyboardEvent('keydown', {key:'ArrowDown'}));
assert.equal(doc.activeElement.pathname, '/Lesson');
doc.activeElement.dispatchEvent(new window.KeyboardEvent('keydown', {key:'ArrowDown', bubbles:true}));
assert.equal(doc.activeElement.pathname, '/Exam');
type('#itx-find-input', 'thuyet hoc');
assert.equal(find('dialog a').pathname, '/Lesson');
type('#itx-find-input', 'kiem tra');
assert.equal(find('dialog a').pathname, '/Exam');
for (let i = 0; i < 9; i++) find('.itx-zoom button:last-child').click();
assert.equal(find('.itx-zoom button:nth-child(2)').textContent, '160%');
find('.itx-zoom button:nth-child(2)').click();
assert.equal(window.localStorage.getItem('itexam.reading.scale'), '100');
assert.equal(find('#itx-score').textContent, '6 điểm');
assert.equal(find('progress').value, 1);
find('#exam-total-score').textContent = '10';
find('#answered-counter').textContent = '3/3 đã làm';
setImmediate(() => {
    assert.equal(find('#itx-score').textContent, '10 điểm');
    assert.equal(find('progress').max, 3);
    assert.equal(find('progress').value, 3);
    window.close();
    console.log('PASS ITExam UI: scoped assets, role links, filters, zoom, admin shortcuts, score and progress');
});
