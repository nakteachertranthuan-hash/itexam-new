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

async function checkDrawingZipDownload() {
    const selection = { classId: '8 A', examId: '0' };
    const downloads = [];
    const alerts = [];
    const revoked = [];
    let handler;
    let respond;
    let requests = 0;
    const button = {
        disabled: false,
        label: 'Tải ZIP ảnh draw.io (tất cả lượt đã nộp)',
        text(label) {
            if (label === undefined) return this.label;
            this.label = label;
            return this;
        },
        prop(name, value) { this[name] = value; return this; },
        on(event, callback) { assert.equal(event, 'click'); handler = callback; }
    };
    const originalLabel = button.label;
    const downloadContext = {
        $(selector) {
            if (selector === button || selector === '#btn-download-exam-drawings') return button;
            if (selector === '#exam-filter-class') return { val: () => selection.classId };
            if (selector === '#exam-filter-exam') return { val: () => selection.examId };
            return { prop() {} };
        },
        Swal: { fire({ icon, text }) { assert.equal(icon, 'error'); alerts.push(text); } },
        fetch(url, options) {
            assert.equal(url, '/TeacherDashboard/DownloadExamDrawingZip?examId=0&classId=8%20A');
            assert.equal(options.credentials, 'same-origin');
            requests++;
            return new Promise(resolve => { respond = resolve; });
        },
        URL: {
            createObjectURL(blob) { assert.equal(blob, 'zip bytes'); return 'blob:zip'; },
            revokeObjectURL(url) { revoked.push(url); }
        },
        document: {
            body: { appendChild() {} },
            createElement(tag) {
                assert.equal(tag, 'a');
                return { click() { assert.equal(this.href, 'blob:zip'); downloads.push(this.download); }, remove() {} };
            }
        },
        setTimeout(callback) { callback(); }
    };
    const refreshStart = source.indexOf('function refreshExamActions()');
    const refreshEnd = source.indexOf("$('#exam-filter-class, #exam-filter-exam').on", refreshStart);
    const zipStart = source.indexOf('function examDrawingZipFileName(');
    const zipEnd = source.indexOf('function resetPracticeGradeImportUi()', zipStart);
    assert.ok(refreshStart >= 0 && refreshEnd > refreshStart && zipStart >= 0 && zipEnd > zipStart);
    vm.createContext(downloadContext);
    vm.runInContext("let downloadingExamDrawings = false; const downloadExamDrawingsUrl = '/TeacherDashboard/DownloadExamDrawingZip';" +
        source.slice(refreshStart, refreshEnd) + source.slice(zipStart, zipEnd), downloadContext);

    for (const [status, text] of [[403, 'Bạn không có quyền tải.'], [404, 'Lớp chưa có ảnh.']]) {
        const pending = handler.call(button);
        assert.equal(button.disabled, true);
        assert.equal(button.label, 'Đang tải ZIP...');
        downloadContext.refreshExamActions();
        assert.equal(button.disabled, true, 'Changing filters may not re-enable an in-flight request');
        await handler.call(button);
        respond({ ok: false, status, text: async () => text });
        await pending;
        assert.equal(alerts.at(-1), text);
        assert.equal(button.label, originalLabel);
        assert.equal(button.disabled, false);
    }
    assert.equal(requests, 2);
    assert.deepEqual(downloads, []);

    const htmlResponse = {
        ok: true,
        headers: { get: () => 'text/html; charset=utf-8' },
        blob: async () => assert.fail('HTML must not be downloaded')
    };
    for (const [response, expectedMessage] of [
        [{ ...htmlResponse, redirected: true }, /Vui lòng đăng nhập lại/],
        [{ ok: false, status: 401 }, /Vui lòng đăng nhập lại/],
        [htmlResponse, /Máy chủ không trả về tệp ZIP/]
    ]) {
        const rejected = handler.call(button);
        respond(response);
        await rejected;
        assert.match(alerts.at(-1), expectedMessage);
        assert.equal(button.disabled, false);
        assert.equal(button.label, originalLabel);
    }
    assert.deepEqual(downloads, []);

    const pending = handler.call(button);
    selection.classId = '';
    respond({
        ok: true,
        headers: {
            get: header => ({
                'Content-Type': 'application/zip',
                'Content-Disposition': 'attachment; filename="fallback.zip"; filename*=UTF-8\'vi\'%E1%BA%A2nh%20l%E1%BB%9Bp.zip'
            })[header]
        },
        blob: async () => 'zip bytes'
    });
    await pending;
    assert.deepEqual(downloads, ['Ảnh lớp.zip']);
    assert.deepEqual(revoked, ['blob:zip']);
    assert.equal(button.disabled, true, 'Do not re-enable if the teacher cleared the class while downloading');
    assert.equal(button.label, originalLabel);

    const name = downloadContext.examDrawingZipFileName;
    assert.equal(name('attachment; filename="Đề; lớp.zip"; filename*=UTF-8\'\'%GG'), 'Đề; lớp.zip');
    assert.equal(name("attachment; filename*=UTF-8''..%2F8A.zip"), '_8A.zip');
    assert.equal(name(null), 'Anh-drawio.zip');
    console.log('PASS teacher desk: ZIP errors and expired sessions stay in place; only ZIP responses are saved with UTF-8 filenames');
}

checkDrawingZipDownload().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
