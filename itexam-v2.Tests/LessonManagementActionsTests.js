const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const view = fs.readFileSync(path.join(__dirname, '../Views/Lesson/Manage.cshtml'), 'utf8');
const start = view.indexOf('function postLessonAction(');
const end = view.indexOf('filterPracticeTopicsByGrade();', start);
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
    let editingId = '2';
    let reset = 0;
    let count = 2;
    let submitted;
    let message;
    const remove = {
        is: () => false,
        prop() { return this; },
        data: () => 1,
        closest: () => ({ remove() { count--; } })
    };
    const $ = arg => {
        if (typeof arg !== 'string') return arg;
        if (arg === '#lesson-id') return { val: () => editingId };
        if (arg === '#btn-reset-lesson') return { trigger: () => { reset++; } };
        if (arg === '#managed-lesson-count') return { text: value => assert.equal(value, count) };
        if (arg === '.js-managed-lesson') return { length: count };
        return { on: (event, handler) => { handlers[event] = handler; } };
    };
    $.extend = Object.assign;
    $.post = (url, data) => {
        submitted = data;
        return { done(callback) { callback({ IsSuccess: true }); return this; }, fail() { return this; }, always(callback) { callback(); } };
    };
    vm.runInNewContext(view.slice(start, end), {
        $,
        getAntiForgeryToken: () => 'token',
        Swal: { fire: async input => { message = input.text; return { isConfirmed: true }; } }
    });

    handlers.change.call(choose);
    assert.equal(submitted.isLocked, true);
    assert.equal(badgeText, 'Đã khóa');
    assert.equal(options.find(option => option.defaultSelected).value, 'locked');
    assert.equal(reset, 0);

    handlers.click.call(remove);
    await Promise.resolve();
    assert.equal(count, 1);
    assert.equal(reset, 0);
    assert.doesNotMatch(message, /chưa lưu/);

    remove.data = () => 2;
    handlers.click.call(remove);
    await Promise.resolve();
    assert.equal(reset, 1);
    assert.match(message, /chưa lưu/);
}

run().then(() => console.log('PASS lesson management: row actions preserve drafts and warn before deleting the edited lesson'))
    .catch(error => { console.error(error); process.exitCode = 1; });
