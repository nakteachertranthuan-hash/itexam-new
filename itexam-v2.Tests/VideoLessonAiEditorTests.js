const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');

const read = file => fs.readFileSync(path.join(__dirname, '..', file), 'utf8');
const view = read('Views/Lesson/Manage.cshtml');
const fields = view.match(/<div id="lesson-video-fields"[\s\S]*?<\/template>\s*<\/div>/);
assert.ok(fields, 'the authoring view contains the video fields and their row template');
const { window } = new JSDOM(`<select id="lesson-content-type">
    <option>RichText</option><option>InteractiveHtml</option><option>Video</option>
</select>${fields[0]}`, { runScripts: 'outside-only' });
window.eval(read('Scripts/requiredJS/jquery-3.7.1.js'));
window.eval(read('Scripts/lesson-interactive-editor.js'));
const $ = window.jQuery;
const editor = window.createLessonInteractiveEditor($, '/checkpoints', () => 'token', 0);
const $ai = $('#lesson-video-ai');
const $result = $('#lesson-video-ai-result');
const $fill = $('#lesson-video-ai-fill');
const $status = $('#lesson-video-status');
const rows = () => Array.from($('#lesson-video-questions > fieldset'));
const submission = (id = null) => editor.buildVideoSubmission({ Id: id }).data;
const questions = id => JSON.parse(submission(id).VideoQuestionsJson);
const importText = input => { $result.val(input); $fill[0].click(); };
const videoId = 'dQw4w9WgXcQ';

assert.equal($ai.prop('open'), false);
assert.equal($ai.find('textarea[readonly]').length, 1);
assert.match($ai.find('textarea[readonly]').val(), /"time":"01:30"[^\n]*"correct":0/);
assert.equal($ai.find('label[for="lesson-video-ai-result"]').text(), 'Dán kết quả AI');
editor.setLesson(null, false, true);
assert.equal($('#lesson-video-fields').prop('hidden'), false);
$('#lesson-youtube-url').val('https://youtu.be/' + videoId);
$('#lesson-video-add')[0].click();
const draft = rows()[0];
draft.querySelector('[data-prompt]').value = 'Câu hỏi nháp';

const first = { time: '01:05', prompt: 'Địa chỉ?', options: ['HTTPS', 'HTTP'], correct: 0 };
const second = { time: '62:30', prompt: '<b>Văn bản</b>', options: ['A', 'B', 'C', 'D'], correct: 3 };
for (const [badValue, message] of [
    ['', /dán kết quả AI/],
    ['[invalid]', /JSON hợp lệ/],
    ['{}', /1 đến 50/],
    ['[]', /1 đến 50/],
    [JSON.stringify(Array(51).fill(first)), /1 đến 50/],
    [JSON.stringify([first, null]), /Câu 2: .*đối tượng JSON/],
    [JSON.stringify([{ ...first, time: '1:05' }]), /mm:ss/],
    [JSON.stringify([{ ...first, time: '01:60' }]), /mm:ss/],
    [JSON.stringify([first, { ...second, time: '001:05' }]), /Câu 2: .*trùng/],
    [JSON.stringify([{ ...first, prompt: 'x'.repeat(501) }]), /500 ký tự/],
    [JSON.stringify([{ ...first, prompt: 'Dòng 1\nDòng 2' }]), /một dòng/],
    [JSON.stringify([{ ...first, options: ['A'] }]), /2 đến 4/],
    [JSON.stringify([{ ...first, options: ['A', ' '] }]), /200 ký tự/],
    [JSON.stringify([{ ...first, options: ['A', 'b'.repeat(201)] }]), /200 ký tự/],
    [JSON.stringify([{ ...first, options: ['Đúng', ' đúng '] }]), /lựa chọn phải khác nhau/],
    [JSON.stringify([{ ...first, correct: '0' }]), /chỉ số đáp án đúng/],
    [JSON.stringify([{ ...first, correct: 2 }]), /chỉ số đáp án đúng/]
]) {
    importText(badValue);
    assert.match($status.text(), message);
    assert.deepEqual(rows(), [draft], 'invalid imports leave existing question rows alone');
    assert.equal(draft.querySelector('[data-prompt]').value, 'Câu hỏi nháp');
}

importText(JSON.stringify([first]));
assert.deepEqual(questions(), [first], 'plain JSON replaces the draft');
importText('  ```json\n' + JSON.stringify([{ ...first, prompt: ' ' + first.prompt + ' ' }, second]) + '\n```  ');
assert.match($status.text(), /Đã điền 2 câu hỏi/);
assert.equal(submission().YouTubeUrl, 'https://youtu.be/' + videoId);
assert.deepEqual(questions(), [first, second], 'fenced JSON round-trips in the submission shape');
assert.equal(rows()[0].querySelectorAll('[data-option]')[2].value, '');
rows()[0].querySelector('[data-prompt]').value = 'Đã sửa';
rows()[1].querySelector('[data-remove]').click();
assert.deepEqual(questions(), [{ ...first, prompt: 'Đã sửa' }], 'imported rows stay editable and removable');

$ai.prop('open', true);
const load = $.Deferred();
$.post = () => load;
editor.setLesson(7, false, true);
assert.equal($ai.prop('open'), false);
assert.equal($result.val(), '');
assert.equal($fill.prop('disabled'), true, 'the pending load must not overwrite an import');
load.resolve({
    Version: 3,
    YouTubeVideoId: videoId,
    Checkpoints: [{ VideoTimeSeconds: 65, Prompt: first.prompt, VideoOptionsJson: JSON.stringify(first.options), AnswerJson: '0' }]
});
assert.equal($fill.prop('disabled'), false);
assert.deepEqual(questions(7), [first], 'existing questions still load into the shared template');
importText(JSON.stringify([second]));
assert.deepEqual(questions(7), [second]);
assert.equal(submission(7).InteractiveVersion, 3);
editor.setLesson(null, false);
assert.equal($('#lesson-video-fields').prop('hidden'), true);
assert.equal($result.val(), '');
assert.equal($status.text(), '');
assert.equal(rows().length, 0);
window.close();
console.log('Video lesson AI editor tests passed.');
