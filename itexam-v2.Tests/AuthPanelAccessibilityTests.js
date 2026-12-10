const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const source = fs.readFileSync(path.join(__dirname, '../Views/Account/Login.cshtml'), 'utf8');
assert.match(source, /<form id="login"[^>]+aria-label="Đăng nhập"[^>]+Url.Action\("Login", "Account"\)/);
assert.match(source, /Url.Action\("GoogleLogin", "Account"\)/);
assert.doesNotMatch(source, /id="(?:register|btn-register)"|Url.Action\("Register", "Account"\)|showRegister\(/);

const start = source.indexOf('    const loginForm =');
const end = source.indexOf('    /**', start);
assert.ok(start >= 0 && end > start);
const submit = { disabled: false };
const google = { inert: false };
const loginForm = { querySelector: () => submit, addEventListener() {} };
const elements = { login: loginForm, 'google-login-button': google };
const context = {
    document: { getElementById: id => elements[id] },
    window: { addEventListener() {} }
};
vm.createContext(context);
vm.runInContext(source.slice(start, end), context);
assert.equal(context.beginLogin(), true);
assert.equal(context.beginLogin(), false, 'Duplicate submissions are still blocked');
assert.equal(submit.disabled, true);
assert.equal(google.inert, true);
context.resetLogin();
assert.equal(submit.disabled, false);
assert.equal(google.inert, false);
console.log('PASS Google-only signup: no password signup UI, existing sign-in controls still work');
