/* Uses production class/year/subject handlers and the rail controller in jsdom. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const read = name => fs.readFileSync(path.join(__dirname, '..', name), 'utf8');
const view = read('Views/TeacherDashboard/Index.cshtml');
const railScript = read('Scripts/teacher-class-rail.js');
const jquery = read('Scripts/requiredJS/jquery-3.7.1.min.js');
const classes = Array.from({ length: 20 }, (_, i) => ({ id: String(i + 1), grade: 6 + Math.floor(i / 5), name: (6 + Math.floor(i / 5)) + String.fromCharCode(65 + i % 5), subject: i === 1 ? 12 : 11, year: '2026-2027' }));
const oldClass = { id: '21', grade: 9, name: '9Z', year: '2025-2026', subject: 11 };
const accountOnly = { id: '22', grade: 9, name: '9X', year: '2026-2027', subject: 99 };
function options(rows) { return '<option value="">Chọn lớp</option>' + rows.map(c => `<option value="${c.id}" data-grade="${c.grade}" data-class-name="${c.name}" data-student-count="35" data-subject-ids="${c.subject}" data-school-year="${c.year}">${c.name}</option>`).join(''); }
function snippet(start, end) {
    const from = view.indexOf(start);
    const to = view.indexOf(end, from);
    assert.ok(from >= 0 && to > from, 'Production handler found: ' + start);
    return view.slice(from, to);
}
async function fixture(style = 'midnight') {
    const dom = new JSDOM(`<body class="workspace-refined ${style === 'midnight' ? 'workspace-midnight' : ''}">
        <select id="dashboard-school-year-filter"><option selected>2026-2027</option><option>2025-2026</option><option>2024-2025</option></select>
        <select id="exam-filter-class">${options([...classes, oldClass])}</select>
        <select id="practice-filter-class">${options(classes.slice(5))}</select>
        <select id="account-filter-class">${options([...classes, oldClass, accountOnly])}</select>
        <select id="exam-filter-exam"></select><select id="practice-filter-topic"></select>
        <aside id="teacher-class-rail" hidden><input id="teacher-class-filter"><div id="teacher-class-list" tabindex="0"></div><p id="teacher-class-empty" hidden></p><span id="teacher-class-count"></span></aside>
        <div id="teacher-selected-class" hidden><h2 id="teacher-selected-class-name"></h2><p id="teacher-selected-class-context"></p><output id="teacher-submission-label"></output><progress id="teacher-submission-progress" hidden></progress></div>
        </body>`, { url: 'https://example.test/TeacherDashboard', runScripts: 'outside-only', pretendToBeVisual: true });
    const w = dom.window;
    w.eval(jquery);
    const $ = w.jQuery;
    w.allExamOptions = [{ id: '0', grade: '6', subjectId: '11', text: 'Đề hợp lệ' }, { id: '2', grade: '6', subjectId: '12', text: 'Môn phụ' }, { id: '3', grade: '7', subjectId: '11', text: 'Đề khối 7' }];
    w.allTopicOptions = [{ id: '0', grade: '7', subjectId: '11', text: 'Thực hành hợp lệ' }, { id: '2', grade: '7', subjectId: '99', text: 'Không được phép' }];
    w.resetExamRosterPrompt = w.resetPracticeRosterPrompt = () => {};
    w.eval(snippet("$('#exam-filter-class').on('change'", "$('#exam-filter-exam').on('change'"));
    w.eval(snippet("$('#practice-filter-class').on('change'", "$('#practice-filter-topic').on('change'"));
    w.eval(snippet('function filterDashboardClassesByYear()', "$('#dashboard-school-year-filter').on('change'"));
    w.eval(snippet('function notifyDeskRoster(', 'function bindRosterStatusBadges('));
    $('#dashboard-school-year-filter').on('change', w.filterDashboardClassesByYear);
    w.filterDashboardClassesByYear();
    w.eval(railScript);
    await new Promise(resolve => w.setTimeout(resolve, 30));
    return { dom, w, $, doc: w.document, cards: () => [...w.document.querySelectorAll('.teacher-class-card')], async tab(hash) { w.history.replaceState(null, '', hash); $(w).trigger('hashchange'); } };
}

(async function () {
    const f = await fixture();
    const { w, $, doc } = f;
    const filter = doc.getElementById('teacher-class-filter');
    const name = () => doc.getElementById('teacher-selected-class-name').textContent;
    const visible = () => f.cards().filter(card => !card.hidden);
    assert.equal(f.cards().length, 20);
    assert.equal(doc.querySelectorAll('.teacher-class-group').length, 4);
    assert.equal(doc.querySelector('[role="combobox"]'), null);
    assert.equal(name(), 'Lớp 6A');
    assert.equal($('#exam-filter-class').val(), '1');
    assert.deepEqual([...doc.getElementById('exam-filter-exam').options].map(o => o.value), ['', '0'], 'Subject/grade filtering is reused');
    function search(value) { filter.value = value; filter.dispatchEvent(new w.Event('input')); }
    search('KHỐI 8');
    assert.equal(visible().length, 5);
    assert.equal(doc.querySelectorAll('.teacher-class-group:not([hidden])').length, 1);
    search('lớp 9e');
    assert.equal(visible().length, 1);
    search('unknown');
    assert.equal(doc.getElementById('teacher-class-empty').hidden, false);
    filter.dispatchEvent(new w.KeyboardEvent('keydown', { key: 'Escape' }));
    assert.equal(visible().length, 20);
    const second = f.cards()[1];
    second.focus();
    second.click();
    assert.equal(name(), 'Lớp 6B');
    assert.equal(doc.activeElement.dataset.classId, '2', 'Focus survives rerender');
    assert.equal(doc.querySelectorAll('[aria-pressed="true"]').length, 1);
    assert.deepEqual([...doc.getElementById('exam-filter-exam').options].map(o => o.value), ['', '2']);
    f.cards()[0].click();
    $('#exam-filter-exam').val('0').trigger('change');
    w.notifyDeskRoster('exams', 'ready', [{ StatusCode: 'Completed' }, { StatusCode: 'Doing' }, { StatusCode: 'Completed' }]);
    assert.equal(doc.getElementById('teacher-submission-label').textContent, '2 / 3 đã nộp bài');
    assert.equal(doc.getElementById('teacher-submission-progress').value, 2);
    assert.equal(doc.getElementById('teacher-submission-progress').max, 3);
    assert.doesNotMatch(doc.getElementById('teacher-selected-class').textContent, /35/);
    let repeatedExamChanges = 0;
    $('#exam-filter-class').on('change.reselect-test', () => repeatedExamChanges++);
    f.cards()[0].click();
    assert.equal(repeatedExamChanges, 0, 'Clicking the active class does not reset the exam roster');
    assert.equal($('#exam-filter-exam').val(), '0', 'Selected exam survives clicking the active class');
    assert.equal(doc.getElementById('teacher-submission-label').textContent, '2 / 3 đã nộp bài');
    w.notifyDeskRoster('exams', 'loading');
    assert.equal(doc.getElementById('teacher-submission-progress').hidden, true);
    w.notifyDeskRoster('exams', 'error');
    assert.equal(doc.getElementById('teacher-submission-label').textContent, 'Không tải được tiến độ');
    search('9E');
    assert.equal(name(), 'Lớp 6A', 'Searching does not change selected context');
    search('');
    await f.tab('#practices');
    assert.equal(f.cards().length, 15, 'Practice-only class scope retained');
    assert.equal(name(), 'Lớp 7A', 'Unavailable class is not carried across scopes');
    assert.deepEqual([...doc.getElementById('practice-filter-topic').options].map(o => o.value), ['', '0']);
    $('#practice-filter-topic').val('0').trigger('change');
    w.notifyDeskRoster('practices', 'ready', ['Submitted', 'Reviewed', 'Graded', 'Open', 'Locked', 'NotStarted'].map(StatusCode => ({ StatusCode })));
    assert.equal(doc.getElementById('teacher-submission-label').textContent, '3 / 6 đã nộp bài');
    let repeatedPracticeChanges = 0;
    $('#practice-filter-class').on('change.reselect-test', () => repeatedPracticeChanges++);
    f.cards().find(card => card.getAttribute('aria-pressed') === 'true').click();
    assert.equal(repeatedPracticeChanges, 0, 'Clicking the active class does not reset the practice roster');
    assert.equal($('#practice-filter-topic').val(), '0', 'Selected practice survives clicking the active class');
    assert.equal(doc.getElementById('teacher-submission-label').textContent, '3 / 6 đã nộp bài');
    await f.tab('#student-accounts');
    assert.equal(f.cards().length, 21, 'Account scope can contain additional assigned classes');
    assert.equal(doc.getElementById('teacher-submission-progress').hidden, true);
    assert.equal(name(), 'Lớp 7A');
    const onlyAccount = f.cards().find(card => card.dataset.classId === '22');
    onlyAccount.click();
    await f.tab('#exams');
    assert.equal(name(), 'Lớp 6A', 'Account-only class cannot leak into assessment scope');
    $('#dashboard-school-year-filter').val('2025-2026').trigger('change');
    assert.equal(f.cards().length, 1);
    assert.equal(name(), 'Lớp 9Z');
    $('#dashboard-school-year-filter').val('2024-2025').trigger('change');
    assert.equal(f.cards().length, 0);
    assert.equal(doc.getElementById('teacher-class-empty').hidden, false);
    assert.equal($('#exam-filter-class').val(), '');
    $('#dashboard-school-year-filter').val('2026-2027').trigger('change');
    assert.equal(f.cards().length, 20);
    await f.tab('#unknown');
    assert.equal(f.cards().length, 20);
    f.dom.window.close();
    const classic = await fixture('classic');
    assert.equal(classic.cards().length, 0);
    assert.equal(classic.doc.getElementById('teacher-class-rail').hidden, true);
    assert.equal(classic.doc.body.classList.contains('teacher-midnight-ready'), false);
    classic.dom.window.close();
    console.log('PASS class rail: 20 cards/4 grades, filtering, focus, progress, year changes, per-tab class/subject permissions, empty and classic fallback');
})().catch(error => { console.error(error); process.exitCode = 1; });
