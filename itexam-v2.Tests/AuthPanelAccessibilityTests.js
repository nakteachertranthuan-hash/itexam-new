// Regression: the off-screen form must not remain reachable by keyboard or AT.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const source = fs.readFileSync(path.join(__dirname, '../Views/Account/Login.cshtml'), 'utf8');
const start = source.indexOf('    function adjustWrapperHeight(');
const end = source.indexOf('    function loadClassesBySchool(', start);
assert.ok(start >= 0 && end > start, 'Auth panel switching functions exist');

function element(height) {
    return { inert: false, style: {}, attributes: {}, scrollHeight: height,
        setAttribute(name, value) { this.attributes[name] = value; } };
}
const events = {};
const context = {
    window: { addEventListener(name, callback) { events[name] = callback; } },
    loginForm: element(400), registerForm: element(780),
    btnLogin: element(), btnRegister: element(), btnBg: element(), formWrapper: element()
};
vm.createContext(context);
vm.runInContext(source.slice(start, end), context);

// Registration can be selected by the server after a validation failure, not
// just by a click. Verify both entry paths by starting each panel first.
for (const first of ['showLogin', 'showRegister']) {
    context[first]();
    context.showRegister();
    assert.equal(context.loginForm.inert, true, 'Hidden sign-in fields leave the focus/accessibility tree');
    assert.equal(context.registerForm.inert, false, 'Registration fields become interactive');
    assert.equal(context.btnRegister.attributes['aria-pressed'], 'true');
    assert.equal(context.btnLogin.attributes['aria-pressed'], 'false');
    assert.equal(context.formWrapper.style.height, '796px', 'Tall registration is not clipped');

    context.showLogin();
    assert.equal(context.registerForm.inert, true, 'Hidden registration leaves the focus/accessibility tree');
    assert.equal(context.loginForm.inert, false, 'Sign-in becomes interactive again');
    assert.equal(context.btnLogin.attributes['aria-pressed'], 'true');
    assert.equal(context.btnRegister.attributes['aria-pressed'], 'false');
    assert.equal(context.formWrapper.style.height, '416px');
}

// Keep the selected form, including a server-selected registration panel,
// fully within the card after labels wrap at a narrower viewport.
context.showRegister();
context.registerForm.scrollHeight = 861;
events.resize();
assert.equal(context.formWrapper.style.height, '877px', 'Registration is resized without a tab toggle');
assert.equal(context.registerForm.inert, false, 'Resize keeps registration selected');
context.showLogin();
context.loginForm.scrollHeight = 448;
events.resize();
assert.equal(context.formWrapper.style.height, '464px', 'Login is resized when it is selected');
console.log('PASS auth panels: hidden form isolation, selected controls, wrapper sizing, and active-panel resize');
