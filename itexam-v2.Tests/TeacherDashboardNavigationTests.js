/* Runs the production hash-navigation function without a browser, server or DB. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../Views/TeacherDashboard/Index.cshtml'), 'utf8');
assert.doesNotMatch(source, /Gemini|OpenRouter|CheckAiGradingConnections/i, 'AI grading is not available in the teacher dashboard');
assert.match(source, /id="btn-open-import-exam-grades"/, 'Manual grade import remains available');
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

async function checkSubmissionZipDownload() {
    const selection = { classId: '8 A', examId: '0' };
    const downloads = [];
    const revoked = [];
    const blobParts = [];
    const timers = new Map();
    const token = '01010101010101010101010101010101';
    const progressUpdates = [
        { Stage: 'fetching', Completed: 2, Total: 5 },
        { Stage: 'compressing', Completed: 5, Total: 5 }
    ];
    let nextTimer = 0;
    let handler;
    let respond;
    let requests = 0;
    const button = {
        disabled: false,
        label: 'Tải ZIP bài làm của lớp',
        text(label) {
            if (label === undefined) return this.label;
            this.label = label;
            return this;
        },
        prop(name, value) { this[name] = value; return this; },
        on(event, callback) { assert.equal(event, 'click'); handler = callback; }
    };
    const originalLabel = button.label;
    const notice = element('alert-info d-none');
    const close = element('d-none');
    const message = { text(value) { this.value = value; } };
    function element(classes) {
        const names = new Set(classes.split(' '));
        return {
            names,
            addClass(name) { names.add(name); return this; },
            removeClass(values) { for (const name of values.split(' ')) names.delete(name); return this; },
            toggleClass(name, enabled) { if (enabled) names.add(name); else names.delete(name); return this; },
            on(event, callback) { assert.equal(event, 'click'); this.click = callback; }
        };
    }
    function expectNotice(value, state) {
        assert.equal(notice.names.has('d-none'), false);
        assert.deepEqual([...notice.names], ['alert-' + state]);
        assert.equal(close.names.has('d-none'), state === 'info');
        if (typeof value === 'string') assert.equal(message.value, value);
        else assert.match(message.value, value);
    }
    const downloadContext = {
        $(selector) {
            if (selector === button || selector === '#btn-download-exam-submissions') return button;
            if (selector === '#exam-filter-class') return { val: () => selection.classId };
            if (selector === '#exam-filter-exam') return { val: () => selection.examId };
            if (selector === '#exam-submission-zip-notice') return notice;
            if (selector === '#dismiss-exam-submission-zip-notice') return close;
            if (selector === '#exam-submission-zip-message') return message;
            return { prop() {} };
        },
        window: { crypto: { getRandomValues: bytes => bytes.fill(1) } },
        Blob: class extends Blob {
            constructor(parts, options) {
                super(parts, options);
                blobParts.push(parts);
            }
        },
        fetch(url, options) {
            assert.equal(options.credentials, 'same-origin');
            if (url === '/ExamDrawingZip/Progress?progressToken=' + token) {
                return Promise.resolve({ ok: true, json: async () => progressUpdates.shift() });
            }
            assert.equal(url, '/ExamDrawingZip/DownloadSubmissions?examId=0&classId=8%20A&progressToken=' + token);
            requests++;
            return new Promise(resolve => { respond = resolve; });
        },
        URL: {
            createObjectURL(blob) { assert.equal(blob.size, 10); assert.equal(blob.type, 'application/zip'); return 'blob:zip'; },
            revokeObjectURL(url) { revoked.push(url); }
        },
        document: {
            body: { appendChild() {} },
            createElement(tag) {
                assert.equal(tag, 'a');
                return { click() { assert.equal(this.href, 'blob:zip'); downloads.push(this.download); }, remove() {} };
            }
        },
        setTimeout(callback, delay) {
            if (delay === 0) return callback();
            assert.equal(delay, 700);
            timers.set(++nextTimer, callback);
            return nextTimer;
        },
        clearTimeout(id) { timers.delete(id); }
    };
    const refreshStart = source.indexOf('function refreshExamActions()');
    const refreshEnd = source.indexOf("$('#exam-filter-class, #exam-filter-exam').on", refreshStart);
    const zipStart = source.indexOf('function examSubmissionZipFileName(');
    const zipEnd = source.indexOf('const importModal =', zipStart);
    assert.ok(refreshStart >= 0 && refreshEnd > refreshStart && zipStart >= 0 && zipEnd > zipStart);
    vm.createContext(downloadContext);
    assert.ok(source.includes('@Url.Action("DownloadSubmissions", "ExamDrawingZip")'));
    assert.match(source, /<\/main>\s*<div id="exam-submission-zip-notice" class="[^"]*position-fixed/);
    const controller = fs.readFileSync(path.join(__dirname, '../Controllers/DashboardControllers.cs'), 'utf8');
    assert.match(controller, /Task<ActionResult> Download\([^\n]+\)\s*=>\s*DownloadArchive\(examId, classId, progressToken, drawingsOnly: true\)/,
        'The standalone draw.io ZIP export still delegates to the archive route');
    vm.runInContext("let downloadingExamSubmissions = false; const downloadExamSubmissionsUrl = '/ExamDrawingZip/DownloadSubmissions';" +
        "const examDrawingZipProgressUrl = '/ExamDrawingZip/Progress';" +
        source.slice(refreshStart, refreshEnd) + source.slice(zipStart, zipEnd), downloadContext);

    for (const [status, text] of [[403, 'Bạn không có quyền tải.'], [404, 'Lớp chưa có bài làm.']]) {
        const pending = handler.call(button);
        assert.equal(button.disabled, true);
        assert.equal(button.label, 'Đang tải ZIP...');
        expectNotice(button.label, 'info');
        close.click();
        expectNotice(button.label, 'info');
        downloadContext.refreshExamActions();
        assert.equal(button.disabled, true, 'Changing filters may not re-enable an in-flight request');
        await handler.call(button);
        respond({ ok: false, status, text: async () => text });
        await pending;
        expectNotice(text, 'danger');
        assert.equal(button.label, originalLabel);
        assert.equal(button.disabled, false);
        close.click();
        assert.equal(notice.names.has('d-none'), true);
    }
    assert.equal(requests, 2);
    assert.deepEqual(downloads, []);
    assert.equal(timers.size, 0);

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
        expectNotice(expectedMessage, 'danger');
        assert.equal(button.disabled, false);
        assert.equal(button.label, originalLabel);
    }
    assert.deepEqual(downloads, []);

    const pending = handler.call(button);
    for (const label of ['Đang lấy tệp 2/5…', 'Đang nén…']) {
        const [id, poll] = timers.entries().next().value;
        timers.delete(id);
        await poll();
        assert.equal(button.label, label);
        expectNotice(label, 'info');
    }
    selection.classId = '';
    const chunks = [
        { label: 'Đang tải về…', value: new Uint8Array(4) },
        { label: 'Đang tải về… 40%', value: new Uint8Array(6) },
        { label: 'Đang tải về… 100%', done: true }
    ];
    respond({
        ok: true,
        headers: {
            get: header => ({
                'Content-Type': 'application/zip',
                'Content-Length': '10',
                'Content-Disposition': 'attachment; filename="fallback.zip"; filename*=UTF-8\'vi\'%E1%BA%A2nh%20l%E1%BB%9Bp.zip'
            })[header]
        },
        body: { getReader: () => ({
            async read() {
                const chunk = chunks.shift();
                assert.equal(button.label, chunk.label);
                expectNotice(chunk.label, 'info');
                return chunk;
            },
            releaseLock() {}
        }) }
    });
    await pending;
    assert.deepEqual(downloads, ['Ảnh lớp.zip']);
    assert.deepEqual(revoked, ['blob:zip']);
    assert.equal(button.disabled, true, 'Do not re-enable if the teacher cleared the class while downloading');
    assert.equal(button.label, originalLabel);
    assert.equal(timers.size, 0);
    expectNotice(/Ảnh lớp\.zip$/, 'success');
    close.click();
    assert.equal(notice.names.has('d-none'), true);

    const updateProgress = label => button.text(label);
    const withoutLength = await downloadContext.readExamSubmissionZip({
        headers: { get: () => null },
        blob: async () => 'zip bytes'
    }, updateProgress);
    assert.equal(withoutLength, 'zip bytes');
    assert.equal(button.label, 'Đang tải về…');

    const batchSize = 8 * 1024 * 1024;
    const fullBatch = new Uint8Array(batchSize).fill(37);
    const tail = Uint8Array.of(61);
    const largeZipChunks = [fullBatch, fullBatch, tail];
    const largeZip = await downloadContext.readExamSubmissionZip({
        headers: { get: header => header === 'Content-Length' ? String(2 * batchSize + 1) : null },
        body: { getReader: () => ({
            async read() {
                assert.equal(blobParts.length, 1 + Math.min(2, 3 - largeZipChunks.length));
                return largeZipChunks.length ? { value: largeZipChunks.shift() } : { done: true };
            },
            releaseLock() {}
        }) }
    }, updateProgress);
    assert.equal(largeZip.type, 'application/zip');
    assert.equal(largeZip.size, 2 * batchSize + 1);
    assert.equal(blobParts.length, 4);
    assert.equal(blobParts[3].length, 3);
    assert.ok(blobParts[3][0] instanceof Blob && blobParts[3][1] instanceof Blob);
    assert.equal(Buffer.from(await largeZip.arrayBuffer()).compare(Buffer.concat([fullBatch, fullBatch, tail])), 0);
    assert.equal(button.label, 'Đang tải về… 100%');

    const name = downloadContext.examSubmissionZipFileName;
    assert.equal(name('attachment; filename="Đề; lớp.zip"; filename*=UTF-8\'\'%GG'), 'Đề; lớp.zip');
    assert.equal(name("attachment; filename*=UTF-8''..%2F8A.zip"), '_8A.zip');
    assert.equal(name(null), 'Bai-lam.zip');
    console.log('PASS teacher desk: ZIP notice shows stages, download percentage, success, and errors and can be dismissed when done; UTF-8 filenames preserved');
}

async function checkPendingZipDownload() {
    const { JSDOM } = require('jsdom');
    const pageSource = fs.readFileSync(path.join(__dirname, '../Views/TeacherDashboard/PracticalGrading.cshtml'), 'utf8');
    const markup = pageSource.match(/<main[\s\S]*?<\/main>/)[0].replace(/@Url\.Action\("[^"]+", "[^"]+"\)/g, '/unused');
    const script = pageSource.match(/<script>\s*([\s\S]*?)<\/script>/)[1];
    const dom = new JSDOM(markup, { runScripts: 'outside-only', url: 'https://example.test/unused' });
    const { window: w } = dom;
    const el = id => w.document.getElementById(id);
    const page = el('practical-grading');
    page.dataset.zipUrl = '/zip';
    page.dataset.zipProgressUrl = '/progress';
    w.createPracticeGradeImport = () => ({ setContext() {} });
    const headers = new Map([['Content-Type', 'application/zip'], ['Content-Disposition', 'attachment; filename="Pending.zip"']]);
    let request;
    let response;
    w.fetch = (url, options) => {
        request = { url, options };
        return Promise.resolve(response);
    };
    w.URL.createObjectURL = () => 'blob:pending';
    w.URL.revokeObjectURL = () => {};
    let saved;
    w.HTMLAnchorElement.prototype.click = function () { saved = this.download; };
    const model = {
        GradeLevel: 10, ExamId: 5, ClassId: null, Grades: [10], Classes: [{ ClassId: 3, ClassName: '10A1' }],
        Exams: [{ ExamId: 5, Title: 'Excel', PendingAttemptCount: 1 }],
        Attempts: [{ AttemptId: 1, StudentName: 'An', CurrentScore: 0, ProvisionalMaxScore: 1 }]
    };
    w.eval(script.replace(/@Html\.Raw\([^\n]+/, JSON.stringify(model) + ';'));
    const flush = () => new Promise(resolve => setImmediate(resolve));
    response = { ok: false, headers: new Map([['Content-Type', 'text/plain']]), text: async () => 'Không thể tải.' };
    el('grading-download').click();
    await flush();
    assert.equal(new URL(request.url, w.location.href).searchParams.has('classId'), false);
    assert.equal(el('grading-zip-error').hidden, false);
    assert.equal(el('grading-zip-message').textContent, 'Không thể tải.');
    response = { ok: true, headers, blob: async () => new w.Blob(['zip']) };
    el('grading-zip-retry').click();
    await flush();
    assert.equal(saved, 'Pending.zip');
    assert.equal(el('grading-zip-bar').value, 100);
    response = { ok: true, headers, blob: () => new Promise(() => {}) };
    el('grading-download').click();
    el('grading-zip-cancel').click();
    assert.equal(request.options.signal.aborted, true);
    assert.equal(el('grading-download').disabled, false);
    response = { ok: true, json: async () => ({ ...model, ClassId: 3, Attempts: [] }) };
    el('grading-class').value = '3';
    el('grading-class').dispatchEvent(new w.Event('change'));
    await flush();
    assert.equal(el('grading-download').disabled, true);
    assert.equal(el('grading-zip-panel').hidden, true);
    dom.window.close();
    console.log('PASS practical grading: all-class ZIP, server error, retry, cancellation, and empty selection');
}

checkSubmissionZipDownload().then(checkPendingZipDownload).catch(error => {
    console.error(error);
    process.exitCode = 1;
});
