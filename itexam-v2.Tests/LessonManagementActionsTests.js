const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const view = fs.readFileSync(path.join(__dirname, '../Views/Lesson/Manage.cshtml'), 'utf8');
const mainScript = fs.readFileSync(path.join(__dirname, '../Scripts/main_js.js'), 'utf8');
const actions = view.match(/<ul class="dropdown-menu dropdown-menu-end"[^>]*>([\s\S]*?)<\/ul>/);
assert.ok(actions, 'lesson actions render in one Bootstrap dropdown');
assert.match(view, /id="lesson-actions-@item\.Id"[^>]*data-bs-toggle="dropdown"/);
assert.match(actions[1], /onclick="loadLessonToEdit\(@item\.Id\)">Sửa<\/button>/);
assert.match(actions[1], /js-delete-lesson"\s+data-lesson-id="@item\.Id">Xóa<\/button>/);
assert.match(actions[1], /class="dropdown-item">Xem trước<\/a>/);
assert.doesNotMatch(actions[1], /js-lesson-availability/);
const quizHeader = view.slice(view.indexOf('const cardHtml'), view.indexOf("'<div class=\"card-body py-2\">'"));
assert.match(quizHeader, /class="card-header[^"]*flex-wrap/);
assert.match(quizHeader, /class="badge text-wrap/);
assert.match(quizHeader, /class="form-select[^"]*quiz-q-type mw-100/);
const resetStart = view.indexOf("$('#btn-reset-lesson').on(");
const resetEnd = view.indexOf("$('#btn-save-lesson').on(", resetStart);
const start = view.indexOf('function postLessonAction(');
const end = view.indexOf('filterPracticeTopicsByGrade();', start);
assert.ok(resetStart >= 0 && resetEnd > resetStart);
assert.ok(start >= 0 && end > start);

async function run() {
    const handlers = {};
    const options = ['open', 'locked', 'hidden'].map(value => ({ value, defaultSelected: value === 'open' }));
    const choose = {
        val: () => 'locked',
        is: () => true,
        prop() { return this; },
        data: () => 1,
        closest: () => ({ find: () => badge }),
        find: () => ({ each: callback => options.forEach(option => callback.call(option)) })
    };
    let badgeText = 'Đã xuất bản';
    const badge = {
        removeClass() { return this; },
        addClass() { return this; },
        text(value) { badgeText = value; return this; }
    };
    const fields = {
        'lesson-id': '2',
        'lesson-grade': '8',
        'lesson-order': '7',
        'lesson-title': 'Draft title',
        'lesson-summary': 'Draft summary',
        'lesson-content-html': '<p>Draft text</p>',
        'lesson-quiz-builder': 'Draft question'
    };
    let count = 2;
    let displayedCount = count;
    let submitted;
    let message;
    let confirmDelete = false;
    let focused;
    const remove = {
        is: () => false,
        prop() { return this; },
        data: () => 1,
        closest: () => ({ remove() { count--; } })
    };
    const $ = arg => {
        if (typeof arg !== 'string') return arg;
        if (arg === '#managed-lesson-count') return { text: value => { displayedCount = value; } };
        if (arg === '.js-managed-lesson') return { length: count };
        if (arg.startsWith('#lesson-actions-')) {
            return { trigger(event) { assert.equal(event, 'focus'); focused = arg; } };
        }
        const field = arg.slice(1);
        return {
            on(event, handler) { handlers[arg + ':' + event] = handler; },
            trigger(event) { handlers[arg + ':' + event](); },
            val(value) { if (value === undefined) return fields[field]; fields[field] = value; },
            prop() { return this; },
            empty() { fields[field] = ''; },
            text(value) { fields[field] = value; },
            show() {},
            remove() {}
        };
    };
    $.extend = Object.assign;
    $.post = (url, data) => {
        submitted = data;
        return { done(callback) { callback({ IsSuccess: true }); return this; }, fail() { return this; }, always(callback) { callback(); } };
    };
    const tinymce = {
        get(id) {
            return id === 'lesson-summary' ? null : {
                resetContent(value) {
                    assert.equal(displayedCount, 0, 'update the list before resetting an editor');
                    fields[id] = value;
                }
            };
        }
    };
    vm.runInNewContext(mainScript.slice(mainScript.indexOf('const EditorHelper ='))
        + view.slice(resetStart, resetEnd) + view.slice(start, end), {
        $,
        window: { tinymce },
        tinymce,
        interactiveEditor: { setLesson() {} },
        quizItems: [{ Content: 'Draft question' }],
        renderQuizBuilder: () => { fields['lesson-quiz-builder'] = ''; },
        filterPracticeTopicsByGrade() {},
        getAntiForgeryToken: () => 'token',
        Swal: { fire: async input => {
            assert.equal(input.returnFocus, false, 'do not restore focus to the hidden delete item');
            message = input.text;
            return { isConfirmed: confirmDelete };
        } }
    });

    handlers['.js-lesson-availability:change'].call(choose);
    assert.equal(submitted.isLocked, true);
    assert.equal(badgeText, 'Đã khóa');
    assert.equal(options.find(option => option.defaultSelected).value, 'locked');
    assert.equal(fields['lesson-title'], 'Draft title');

    const availabilityRequest = submitted;
    handlers['.js-delete-lesson:click'].call(remove);
    await Promise.resolve();
    assert.equal(submitted, availabilityRequest, 'canceling does not submit a delete request');
    assert.equal(displayedCount, 2);
    assert.equal(focused, '#lesson-actions-1');

    confirmDelete = true;
    handlers['.js-delete-lesson:click'].call(remove);
    await Promise.resolve();
    assert.equal(count, 1);
    assert.equal(displayedCount, 1);
    assert.equal(fields['lesson-id'], '2');
    assert.equal(fields['lesson-content-html'], '<p>Draft text</p>');
    assert.doesNotMatch(message, /chưa lưu/);

    remove.data = () => 2;
    handlers['.js-delete-lesson:click'].call(remove);
    await Promise.resolve();
    assert.equal(count, 0);
    assert.equal(displayedCount, 0);
    assert.equal(fields['editor-form-title'], 'Soạn Bài học & Lộ trình mới');
    for (const field of ['lesson-id', 'lesson-title', 'lesson-summary', 'lesson-content-html', 'lesson-quiz-builder']) {
        assert.equal(fields[field], '', field);
    }
    assert.equal(fields['lesson-grade'], '8');
    assert.equal(fields['lesson-order'], '7');
    assert.match(message, /chưa lưu/);
}

function runInteractiveEditor() {
    const editorScript = fs.readFileSync(path.join(__dirname, '../Scripts/lesson-interactive-editor.js'), 'utf8');
    const fields = {};
    let checkpoints;
    let request;
    const $ = selector => fields[selector] ||= {
        value: '',
        0: { files: [] },
        on() {},
        prop(key, value) { this[key] = value; return this; },
        empty() { return this; },
        text(value) { this.value = value; return this; },
        val(value) {
            if (value === undefined) return this.value;
            if (selector === '#lesson-interactive-file' && value === '') this[0].files = [];
            this.value = value;
            return this;
        }
    };
    $.post = (_, data) => {
        request = data;
        return { done(callback) { checkpoints = callback; return this; }, fail() { return this; } };
    };
    class CaptureForm {
        constructor() { this.fields = new Map(); }
        append(key, value, name) { this.fields.set(key, { value, name }); }
    }
    const createEditor = vm.runInNewContext(editorScript + '\ncreateLessonInteractiveEditor', { Blob, FormData: CaptureForm });
    const editor = createEditor($, '/checkpoints', () => 'token', 3 * 1024 * 1024);
    editor.setLesson(0, true);
    assert.deepEqual({ ...request }, { lessonId: 0, __RequestVerificationToken: 'token' });
    checkpoints({ Version: 2, Checkpoints: [{ Key: 'q1', Prompt: '<b>Câu hỏi</b>', AnswerJson: '42' }] });
    const manifest = fields['#lesson-interactive-checkpoints'];
    assert.match(view, /id="lesson-interactive-keys"[^>]*readonly/);
    assert.equal(fields['#lesson-interactive-keys'].val(), 'q1');
    assert.deepEqual(JSON.parse(manifest.val()), [{ id: 'q1', prompt: '<b>Câu hỏi</b>', answer: 42 }]);
    assert.equal(editor.buildSubmission({}).data.fields.has('InteractiveCheckpointsJson'), false);
    manifest.val('[{"id":"renamed","prompt":"Câu hỏi","answer":43}]');
    assert.throws(() => editor.buildSubmission({}), /tải lại tệp HTML/);
    manifest.val('[{"id":"q1","prompt":"Câu hỏi","answer":43}]');
    assert.equal(editor.buildSubmission({}).data.fields.get('InteractiveVersion').value, 2);
    assert.deepEqual(JSON.parse(editor.buildSubmission({}).data.fields.get('InteractiveCheckpointsJson').value),
        [{ id: 'q1', prompt: 'Câu hỏi', answer: 43 }]);

    editor.setLesson(0, true);
    checkpoints({ Version: 2, Checkpoints: [
        { Key: 'q1', Prompt: 'First', AnswerJson: '1' },
        { Key: 'q2', Prompt: 'Second', AnswerJson: '2' }
    ] });
    const reversed = JSON.parse(manifest.val()).reverse();
    reversed[0].answer = 20;
    manifest.val(JSON.stringify(reversed));
    assert.deepEqual(JSON.parse(editor.buildSubmission({}).data.fields.get('InteractiveCheckpointsJson').value),
        [{ id: 'q2', prompt: 'Second', answer: 20 }, { id: 'q1', prompt: 'First', answer: 1 }]);
    manifest.val(JSON.stringify([reversed[0], reversed[0]]));
    assert.throws(() => editor.buildSubmission({}), /tải lại tệp HTML/);
    manifest.val(JSON.stringify([reversed[0], { prompt: 'Missing ID', answer: 1 }]));
    assert.throws(() => editor.buildSubmission({}), /tải lại tệp HTML/);

    const paste = fields['#lesson-interactive-paste'];
    paste.val('ế'.repeat(1024 * 1024 + 1));
    assert.throws(() => editor.buildSubmission({}), /3 MB/);
    paste.val('<html>Chào</html>');
    const upload = editor.buildSubmission({ __RequestVerificationToken: 'token' });
    assert.equal(upload.contentType, false);
    assert.equal(upload.data.fields.get('interactiveFile').name, 'bai-hoc.html');
    assert.equal(upload.data.fields.get('interactiveFile').value.size, Buffer.byteLength(paste.val(), 'utf8'));
    assert.equal(upload.data.fields.has('InteractiveCheckpointsJson'), false);

    editor.setLesson(1, true);
    editor.setLesson(null, false);
    checkpoints({ Version: 3, Checkpoints: [] });
    assert.equal(manifest.val(), '', 'a late response must not overwrite a newer draft');
}

run().then(() => {
    console.log('PASS lesson management: row actions preserve other drafts; deleting the edited lesson updates the count and clears the editor');
    runInteractiveEditor();
    console.log('PASS interactive editor: UTF-8 limit, checkpoint version, upload/paste payload, and stale response');
})
    .catch(error => { console.error(error); process.exitCode = 1; });
