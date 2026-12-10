/* Real Tom Select + jQuery in a DOM. Run: npm install && npm run test:selects (this directory). */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { JSDOM } = require('jsdom');
const root = path.join(__dirname, '..');
const read = file => fs.readFileSync(path.join(root, file), 'utf8');
const tick = window => new Promise(resolve => window.setTimeout(resolve, 0));

async function run() {
    const dom = new JSDOM(`<!doctype html><form id="edit">
      <label for="school">Trường học</label>
      <select id="school" name="SchoolId" class="js-searchable-select" required>
        <option value="">-- Chọn trường --</option>
        <option value="0" data-grade="6" data-subject-ids="1,2">Nguyễn An Khương</option>
        <option value="2" selected>Đặng Văn Ngữ</option>
        <option value="3" hidden disabled>Trường năm cũ</option>
      </select>
      <select id="class" name="ClassId" class="js-searchable-select" disabled>
        <option value="">-- Vui lòng chọn trường trước --</option>
      </select>
      <select id="status"><option value="all">Tất cả</option><option value="done">Đã nộp</option></select>
      <select id="subject" name="SubjectId" class="js-searchable-select" required>
        <option value="101" selected data-primary="true">Tin học</option>
        <optgroup label="Môn bổ sung"><option value="102">Công nghệ</option><option value="103">Toán</option></optgroup>
      </select>
    </form>`, { runScripts: 'outside-only', pretendToBeVisual: true, url: 'https://itexam.test/' });
    const { window } = dom;
    const { document } = window;
    const errors = [];
    window.addEventListener('error', event => errors.push(event.error));
    window.matchMedia = () => ({ matches: false, addListener() {}, removeListener() {} });
    window.eval(read('Scripts/requiredJS/jquery-3.7.1.js'));
    window.eval(read('Scripts/requiredJS/tom-select.complete.min.js'));
    window.eval(read('Scripts/searchable-selects.js'));
    await tick(window);
    const $ = window.jQuery;
    const school = document.getElementById('school');
    const classes = document.getElementById('class');
    const tom = school.tomselect;
    assert.ok(tom);
    assert.equal(tom.dropdown.parentElement, document.body, 'menus escape auth/table clipping');
    assert.equal(document.getElementById('status').tomselect, undefined, 'short lists stay native');
    assert.equal(tom.getValue(), '2', 'initial/server-selected value survives');
    assert.equal(tom.control_input.getAttribute('aria-label'), 'Trường học');
    assert.equal(tom.control_input.getAttribute('aria-required'), 'true');
    assert.equal(document.querySelector('label').htmlFor, tom.control_input.id);
    assert.ok(tom.search('nguyen an').items.some(item => item.id === '0'), 'accent-insensitive Vietnamese search');
    assert.ok(tom.search('dang van').items.some(item => item.id === '2'), 'Vietnamese đ search');
    assert.equal(tom.options['3'], undefined, 'hidden school-year options are not searchable');
    assert.equal(classes.tomselect.isDisabled, true);
    assert.equal(school.checkValidity(), true);

    const subject = document.getElementById('subject');
    const subjectOrder = () => Array.from(subject.options, option => option.value);
    assert.deepEqual(subjectOrder(), ['101', '102', '103'], 'initialization preserves the primary-subject first slot');
    subject.tomselect.setValue('102');
    await tick(window);
    assert.deepEqual(subjectOrder(), ['101', '102', '103'], 'selecting a subject does not reorder native options');
    assert.equal(subject.querySelector('[value="102"]').parentElement.tagName, 'OPTGROUP', 'optgroup membership survives selection');
    assert.equal(new window.FormData(document.getElementById('edit')).get('SubjectId'), '102');
    let subjectChanges = 0;
    $(subject).on('change', () => subjectChanges++);
    // Existing lesson/question/practice reset buttons use this silent jQuery path.
    $(subject).prop('selectedIndex', 0).prop('disabled', false);
    assert.equal(subject.tomselect.getValue(), '101', 'resetting an enabled subject keeps the visible and saved values aligned');
    assert.equal(subject.value, '101');
    assert.equal(subjectChanges, 0, 'subject reset remains silent');
    await tick(window);

    // Enter immediately after the final keystroke must not confirm the previous query.
    tom.open();
    tom.control_input.value = 'nguyen an';
    tom.control_input.dispatchEvent(new window.Event('input', { bubbles: true }));
    tom.control_input.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', keyCode: 13, bubbles: true }));
    assert.equal(school.value, '0', 'immediate Enter selects the current search result');
    await tick(window);
    tom.open();
    tom.control_input.value = 'dang van';
    tom.control_input.dispatchEvent(new window.Event('input', { bubbles: true }));
    tom.control_input.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', keyCode: 13, bubbles: true }));
    assert.equal(school.value, '2', 'rapidly replacing a query cannot select a stale result');
    await tick(window);

    let nativeChanges = 0;
    let jqueryChanges = 0;
    school.addEventListener('change', () => nativeChanges++);
    $(school).on('change', () => jqueryChanges++);
    tom.setValue('0');
    await tick(window);
    assert.equal(school.value, '0');
    assert.equal($(school).find(':selected').data('grade'), 6, 'native option metadata retained');
    assert.equal($(school).find(':selected').attr('data-subject-ids'), '1,2');
    assert.equal(new window.FormData(document.getElementById('edit')).get('SchoolId'), '0');
    assert.equal(nativeChanges, 1, 'selection fires the existing handler once');
    assert.equal(jqueryChanges, 1);

    $(school).val('2');
    assert.equal(tom.getValue(), '2', 'silent jQuery edit-form assignments update visible item');
    assert.equal(nativeChanges, 1, 'silent assignments do not fire cascades');
    $(school).val('0').trigger('change');
    assert.equal(tom.getValue(), '0');
    assert.equal(jqueryChanges, 2);

    // A real cascade (the same .empty/.append/.prop pattern as TeacherDashboard).
    $(classes).empty().append('<option value="">-- Chọn lớp --</option>')
        .append($('<option>').val('11').text('6A1').attr('data-grade', '6'))
        .append($('<option>').val('12').text('6A2')).prop('disabled', false);
    await tick(window);
    assert.equal(classes.tomselect.isDisabled, false);
    assert.equal(classes.tomselect.options['11'].text, '6A1');
    classes.tomselect.setValue('11');
    assert.equal($(classes).find(':selected').data('grade'), 6);
    $(classes).empty().append('<option value="">Chọn trường trước</option>').prop('disabled', true);
    await tick(window);
    assert.equal(classes.tomselect.options['11'], undefined, 'removed AJAX options cannot be selected');
    assert.equal(classes.tomselect.isDisabled, true);

    const oldOption = school.querySelector('[value="3"]');
    oldOption.hidden = false;
    oldOption.disabled = false;
    await tick(window);
    assert.ok(tom.options['3'], 'year-filtered classes reappear when unhidden');
    oldOption.hidden = true;
    await tick(window);
    assert.equal(tom.options['3'], undefined);
    school.querySelector('[value="2"]').textContent = 'Trường mới';
    await tick(window);
    assert.equal(tom.options['2'].text, 'Trường mới', 'cached labels refreshed');

    // Registration repopulates with native DOM nodes, not jQuery.
    classes.innerHTML = '<option value="">Chọn lớp</option><option value="21" selected>7A1</option>';
    classes.disabled = false;
    await tick(window);
    assert.equal(classes.tomselect.getValue(), '21');
    assert.equal(classes.value, '21');

    tom.setValue('');
    await tick(window);
    assert.equal(school.checkValidity(), false, 'required validation still rejects empty values');
    assert.equal(tom.getValue(), '', 'empty/all option stays selectable');
    document.getElementById('edit').reset();
    await tick(window);
    await tick(window);
    assert.equal(tom.getValue(), '2', 'form reset restores the server default');

    tom.setTextboxValue('zzzzzz');
    tom.refreshOptions(false);
    assert.match(tom.dropdown_content.textContent, /Không tìm thấy kết quả/);
    assert.equal(tom.settings.create, false, 'search cannot add unauthorized values');
    const unsafeLabel = document.createElement('option');
    unsafeLabel.value = '99';
    unsafeLabel.textContent = '<img src=x onerror=alert(1)>';
    school.append(unsafeLabel);
    await tick(window);
    assert.equal(tom.getOption('99').querySelector('img'), null, 'option labels are escaped');

    const added = document.createElement('select');
    added.className = 'js-searchable-select';
    added.innerHTML = '<option value="7">Lớp động</option>';
    document.body.append(added);
    await tick(window);
    assert.ok(added.tomselect, 'AJAX/modal-inserted controls initialized');
    window.ItExamSearchableSelects.scan(document);
    assert.equal(document.querySelectorAll('.itexam-searchable-select').length, 4, 'initialization is idempotent');
    added.remove();
    await tick(window);
    assert.equal(added.tomselect, undefined, 'removed controls are cleaned up');

    const project = read('itexam-v2.csproj');
    const layout = read('Views/Shared/_Layout.cshtml');
    for (const asset of ['Scripts/searchable-selects.js', 'Scripts/requiredJS/tom-select.complete.min.js',
        'Content/searchable-selects.css', 'Content/requiredCSS/tom-select.bootstrap5.min.css']) {
        assert.ok(project.includes(asset.replaceAll('/', '\\')), asset + ' is published');
        assert.ok(layout.includes(asset), asset + ' is loaded');
    }
    assert.ok(layout.indexOf('tom-select.complete.min.js') < layout.indexOf('searchable-selects.js'));
    for (const file of ['Views/Account/CompleteProfile.cshtml',
        'Views/TeacherDashboard/Index.cshtml', 'Views/AdminManage/Index.cshtml',
        'Views/AdminManage/_SchoolYearRolloverTab.cshtml', 'Views/Lesson/Manage.cshtml',
        'Views/Practice/Manage.cshtml', 'Views/TeacherExam/Index.cshtml', 'Views/TeacherExam/_ImportQuestionsModal.cshtml']) {
        assert.ok(read(file).includes('js-searchable-select'), file + ' opts in');
        assert.equal(fs.readFileSync(path.join(root, file)).subarray(0, 3).toString('hex'), 'efbbbf', file + ' retains BOM');
    }
    const profile = read('Views/Account/CompleteProfile.cshtml');
    for (const id of ['cp-school', 'cp-class']) {
        assert.match(profile, new RegExp('<select id="' + id + '"[^>]*\\bjs-searchable-select\\b'));
    }
    const loginFile = 'Views/Account/Login.cshtml';
    assert.doesNotMatch(read(loginFile), /id="reg-(?:school|class)"/, 'class selection follows Google signup');
    assert.equal(fs.readFileSync(path.join(root, loginFile)).subarray(0, 3).toString('hex'), 'efbbbf', loginFile + ' retains BOM');

    const adminView = read('Views/AdminManage/Index.cshtml');
    const picker = adminView.slice(adminView.indexOf('    const currentSchoolYear ='), adminView.indexOf('    function getToken()'));
    for (const currentYear of ['2027-2028', '2028-2029', '2030-2031']) {
        const form = $(`<form>
            <select id="global-school-year"></select><select id="cls-year" name="SchoolYear"></select>
            <select id="rollover-target-year"></select><select id="rollover-history-year"></select>
        </form>`).appendTo(document.body);
        window.eval(picker.replace('@Html.Raw(Json.Encode((string)Model.CurrentSchoolYear))', JSON.stringify(currentYear)));
        const nextYear = currentYear.slice(5) + '-' + (Number(currentYear.slice(5)) + 1);
        assert.equal(form.find('#global-school-year').val(), currentYear, 'current year is selectable and selected by default');
        for (const year of ['2026-2027', currentYear, nextYear]) {
            form.find('#cls-year').val(year);
            assert.equal(new window.FormData(form[0]).get('SchoolYear'), year, 'class form submits year ' + year);
        }
        form.remove();
    }

    document.querySelectorAll('select.js-searchable-select').forEach(select => select.remove());
    await tick(window);
    assert.deepEqual(errors, [], 'no asynchronous DOM errors');
    dom.window.close();
    console.log('Searchable select DOM regressions passed.');
}
run().catch(error => { console.error(error); process.exit(1); });
