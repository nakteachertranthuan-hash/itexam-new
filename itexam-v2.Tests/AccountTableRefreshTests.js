/* Runs the production account-table refresh logic from both AdminManage and TeacherDashboard views without a browser, server or DB. */
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const teacherViewPath = path.join(__dirname, '../Views/TeacherDashboard/Index.cshtml');
const adminViewPath = path.join(__dirname, '../Views/AdminManage/Index.cshtml');

// 1. Verify UTF-8 BOM is preserved on both Vietnamese Razor views (required for IIS).
for (const filePath of [teacherViewPath, adminViewPath]) {
    const raw = fs.readFileSync(filePath);
    assert.equal(raw[0], 0xef, path.basename(filePath) + ' must keep UTF-8 BOM');
    assert.equal(raw[1], 0xbb, path.basename(filePath) + ' must keep UTF-8 BOM');
    assert.equal(raw[2], 0xbf, path.basename(filePath) + ' must keep UTF-8 BOM');
}

const teacherSource = fs.readFileSync(teacherViewPath, 'utf8');
const adminSource = fs.readFileSync(adminViewPath, 'utf8');
assert.match(adminSource, /srcScript: '@Url\.Content\("~\/Scripts\/admin-import-users\.js\?v=\d+"\)'/);

// 2. Verify refresh button markup in both views.
assert.match(teacherSource, /id="btn-reload-student-accounts"[\s\S]*?data-icon="bi:arrow-clockwise"[\s\S]*?Làm mới/);
assert.match(adminSource, /id="btn-refresh-users"[\s\S]*?data-icon="bi:arrow-clockwise"[\s\S]*?Làm mới/);

function createDeferred() {
    const callbacks = { done: [], fail: [], always: [] };
    return {
        done(fn) { callbacks.done.push(fn); return this; },
        fail(fn) { callbacks.fail.push(fn); return this; },
        always(fn) { callbacks.always.push(fn); return this; },
        resolve(res) {
            callbacks.done.forEach(fn => fn(res));
            callbacks.always.forEach(fn => fn());
        },
        reject() {
            callbacks.fail.forEach(fn => fn());
            callbacks.always.forEach(fn => fn());
        }
    };
}

function makeElement(id, initial) {
    const el = {
        id,
        value: (initial && initial.value) || '',
        disabled: Boolean(initial && initial.disabled),
        hidden: Boolean(initial && initial.hidden),
        textContent: '',
        htmlContent: '',
        children: [],
        handlers: {},
        rows: [],
        reloadTextEl: null,
        val(next) {
            if (arguments.length === 0) return this.value;
            this.value = String(next);
            return this;
        },
        prop(name, value) {
            if (arguments.length === 1) return this[name];
            this[name] = value;
            return this;
        },
        text(next) {
            if (arguments.length === 0) return this.textContent;
            this.textContent = String(next);
            return this;
        },
        html(next) {
            if (arguments.length === 0) return this.htmlContent;
            this.htmlContent = String(next);
            const rowMatches = this.htmlContent.match(/<tr><td>/g) || [];
            this.rows = rowMatches.map(() => ({ hidden: false }));
            return this;
        },
        empty() {
            this.children = [];
            this.htmlContent = '';
            this.textContent = '';
            return this;
        },
        append(child) {
            this.children.push(child);
            return this;
        },
        appendTo(parent) {
            parent.append(this);
            return this;
        },
        attr() { return this; },
        addClass() { return this; },
        toggleClass() { return this; },
        removeClass() { return this; },
        on(event, fn) {
            this.handlers[event] = fn;
            return this;
        },
        trigger(event) {
            if (this.handlers[event]) this.handlers[event].call(this);
            return this;
        },
        find(selector) {
            if (selector === '.btn-reload-text') return this.reloadTextEl;
            if (selector === 'tbody tr') {
                return {
                    map: fn => ({
                        get: () => this.rows.map((row, idx) => fn.call(row, idx))
                    })
                };
            }
            return makeElement(selector);
        }
    };
    el.reloadTextEl = {
        textContent: 'Làm mới',
        text(next) {
            if (arguments.length === 0) return this.textContent;
            this.textContent = String(next);
            return this;
        }
    };
    return el;
}

// 3. Test TeacherDashboard student account refresh logic.
(function testTeacherStudentAccountsRefresh() {
    const start = teacherSource.indexOf("const studentAccountsUrl =");
    const end = teacherSource.indexOf("$reissueClassCodes.on('click'", start);
    assert.ok(start >= 0 && end > start, 'TeacherDashboard student account block must be found');

    const snippet = teacherSource.slice(start, end)
        .replace(/'@Url\.Action\([^']+\)'/g, "'/TeacherDashboard/Action'")
        .replace(/'@itexam_v2\.Services\.Admin\.ActivationReissueService\.StudentActivationPassword'/g, "'123456@'")
        .replace(/'@itexam_v2\.Services\.Admin\.AdminUserImport\.DefaultPassword'/g, "'123456'");

    const elements = {
        '#student-account-roster': makeElement('#student-account-roster'),
        '#account-filter-search': makeElement('#account-filter-search', { disabled: true }),
        '#btn-reload-student-accounts': makeElement('#btn-reload-student-accounts', { disabled: true }),
        '#btn-reissue-class-codes': makeElement('#btn-reissue-class-codes', { disabled: true }),
        '#account-filter-class': makeElement('#account-filter-class', { value: '' }),
        '#student-account-no-results': makeElement('#student-account-no-results', { hidden: true })
    };

    const requests = [];
    const $ = function (selector) {
        if (typeof selector === 'string') {
            return elements[selector] || makeElement(selector);
        }
        return selector;
    };
    $.getJSON = function (url, params) {
        const deferred = createDeferred();
        requests.push({ url, params, deferred });
        return deferred;
    };

    const context = {
        $,
        ActivationCodes: { esc: s => String(s) },
        Date,
        setTimeout,
        clearTimeout
    };
    vm.createContext(context);
    vm.runInContext(snippet, context);

    // Selecting a class loads accounts and enables refresh button.
    elements['#account-filter-class'].val('101').trigger('change');
    assert.equal(requests.length, 1);
    assert.equal(requests[0].params.classId, '101');
    assert.ok(typeof requests[0].params._t === 'number');
    assert.equal(elements['#btn-reload-student-accounts'].disabled, true);
    assert.equal(elements['#btn-reload-student-accounts'].reloadTextEl.textContent, 'Đang tải...');

    requests[0].deferred.resolve({
        IsSuccess: true,
        Data: [
            { Id: 1, Username: 'hs01', FullName: 'Nguyễn Văn An', RequiresActivation: true },
            { Id: 2, Username: 'hs02', FullName: 'Trần Thị Bình', RequiresActivation: false }
        ]
    });
    assert.equal(elements['#btn-reload-student-accounts'].disabled, false);
    assert.equal(elements['#btn-reload-student-accounts'].reloadTextEl.textContent, 'Làm mới');
    assert.equal(elements['#account-filter-search'].disabled, false);
    assert.equal(elements['#btn-reissue-class-codes'].disabled, false);
    const roster = elements['#student-account-roster'];
    assert.match(roster.htmlContent, /btn-activate-student" data-student-id="1">Kích hoạt \(mật khẩu 123456@\)/);
    assert.doesNotMatch(roster.htmlContent, /btn-activate-student" data-student-id="2"/);

    // Clicking Refresh preserves the search filter and re-filters refreshed data.
    elements['#account-filter-search'].val('binh');
    elements['#btn-reload-student-accounts'].trigger('click');
    assert.equal(requests.length, 2);
    assert.equal(elements['#account-filter-search'].val(), 'binh');
    assert.equal(elements['#btn-reload-student-accounts'].disabled, true);
    assert.equal(elements['#btn-reload-student-accounts'].reloadTextEl.textContent, 'Đang tải...');

    // Race condition: trigger a 3rd refresh before the 2nd finishes; 2nd must be ignored.
    elements['#btn-reload-student-accounts'].trigger('click');
    assert.equal(requests.length, 3);
    requests[1].deferred.resolve({
        IsSuccess: true,
        Data: [{ Id: 1, Username: 'stale', FullName: 'Stale Row', RequiresActivation: false }]
    });
    assert.equal(elements['#btn-reload-student-accounts'].disabled, true, 'Stale response must not re-enable refresh button');

    requests[2].deferred.resolve({
        IsSuccess: true,
        Data: [
            { Id: 1, Username: 'hs01', FullName: 'Nguyễn Văn An', RequiresActivation: false },
            { Id: 2, Username: 'hs02', FullName: 'Trần Thị Bình', RequiresActivation: false }
        ]
    });
    assert.equal(elements['#btn-reload-student-accounts'].disabled, false);
    assert.equal(elements['#btn-reload-student-accounts'].reloadTextEl.textContent, 'Làm mới');
    assert.equal(elements['#btn-reissue-class-codes'].disabled, true, 'All accounts activated -> reissue disabled');
    assert.doesNotMatch(roster.htmlContent, /btn-activate-student/);
    assert.equal(elements['#student-account-roster'].rows[0].hidden, true, 'Preserved search hides non-matching row');
    assert.equal(elements['#student-account-roster'].rows[1].hidden, false, 'Preserved search keeps matching row');

    // Network failure restores refresh button so teacher can retry.
    elements['#btn-reload-student-accounts'].trigger('click');
    requests[3].deferred.reject();
    assert.equal(elements['#student-account-roster'].textContent, 'Không kết nối được máy chủ.');
    assert.equal(elements['#btn-reload-student-accounts'].disabled, false);
    assert.equal(elements['#btn-reload-student-accounts'].reloadTextEl.textContent, 'Làm mới');

    // Clearing class disables refresh button.
    elements['#account-filter-class'].val('').trigger('change');
    assert.equal(elements['#btn-reload-student-accounts'].disabled, true);
    assert.equal(elements['#student-account-roster'].textContent, 'Chọn lớp học để xem danh sách tài khoản học sinh.');
})();

// 4. Test AdminManage account table refresh logic.
(function testAdminManageUsersRefresh() {
    const start = adminSource.indexOf('let userRequestVersion = 0;');
    const end = adminSource.indexOf("$('#usr-role').on('change'", start);
    assert.ok(start >= 0 && end > start, 'AdminManage loadUsers block must be found');
    assert.match(adminSource, /\$\('#btn-reload-users, #btn-refresh-users'\)\.on\('click', loadUsers\);/);

    const snippet = adminSource.slice(start, end)
        .replace(/'@Url\.Action\([^']+\)'/g, "'/AdminManage/Action'");

    const elements = {
        '#btn-refresh-users': makeElement('#btn-refresh-users'),
        '#btn-reload-users': makeElement('#btn-reload-users'),
        '#filter-user-role': makeElement('#filter-user-role', { value: '2' }),
        '#filter-user-class': makeElement('#filter-user-class', { value: '5' }),
        '#filter-user-keyword': makeElement('#filter-user-keyword', { value: 'an' }),
        '#tbody-users': makeElement('#tbody-users')
    };

    const requests = [];
    const $ = function (selector) {
        if (typeof selector === 'string') {
            if (selector.startsWith('<')) return makeElement(selector);
            return elements[selector] || makeElement(selector);
        }
        return selector;
    };
    $.getJSON = function (url, params) {
        const deferred = createDeferred();
        requests.push({ url, params, deferred });
        return deferred;
    };

    const context = {
        $,
        getSchoolId: () => '1',
        getToken: () => 'tok',
        lastLoadedUsers: [],
        roleAdmin: 0,
        roleTeacher: 1,
        roleStudent: 2,
        canReissue: true,
        reissueUrl: '/reissue',
        activateStudentUrl: '/activate',
        studentActivationPassword: '123456@',
        ActivationCodes: {
            esc: s => String(s),
            reissue: () => {},
            activateStudent(url, token, student, password, button, refresh) {
                assert.equal(url, '/activate');
                assert.equal(token, 'tok');
                assert.equal(student.Id, 11);
                assert.equal(password, '123456@');
                assert.equal(button.text(), 'Kích hoạt (mật khẩu 123456@)');
                refresh();
            }
        },
        Swal: { fire: () => ({ then: () => {} }) },
        bootstrap: { Modal: { getOrCreateInstance: () => ({ show: () => {} }) } },
        document: { getElementById: () => ({}) },
        deleteOrLock: () => {},
        Date
    };
    vm.createContext(context);
    vm.runInContext(snippet, context);

    // Calling loadUsers() disables buttons and sends current filters + cache buster.
    context.loadUsers();
    assert.equal(requests.length, 1);
    assert.equal(requests[0].params.Role, '2');
    assert.equal(requests[0].params.ClassId, '5');
    assert.equal(requests[0].params.Keyword, 'an');
    assert.ok(typeof requests[0].params._t === 'number');
    assert.equal(elements['#btn-refresh-users'].disabled, true);
    assert.equal(elements['#btn-refresh-users'].reloadTextEl.textContent, 'Đang tải...');
    assert.equal(elements['#btn-reload-users'].disabled, true);

    // Trigger a second refresh before the first resolves; stale first response is ignored.
    context.loadUsers();
    assert.equal(requests.length, 2);
    requests[0].deferred.resolve({
        IsSuccess: true,
        Data: [{ Id: 99, Username: 'stale', FullName: 'Stale', Role: 2, IsActive: true }]
    });
    assert.equal(context.lastLoadedUsers.length, 0, 'Stale admin response must be ignored');
    assert.equal(elements['#btn-refresh-users'].disabled, true);

    requests[1].deferred.resolve({
        IsSuccess: true,
        Data: [
            { Id: 10, Username: 'gv01', FullName: 'Cô Lan', Role: 1, SubjectName: 'Tin học', IsActive: true, IsPendingActivation: false },
            { Id: 11, Username: 'hs01', FullName: 'Em An', Role: 2, ClassName: '9A1', IsActive: true, IsPendingActivation: true }
        ]
    });
    assert.equal(context.lastLoadedUsers.length, 2);
    assert.equal(elements['#tbody-users'].children.length, 2);
    assert.equal(elements['#btn-refresh-users'].disabled, false);
    assert.equal(elements['#btn-refresh-users'].reloadTextEl.textContent, 'Làm mới');
    assert.equal(elements['#btn-reload-users'].disabled, false);

    const renderedUsers = context.lastLoadedUsers;
    const [teacherRow, studentRow] = elements['#tbody-users'].children;

    // Network failure shows error row and re-enables buttons.
    context.loadUsers();
    requests[2].deferred.reject();
    assert.equal(context.lastLoadedUsers.length, 0);
    assert.equal(elements['#tbody-users'].children.length, 1);
    assert.equal(elements['#btn-refresh-users'].disabled, false);
    assert.equal(elements['#btn-refresh-users'].reloadTextEl.textContent, 'Làm mới');
    assert.equal(elements['#btn-reload-users'].disabled, false);

    const findActivate = row => row.children.at(-1).children.find(button => button.text() === 'Kích hoạt (mật khẩu 123456@)');
    assert.equal(findActivate(teacherRow), undefined);
    findActivate(studentRow).trigger('click');
    assert.equal(requests.length, 4, 'Successful activation refreshes the admin roster');
    requests[3].deferred.resolve({
        IsSuccess: true,
        Data: [{ ...renderedUsers[1], IsPendingActivation: false }]
    });
    assert.equal(findActivate(elements['#tbody-users'].children[0]), undefined);
})();

(function verifyImportRestoresOnlyWhileTheServerRecognizesTheJob() {
    const source = fs.readFileSync(path.join(__dirname, '../Scripts/admin-import-users.js'), 'utf8');
    const storageKey = 'itexam.adminImportJob';
    const job = 'job-test';
    const storage = new Map([[storageKey, job]]);
    const summary = '#import-users-summary';
    const progress = { IsSuccess: true, Data: { Processed: 2, Total: 10, Created: 1, Errors: 1 } };
    const finished = { IsSuccess: true, Data: { Result: {
        IsSuccess: true, Message: 'Đã tạo 9 tài khoản', Data: {
            Rows: [], CreatedRows: 9, ErrorRows: 1, ActivationCodesXlsxBase64: 'codes'
        }
    } } };

    function load(restoreOnly = true) {
        const handlers = {};
        const requests = [];
        const posts = [];
        const timers = [];
        let confirmClose;
        const modal = { dataset: { restoreOnly: String(restoreOnly), importUiVersion: "3", importMode: "legacy-v2" } };
        const progressSelector = '#import-users-progress';
        const elements = { [summary]: makeElement(summary), [progressSelector]: makeElement(progressSelector, { hidden: true }) };
        elements[progressSelector].removeClass = () => { elements[progressSelector].hidden = false; };
        elements[progressSelector].addClass = () => { elements[progressSelector].hidden = true; };
        const bar = { removeAttribute() {} };
        const file = {};
        let visible = false;
        const document = {
            getElementById(id) {
                if (id === 'importUsersModal') return modal;
                if (id === 'import-users-file') return { files: [file] };
                return bar;
            }
        };
        function jQuery(selector) {
            if (selector === document) return {
                on(event, target, fn) { handlers[event + target] = fn; return this; }
            };
            if (!elements[selector]) elements[selector] = makeElement(selector);
            if (selector === '#global-school-year') elements[selector].value = '2026-2027';
            elements[selector].data = key => key === 'import-storage-key' ? storageKey : key === 'import-ui-version' ? '3' : '/progress';
            elements[selector].removeAttr = () => elements[selector];
            return elements[selector];
        }
        const window = { sessionStorage: {
            getItem: key => storage.get(key),
            setItem: (key, id) => storage.set(key, id),
            removeItem: key => storage.delete(key)
        } };
        vm.runInNewContext(source, {
            window, document, jQuery,
            CustomFetch: function () {
                this.get = (url, options) => requests.push({ url, options });
                this.post = (url, body, options) => {
                    options.beforeSend();
                    posts.push(options);
                };
            },
            bootstrap: { Modal: { getOrCreateInstance: () => ({
                show() { visible = true; },
                hide() {
                    let prevented = false;
                    handlers['hide.bs.modal#importUsersModal']({ preventDefault() { prevented = true; } });
                    if (prevented) return;
                    visible = false;
                    handlers['hidden.bs.modal#importUsersModal']();
                }
            }) } },
            Swal: { fire: () => ({ then: fn => { confirmClose = fn; } }) },
            setTimeout: fn => { timers.push(fn); return fn; },
            clearTimeout: id => timers.splice(timers.indexOf(id), 1),
            FormData: function () { this.append = () => {}; },
            AbortController
        });
        return {
            requests, timers, summary: elements[summary], visible: () => visible,
            posts, elements,
            preview: () => handlers['click#btn-import-preview'](),
            execute: () => handlers['click#btn-import-execute'](),
            dismiss: () => {
                let prevented = false;
                handlers['hide.bs.modal#importUsersModal']({ preventDefault() { prevented = true; } });
                return prevented;
            },
            close: () => handlers['click#importUsersModal [data-import-close]'](),
            respond: isConfirmed => confirmClose({ isConfirmed })
        };
    }

    const running = load();
    assert.equal(running.visible(), false, 'Do not show the modal before the server recognizes the job');
    assert.equal(running.requests[0].url, '/progress?id=' + job);
    running.requests[0].options.success(progress);
    running.requests[0].options.complete();
    assert.equal(running.visible(), true);
    assert.match(running.summary.textContent, /2\/10/);
    assert.equal(running.dismiss(), true);
    running.close();
    assert.equal(running.visible(), false);
    assert.equal(storage.get(storageKey), job, 'Closing a running import keeps it recoverable');
    running.timers[0]();
    assert.equal(running.requests.length, 2);

    const reloaded = load();
    reloaded.requests[0].options.success(finished);
    assert.equal(reloaded.visible(), true);
    assert.equal(reloaded.summary.textContent, 'Đã tạo 9 tài khoản');
    assert.equal(storage.get(storageKey), job, 'Keep a result recoverable until it is closed');
    assert.equal(reloaded.dismiss(), true, 'Escape and the backdrop cannot dismiss a result');
    reloaded.close();
    reloaded.respond(false);
    assert.equal(reloaded.visible(), true);
    assert.equal(storage.get(storageKey), job);
    reloaded.close();
    reloaded.respond(true);
    assert.equal(reloaded.visible(), false);
    assert.equal(storage.has(storageKey), false);

    storage.set(storageKey, job);
    const expired = load();
    expired.requests[0].options.success({ IsSuccess: false, Message: 'Expired' });
    assert.equal(expired.visible(), false);
    assert.equal(storage.has(storageKey), false);

    const newImport = load(false);
    newImport.preview();
    newImport.posts[0].success({ IsSuccess: true, Data: { Rows: [], ValidRows: 10, TotalRows: 10 } });
    newImport.execute();
    newImport.respond(true);
    assert.equal(newImport.elements['#import-users-progress'].hidden, false, 'Show progress before the upload or any poll resolves');
    newImport.posts[1].success({ IsSuccess: true, Message: 'Đang chờ xử lý tệp.', Data: job });
    assert.equal(newImport.requests[0].url, '/progress?id=' + job, 'Treat the queued response as a job ID, not a completed result');
    assert.match(newImport.summary.textContent, /0\/10/);
    newImport.requests[0].options.success({ IsSuccess: true, Data: { Processed: 0, Total: 0, Created: 0, Errors: 0 } });
    newImport.requests[0].options.complete();
    assert.equal(newImport.elements['#import-users-progress'].hidden, false);
    assert.match(newImport.summary.textContent, /Đang kiểm tra lại tệp.*0\/10/);
    newImport.timers.shift()();
    const stalled = newImport.requests[1].options;
    newImport.timers[0]();
    assert.equal(stalled.signal.aborted, true);
    stalled.error(null, 'NETWORK_ERROR');
    stalled.complete();
    assert.match(newImport.summary.textContent, /Quá thời gian chờ phản hồi tiến độ.*Đang kết nối lại/);
    newImport.timers.shift()();
    const loggedOut = newImport.requests[2].options;
    loggedOut.success('<html>Login</html>', 'OK', { redirected: true, status: 200 });
    loggedOut.complete();
    assert.match(newImport.summary.textContent, /Phiên đăng nhập đã hết hạn/);
    assert.equal(newImport.elements['#btn-import-preview, #import-users-file'].disabled, false);
    assert.equal(storage.get(storageKey), job, 'An interrupted poll does not discard the job ID');
})();

console.log('PASS account table refresh and import recovery: race guards, UTF-8 BOM, progress and result restore, and stale job cleanup');
console.log('PASS account table refresh: TeacherDashboard and AdminManage refresh buttons, loading states, race guards, and UTF-8 BOM');

(function testActivationConfirmation() {
    const button = makeElement('activate');
    const requests = [];
    const dialogs = [];
    let refreshCount = 0;
    const context = {
        window: {},
        jQuery: {
            post(url, params) {
                const deferred = createDeferred();
                requests.push({ url, params, deferred });
                return deferred;
            }
        },
        Swal: {
            fire(options) {
                const dialog = { options };
                dialogs.push(dialog);
                return { then: fn => { dialog.confirm = fn; } };
            }
        }
    };
    vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../Scripts/activation-codes.js'), 'utf8'), context);
    const activate = () => context.window.ActivationCodes.activateStudent('/activate', 'tok',
        { Id: 11, Username: 'hs01' }, '123456@', button, () => { refreshCount++; });

    activate();
    assert.match(dialogs[0].options.text, /hs01.*123456@/);
    dialogs[0].confirm({ isConfirmed: false });
    assert.equal(requests.length, 0);

    activate();
    dialogs[1].confirm({ isConfirmed: true });
    assert.equal(requests[0].url, '/activate');
    assert.equal(requests[0].params.studentId, 11);
    assert.equal(requests[0].params.__RequestVerificationToken, 'tok');
    assert.equal(button.disabled, true);
    requests[0].deferred.resolve({ IsSuccess: true, Message: 'Đã kích hoạt tài khoản học sinh.' });
    assert.equal(refreshCount, 1);
    assert.equal(button.disabled, false);
})();

console.log('PASS student activation: pending-row actions, confirmation gating, anti-forgery token, and roster refresh');
