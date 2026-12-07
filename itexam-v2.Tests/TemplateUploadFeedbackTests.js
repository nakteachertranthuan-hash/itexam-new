const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const limit = 20 * 1024 * 1024;

function submit(view, button, files, xhr) {
    const source = fs.readFileSync(view, 'utf8');
    const start = source.indexOf(`        $('${button}').on('click', function () {`);
    const end = source.indexOf('\n        });', start);
    assert.ok(start >= 0 && end > start, 'Save handler exists');
    const warnings = [];
    let requested = false;
    let click;
    function $(selector) {
        return {
            on: (event, handler) => { click = handler; },
            val: () => selector === '#q-id' ? '2' : '',
            data: () => '',
            prop: () => false
        };
    }
    $.ajax = function (options) {
        requested = true;
        if (options.error && xhr) options.error(xhr);
        return {
            done() { return this; },
            fail(handler) { if (xhr) handler(xhr); return this; },
            always() { return this; }
        };
    };

    vm.runInNewContext(source.slice(start, end + '\n        });'.length), {
        $, Swal: { fire: warning => warnings.push(warning.text) },
        document: { getElementById: id => ({ files: files[id] || [] }) },
        FormData: class { append() {} },
        EditorHelper: { getContent: () => '<p>Question</p>' },
        buildQuestionPayloads: () => ({ optionsJson: '{}', answerKeyJson: '{}' }),
        getInstructionsHtml: () => '<p>Instructions</p>',
        getAntiForgeryToken: () => 'token'
    });
    click();
    return { requested, warnings };
}

const exam = ['Views/TeacherExam/Index.cshtml', '#btn-save-question', 'practice-template-file'];
const practice = ['Views/Practice/Manage.cshtml', '#btn-save-topic', 'topic-template-file'];
const instructions = ['Views/Practice/Manage.cshtml', '#btn-save-topic', 'topic-instruction-file'];

for (const [view, button, input] of [exam, practice, instructions]) {
    const oversize = submit(view, button, { [input]: [{ size: limit + 1 }] });
    assert.equal(oversize.requested, false, input + ' must not send an oversized file');
    assert.match(oversize.warnings[0], /20 MB/);
    for (const status of [404, 413, 500]) {
        const rejected = submit(view, button, { [input]: [{ size: limit }] }, { status });
        assert.equal(rejected.requested, true, input + ' accepts exactly 20 MB');
        assert.match(rejected.warnings[0], status === 500 ? /Vui lòng thử lại/ : /20 MB/);
    }
}

console.log('PASS: Both editors warn before oversized uploads and on HTTP 404, 413 and 500.');
