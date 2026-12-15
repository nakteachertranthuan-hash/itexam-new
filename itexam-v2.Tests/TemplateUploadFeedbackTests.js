const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const limit = 20 * 1024 * 1024;

function submit(view, button, files, outcome) {
    const source = fs.readFileSync(view, 'utf8');
    const start = source.indexOf(`        $('${button}').on('click', function () {`);
    const end = source.indexOf('\n        });', start);
    assert.ok(start >= 0 && end > start, 'Save handler exists');
    const warnings = [];
    let requested = 0;
    let overlay = false;
    let progressText = '';
    let focused = false;
    let request;
    let click;
    let editorHidden = false;
    const saveButton = { disabled: false, focus() { focused = true; } };
    const dialog = source.match(/<div class="modal" id="(save(?:Topic|Question)ProgressModal)"[^>]*>/)[0];
    assert.match(dialog, /data-bs-backdrop="static"/);
    assert.match(dialog, /data-bs-keyboard="false"/);
    function $(selector) {
        return {
            on: (event, handler) => { click = handler; },
            val: () => selector === '#q-id' ? '2' : '',
            data: () => '',
            prop: (key, value) => {
                if (selector === saveButton && key === 'disabled') saveButton.disabled = value;
                return false;
            },
            text: text => { progressText = text; }
        };
    }
    $.ajax = function (options) {
        requested++;
        assert.equal(overlay, true, 'progress modal already blocks interaction');
        assert.equal(saveButton.disabled, true);
        const success = options.success ? [options.success] : [];
        const error = options.error ? [options.error] : [];
        request = { success, error };
        return {
            done(handler) { success.push(handler); return this; },
            fail(handler) { error.push(handler); return this; },
            always(handler) { success.push(handler); error.push(handler); return this; }
        };
    };

    const reportWarning = warning => {
            assert.equal(overlay, false, 'progress modal closes before showing the result');
            assert.equal(saveButton.disabled, false);
            warnings.push(warning.text);
    };
    vm.runInNewContext(source.slice(start, end + '\n        });'.length), {
        $, Swal: { fire: reportWarning },
        showQuestionEditorNotice: reportWarning,
        setQuestionEditorSaveState: (saving, reopen) => {
            assert.equal(overlay, false, 'question editor and progress modal do not overlap');
            editorHidden = saving || !reopen;
        },
        bootstrap: { Modal: { getOrCreateInstance: element => {
            assert.ok(dialog.includes('id="' + element.id + '"'));
            return {
                show() { assert.equal(overlay, false); overlay = true; },
                hide() { assert.equal(overlay, true); overlay = false; }
            };
        } } },
        document: { getElementById: id => ({ id, files: files[id] || [] }) },
        FormData: class { append() {} },
        EditorHelper: { getContent: () => '<p>Question</p>' },
        buildQuestionPayloads: () => ({ optionsJson: '{}', answerKeyJson: '{}' }),
        getInstructionsHtml: () => '<p>Instructions</p>',
        getAntiForgeryToken: () => 'token',
        resetTopicEditorToCreateMode() {},
        pickedExamQuestions: {},
        resetQuestionEditorToCreateMode() {},
        loadBankFromServer() {}
    });
    click.call(saveButton);
    if (outcome) {
        assert.equal(overlay, true, 'modal stays visible while the request is pending');
        click.call(saveButton);
        assert.equal(requested, 1, 're-entrant save does not start another request');
        const callbacks = outcome.error ? request.error : request.success;
        callbacks.forEach(callback => callback(outcome.error || outcome.response));
        assert.equal(overlay, false);
        assert.equal(saveButton.disabled, false);
        if (button !== '#btn-save-question' || outcome.error || !outcome.response.IsSuccess) {
            assert.equal(focused, true);
        }
        if (button === '#btn-save-question') {
            assert.equal(editorHidden, !outcome.error && outcome.response.IsSuccess);
        }
        click.call(saveButton);
        assert.equal(requested, 2, 'saving is available again after completion');
        assert.equal(overlay, true);
    } else {
        assert.equal(overlay, false);
        assert.equal(saveButton.disabled, false);
    }
    return { requested: requested > 0, warnings, progressText };
}

const exam = ['Views/TeacherExam/Index.cshtml', '#btn-save-question', 'practice-template-file'];
const practice = ['Views/Practice/Manage.cshtml', '#btn-save-topic', 'topic-template-file'];
const instructions = ['Views/Practice/Manage.cshtml', '#btn-save-topic', 'topic-instruction-file'];

for (const [view, button, input] of [exam, practice, instructions]) {
    const oversize = submit(view, button, { [input]: [{ size: limit + 1 }] });
    assert.equal(oversize.requested, false, input + ' must not send an oversized file');
    assert.match(oversize.warnings[0], /20 MB/);
    for (const status of [404, 413, 500]) {
        const rejected = submit(view, button, { [input]: [{ size: limit }] }, { error: { status } });
        assert.equal(rejected.requested, true, input + ' accepts exactly 20 MB');
        assert.match(rejected.warnings[0], status === 500 ? /Vui lòng thử lại/ : /20 MB/);
    }
    const networkFailure = submit(view, button, { [input]: [{ size: 1 }] }, { error: { status: 0 } });
    assert.match(networkFailure.warnings[0], /Vui lòng thử lại/);
    const invalid = submit(view, button, {}, { response: { IsSuccess: false, Message: 'Dữ liệu không hợp lệ' } });
    assert.equal(invalid.warnings[0], 'Dữ liệu không hợp lệ');
    const success = submit(view, button, { [input]: [{ name: 'file.docx', size: 1 }] },
        { response: { IsSuccess: true, Message: 'Đã lưu' } });
    assert.equal(success.warnings[0], 'Đã lưu');
    assert.match(success.progressText, input === 'topic-instruction-file' ? /chuyển tệp đề sang PDF/ : /tạo tệp mẫu trên Google Drive/);
}

const directPdf = submit(instructions[0], instructions[1], { [instructions[2]]: [{ name: 'De.PDF', size: 1 }] },
    { response: { IsSuccess: true, Message: 'Đã lưu' } });
assert.match(directPdf.progressText, /tải tệp đề PDF/);
assert.doesNotMatch(directPdf.progressText, /chuyển/);

console.log('PASS: Both editors warn before oversized uploads and on HTTP 404, 413 and 500.');
console.log('PASS: Progress blocks duplicate saves and releases on success, validation errors, HTTP errors, and network failures.');
