(function (global) {
    'use strict';

    /**
     * Class tái sử dụng để kiểm tra mật khẩu mạnh & tự động gắn nút ẩn/hiện mật khẩu
     * cho toàn bộ input[type="password"] — tự sinh HTML & CSS, không cần viết thêm markup/style.
     *
     * Cách dùng nhanh (1 dòng):
     *   new PasswordStrengthValidator();            // tự động gắn validator vào ".password" và nút ẩn/hiện cho mọi input[type="password"]
     *   new PasswordStrengthValidator('.password'); // hoặc truyền selector tùy ý
     *
     * Tùy chọn nâng cao:
     *   - enablePasswordToggle: true (mặc định) — tự động gắn nút đổi password <-> text cho toàn bộ input[type="password"].
     *   - Ô xác nhận mật khẩu trong cùng <form> được tự nhận diện qua class ".password-confirm",
     *     thuộc tính data-confirm="#id" trên ô mật khẩu, hoặc name chứa "Confirm".
     */
    const DEFAULT_RULES = {
        minLength: 8,
        maxLength: 100,
        requireUppercase: true,
        requireLowercase: true,
        requireDigit: true,
        requireSpecial: true,
        disallowWhitespace: true
    };

    const COLOR_MAP = {
        empty: '#cbd5e1',
        weak: '#ef4444',
        medium: '#f59e0b',
        good: '#3b82f6',
        strong: '#16a34a'
    };

    function createIcon(name, width) {
        const icon = document.createElement('span');
        icon.className = 'iconify';
        icon.setAttribute('data-icon', name);
        icon.setAttribute('data-width', width);
        icon.setAttribute('aria-hidden', 'true');
        return icon;
    }

    function injectStylesOnce() {
        if (typeof document === 'undefined' || !document.head) return;
        if (document.getElementById('pw-strength-validator-styles')) return;
        const style = document.createElement('style');
        style.id = 'pw-strength-validator-styles';
        style.textContent =
            '.pwsv-wrap{width:100%;}' +
            '.pwsv-input-wrap{position:relative;display:block;width:100%;}' +
            '.input-group > .pwsv-input-wrap{flex:1 1 auto;width:1%;min-width:0;}' +
            '.pwsv-has-toggle{padding-right:2.5rem !important;}' +
            '.pwsv-toggle-btn{position:absolute;top:50%;right:8px;transform:translateY(-50%);border:0;background:transparent;padding:4px;margin:0;line-height:1;color:#64748b;cursor:pointer;display:inline-flex;align-items:center;justify-content:center;border-radius:4px;z-index:5;transition:color 0.15s ease,background-color 0.15s ease;}' +
            '.pwsv-toggle-btn:hover{color:#0f172a;background-color:rgba(148,163,184,0.16);}' +
            '.pwsv-toggle-btn:focus-visible{outline:2px solid #3b82f6;outline-offset:1px;}' +
            '.pwsv-box{margin-top:8px;margin-bottom:12px;padding:10px 12px;border-radius:8px;background:#f8fafc;border:1px solid #e2e8f0;font-size:0.84rem;color:#334155;text-align:left;box-sizing:border-box;}' +
            '.pwsv-header{display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;font-weight:600;gap:8px;}' +
            '.pwsv-level{font-size:0.78rem;padding:1px 8px;border-radius:999px;background:#e2e8f0;color:#475569;white-space:nowrap;}' +
            '.pwsv-level-weak{background:#fee2e2;color:#b91c1c;}' +
            '.pwsv-level-medium{background:#fef3c7;color:#b45309;}' +
            '.pwsv-level-good{background:#dbeafe;color:#1d4ed8;}' +
            '.pwsv-level-strong{background:#dcfce7;color:#15803d;}' +
            '.pwsv-bar-track{height:6px;border-radius:999px;background:#e2e8f0;overflow:hidden;margin-bottom:8px;}' +
            '.pwsv-bar-fill{height:100%;width:0%;border-radius:999px;transition:width 0.2s ease,background-color 0.2s ease;background:#ef4444;}' +
            '.pwsv-list{list-style:none;margin:0;padding:0;display:grid;gap:4px;}' +
            '.pwsv-item{display:flex;align-items:center;gap:6px;color:#64748b;transition:color 0.15s ease;line-height:1.35;}' +
            '.pwsv-item.pwsv-pass{color:#15803d;font-weight:500;}' +
            '.pwsv-icon{display:inline-flex;align-items:center;justify-content:center;width:16px;height:16px;border-radius:50%;font-size:0.72rem;border:1px solid #cbd5e1;color:#94a3b8;flex-shrink:0;}' +
            '.pwsv-item.pwsv-pass .pwsv-icon{background:#16a34a;border-color:#16a34a;color:#ffffff;}' +
            '.pwsv-confirm{margin-top:6px;padding-top:6px;border-top:1px dashed #cbd5e1;font-size:0.82rem;color:#64748b;}' +
            '.pwsv-confirm.pwsv-pass{color:#15803d;font-weight:500;}' +
            '.pwsv-confirm.pwsv-fail{color:#b91c1c;font-weight:500;}';
        document.head.appendChild(style);
    }

    function resolveElement(target) {
        if (!target) return null;
        if (typeof target === 'string') return document.querySelector(target);
        return target;
    }

    /**
     * Tự động bọc input[type="password"] và gắn nút chuyển đổi password <-> text.
     */
    function attachToggleButtonToInput(input) {
        if (!input || input._pwsvToggleAttached || !input.parentNode) return null;

        const wrapper = document.createElement('div');
        wrapper.className = 'pwsv-input-wrap';

        input.parentNode.insertBefore(wrapper, input);
        wrapper.appendChild(input);
        input.classList.add('pwsv-has-toggle');

        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'pwsv-toggle-btn';
        btn.setAttribute('aria-label', 'Hiện mật khẩu');
        btn.setAttribute('aria-pressed', 'false');
        btn.title = 'Hiện mật khẩu';
        btn.appendChild(createIcon('mdi:eye-outline', 18));

        const handleToggle = function () {
            const isCurrentlyPassword = input.type === 'password';
            input.type = isCurrentlyPassword ? 'text' : 'password';
            btn.replaceChild(createIcon(isCurrentlyPassword ? 'mdi:eye-off-outline' : 'mdi:eye-outline', 18), btn.firstChild);
            const nextLabel = isCurrentlyPassword ? 'Ẩn mật khẩu' : 'Hiện mật khẩu';
            btn.setAttribute('aria-label', nextLabel);
            btn.setAttribute('aria-pressed', isCurrentlyPassword ? 'true' : 'false');
            btn.title = nextLabel;
            input.focus();
        };

        btn.addEventListener('click', handleToggle);
        wrapper.appendChild(btn);

        const cleanup = function () {
            btn.removeEventListener('click', handleToggle);
            input.type = 'password';
            input.classList.remove('pwsv-has-toggle');
            if (wrapper.parentNode) {
                wrapper.parentNode.insertBefore(input, wrapper);
                wrapper.parentNode.removeChild(wrapper);
            }
            delete input._pwsvToggleAttached;
            delete input._pwsvToggleDestroy;
        };

        input._pwsvToggleAttached = true;
        input._pwsvToggleDestroy = cleanup;
        return cleanup;
    }

    function autoFindConfirmInput(passwordInput) {
        const explicitSelector = passwordInput.getAttribute('data-confirm');
        if (explicitSelector) {
            const explicit = document.querySelector(explicitSelector);
            if (explicit && explicit !== passwordInput) return explicit;
        }

        const form = passwordInput.form;
        if (!form) return null;

        const candidates = form.querySelectorAll('input[type="password"]');
        for (let i = 0; i < candidates.length; i++) {
            const el = candidates[i];
            if (el === passwordInput) continue;
            if (el.classList.contains('password-confirm')) return el;
            const name = (el.getAttribute('name') || '').toLowerCase();
            if (name.indexOf('confirm') !== -1) return el;
        }
        return null;
    }

    function autoFindSubmitButton(passwordInput) {
        const form = passwordInput.form;
        if (!form) return null;
        return form.querySelector('button[type="submit"], input[type="submit"]');
    }

    function createAutoContainer(passwordInput) {
        const wrapper = document.createElement('div');
        wrapper.className = 'pwsv-wrap';

        let anchor = passwordInput;
        if (anchor.parentElement && anchor.parentElement.classList.contains('pwsv-input-wrap')) {
            anchor = anchor.parentElement;
        }

        const parent = anchor.parentElement;
        if (parent && typeof global.getComputedStyle === 'function') {
            const style = global.getComputedStyle(parent);
            if (style && style.display && style.display.indexOf('flex') !== -1 && style.flexDirection !== 'column') {
                anchor = parent;
            }
        }
        anchor.insertAdjacentElement('afterend', wrapper);
        return wrapper;
    }

    class PasswordFieldController {
        constructor(passwordInput, options) {
            this.passwordInput = passwordInput;
            this.confirmInput = options.confirmInput !== undefined
                ? resolveElement(options.confirmInput)
                : autoFindConfirmInput(passwordInput);
            this._ownsContainer = !options.container;
            this.container = options.container
                ? resolveElement(options.container)
                : createAutoContainer(passwordInput);
            this.submitButton = options.submitButton !== undefined
                ? resolveElement(options.submitButton)
                : autoFindSubmitButton(passwordInput);
            this.disableSubmitUntilValid = options.disableSubmitUntilValid !== false;
            this.onValidityChange = typeof options.onValidityChange === 'function' ? options.onValidityChange : null;
            this.rules = Object.assign({}, DEFAULT_RULES, options.rules || {});

            this._criteriaList = this._buildCriteria();
            injectStylesOnce();
            this._renderUI();
            this._bindEvents();
            this.passwordInput._pwsvInstance = this;
            this.validate();
        }

        _buildCriteria() {
            const list = [];
            list.push({
                id: 'minLength',
                label: 'Ít nhất ' + this.rules.minLength + ' ký tự (tối đa ' + this.rules.maxLength + ' ký tự)',
                test: function (pw, rules) {
                    return pw.length >= rules.minLength && pw.length <= rules.maxLength;
                }
            });
            if (this.rules.requireUppercase) {
                list.push({
                    id: 'uppercase',
                    label: 'Ít nhất 1 chữ cái in hoa (A-Z)',
                    test: function (pw) { return /[A-Z]/.test(pw); }
                });
            }
            if (this.rules.requireLowercase) {
                list.push({
                    id: 'lowercase',
                    label: 'Ít nhất 1 chữ cái thường (a-z)',
                    test: function (pw) { return /[a-z]/.test(pw); }
                });
            }
            if (this.rules.requireDigit) {
                list.push({
                    id: 'digit',
                    label: 'Ít nhất 1 chữ số (0-9)',
                    test: function (pw) { return /[0-9]/.test(pw); }
                });
            }
            if (this.rules.requireSpecial) {
                list.push({
                    id: 'special',
                    label: 'Ít nhất 1 ký tự đặc biệt (!@#$%^&*...)',
                    test: function (pw) { return /[^\p{L}\p{N}\s]/u.test(pw); }
                });
            }
            if (this.rules.disallowWhitespace) {
                list.push({
                    id: 'noWhitespace',
                    label: 'Không chứa khoảng trắng',
                    test: function (pw) { return pw.length > 0 && !/\s/.test(pw); }
                });
            }
            return list;
        }

        _renderUI() {
            this.container.innerHTML = '';
            const box = document.createElement('div');
            box.className = 'pwsv-box';

            const header = document.createElement('div');
            header.className = 'pwsv-header';
            const title = document.createElement('span');
            title.textContent = 'Yêu cầu mật khẩu mạnh';
            this._levelBadge = document.createElement('span');
            this._levelBadge.className = 'pwsv-level';
            this._levelBadge.textContent = 'Chưa nhập';
            header.appendChild(title);
            header.appendChild(this._levelBadge);
            box.appendChild(header);

            const track = document.createElement('div');
            track.className = 'pwsv-bar-track';
            this._barFill = document.createElement('div');
            this._barFill.className = 'pwsv-bar-fill';
            track.appendChild(this._barFill);
            box.appendChild(track);

            const ul = document.createElement('ul');
            ul.className = 'pwsv-list';
            this._itemNodes = {};
            for (let i = 0; i < this._criteriaList.length; i++) {
                const c = this._criteriaList[i];
                const li = document.createElement('li');
                li.className = 'pwsv-item';
                li.setAttribute('data-criterion', c.id);

                const icon = document.createElement('span');
                icon.className = 'pwsv-icon';
                icon.appendChild(createIcon('mdi:circle-small', 12));

                const text = document.createElement('span');
                text.textContent = c.label;
                const status = document.createElement('span');
                status.className = 'visually-hidden';
                status.textContent = ': Chưa đạt';
                text.appendChild(status);

                li.appendChild(icon);
                li.appendChild(text);
                ul.appendChild(li);
                this._itemNodes[c.id] = { li: li, icon: icon, status: status, passed: false };
            }
            box.appendChild(ul);

            if (this.confirmInput) {
                this._confirmNode = document.createElement('div');
                this._confirmNode.className = 'pwsv-confirm';
                this._confirmNode.textContent = 'Nhập lại mật khẩu khớp với mật khẩu mới.';
                box.appendChild(this._confirmNode);
            }

            this.container.appendChild(box);
        }

        _bindEvents() {
            this._handleInput = this.validate.bind(this);
            this.passwordInput.addEventListener('input', this._handleInput);
            if (this.confirmInput) {
                this.confirmInput.addEventListener('input', this._handleInput);
            }

            this._form = this.passwordInput.form || null;
            if (this._form) {
                this._form._pwsvControllers = this._form._pwsvControllers || [];
                this._form._pwsvControllers.push(this);
                this._handleSubmit = (e) => {
                    const state = this.validate();
                    if (!state.isValid) {
                        e.preventDefault();
                        this.passwordInput.focus();
                    }
                };
                this._form.addEventListener('submit', this._handleSubmit);
            }
        }

        evaluate(password, confirmPassword) {
            const pw = password || '';
            const results = {};
            let passedCount = 0;

            for (let i = 0; i < this._criteriaList.length; i++) {
                const c = this._criteriaList[i];
                const ok = c.test(pw, this.rules);
                results[c.id] = ok;
                if (ok) passedCount++;
            }

            const total = this._criteriaList.length;
            const allCriteriaPassed = passedCount === total;
            let confirmMatches = true;
            if (this.confirmInput) {
                confirmMatches = pw.length > 0 && pw === (confirmPassword || '');
            }

            const percent = pw.length === 0 ? 0 : Math.round((passedCount / total) * 100);
            let level = 'empty';
            let label = 'Chưa nhập';
            if (pw.length > 0) {
                if (allCriteriaPassed) {
                    level = 'strong';
                    label = 'Mạnh';
                } else if (percent >= 75) {
                    level = 'good';
                    label = 'Khá';
                } else if (percent >= 50) {
                    level = 'medium';
                    label = 'Trung bình';
                } else {
                    level = 'weak';
                    label = 'Yếu';
                }
            }

            return {
                passwordValid: allCriteriaPassed,
                confirmMatches: confirmMatches,
                isValid: allCriteriaPassed && confirmMatches,
                passedCount: passedCount,
                totalCount: total,
                percent: percent,
                level: level,
                label: label,
                criteria: results
            };
        }

        _syncFormSubmitButton() {
            if (!this.submitButton || !this.disableSubmitUntilValid) return;
            if (this._form && Array.isArray(this._form._pwsvControllers)) {
                const allValid = this._form._pwsvControllers.every(function (ctrl) {
                    return ctrl._lastValid === true;
                });
                this.submitButton.disabled = !allValid;
            } else {
                this.submitButton.disabled = !this._lastValid;
            }
        }

        validate() {
            const pw = this.passwordInput.value || '';
            const confirmPw = this.confirmInput ? (this.confirmInput.value || '') : '';
            const state = this.evaluate(pw, confirmPw);
            this._lastValid = state.isValid;

            for (let i = 0; i < this._criteriaList.length; i++) {
                const id = this._criteriaList[i].id;
                const node = this._itemNodes[id];
                const passed = state.criteria[id];
                node.li.classList.toggle('pwsv-pass', passed);
                if (node.passed !== passed) {
                    node.icon.replaceChild(createIcon(passed ? 'mdi:check' : 'mdi:circle-small', 12), node.icon.firstChild);
                    node.status.textContent = passed ? ': Đạt' : ': Chưa đạt';
                    node.passed = passed;
                }
            }

            this._barFill.style.width = state.percent + '%';
            this._barFill.style.backgroundColor = COLOR_MAP[state.level] || '#cbd5e1';

            this._levelBadge.className = 'pwsv-level' + (state.level !== 'empty' ? ' pwsv-level-' + state.level : '');
            this._levelBadge.textContent = state.label;

            if (this._confirmNode) {
                this._confirmNode.classList.remove('pwsv-pass', 'pwsv-fail');
                if (confirmPw.length === 0) {
                    this._confirmNode.textContent = 'Nhập lại mật khẩu khớp với mật khẩu mới.';
                } else if (state.confirmMatches) {
                    this._confirmNode.classList.add('pwsv-pass');
                    this._confirmNode.textContent = ' Mật khẩu xác nhận đã khớp.';
                    this._confirmNode.insertBefore(createIcon('mdi:check', 14), this._confirmNode.firstChild);
                } else {
                    this._confirmNode.classList.add('pwsv-fail');
                    this._confirmNode.textContent = ' Mật khẩu xác nhận chưa khớp.';
                    this._confirmNode.insertBefore(createIcon('mdi:close', 14), this._confirmNode.firstChild);
                }
            }

            this._syncFormSubmitButton();

            if (this.onValidityChange) {
                this.onValidityChange(state);
            }

            return state;
        }

        isValid() {
            return this.validate().isValid;
        }

        destroy() {
            this.passwordInput.removeEventListener('input', this._handleInput);
            if (this.confirmInput) {
                this.confirmInput.removeEventListener('input', this._handleInput);
            }
            if (this._form && this._handleSubmit) {
                this._form.removeEventListener('submit', this._handleSubmit);
                if (Array.isArray(this._form._pwsvControllers)) {
                    this._form._pwsvControllers = this._form._pwsvControllers.filter((c) => c !== this);
                }
            }
            if (this._ownsContainer && this.container && this.container.parentNode) {
                this.container.parentNode.removeChild(this.container);
            }
            delete this.passwordInput._pwsvInstance;
        }
    }

    class PasswordStrengthValidator {
        constructor(selectorOrOptions, extraOptions) {
            this.instances = [];
            this._toggleCleanups = [];
            this._selector = '.password';
            this._options = {};

            if (!selectorOrOptions) {
                this._selector = '.password';
                this._options = extraOptions || {};
            } else if (typeof selectorOrOptions === 'string') {
                this._selector = selectorOrOptions;
                this._options = extraOptions || {};
            } else if (typeof Element !== 'undefined' && selectorOrOptions instanceof Element) {
                this._singleElement = selectorOrOptions;
                this._options = extraOptions || {};
            } else if (typeof selectorOrOptions === 'object') {
                this._options = selectorOrOptions;
                this._selector = selectorOrOptions.selector || '.password';
                if (selectorOrOptions.passwordInput) {
                    this._singleElement = resolveElement(selectorOrOptions.passwordInput);
                }
            }

            const init = () => this._attachAll();
            if (typeof document !== 'undefined' && document.readyState === 'loading') {
                document.addEventListener('DOMContentLoaded', init, { once: true });
            } else {
                init();
            }
        }

        _attachPasswordToggles() {
            if (this._options.enablePasswordToggle === false) return;
            const passwordInputs = document.querySelectorAll('input[type="password"]');
            for (let i = 0; i < passwordInputs.length; i++) {
                const cleanup = attachToggleButtonToInput(passwordInputs[i]);
                if (cleanup) {
                    this._toggleCleanups.push(cleanup);
                }
            }
        }

        _attachAll() {
            if (typeof document === 'undefined') return;
            injectStylesOnce();

            // 1. Gắn bộ kiểm tra độ mạnh mật khẩu trước (để autoFindConfirmInput tìm đúng input[type="password"])
            let targets = [];
            if (this._singleElement) {
                targets = [this._singleElement];
            } else {
                const nodeList = document.querySelectorAll(this._selector);
                for (let i = 0; i < nodeList.length; i++) {
                    targets.push(nodeList[i]);
                }
            }

            for (let i = 0; i < targets.length; i++) {
                const el = targets[i];
                if (!el || el._pwsvInstance) {
                    if (el && el._pwsvInstance && this.instances.indexOf(el._pwsvInstance) === -1) {
                        this.instances.push(el._pwsvInstance);
                    }
                    continue;
                }
                this.instances.push(new PasswordFieldController(el, this._options));
            }

            // 2. Tự động gắn nút ẩn/hiện mật khẩu cho TOÀN BỘ input[type="password"] trên trang
            this._attachPasswordToggles();
        }

        validate() {
            return this.instances.map(function (inst) { return inst.validate(); });
        }

        isValid() {
            if (this.instances.length === 0) return true;
            return this.instances.every(function (inst) { return inst.isValid(); });
        }

        destroy() {
            for (let i = 0; i < this.instances.length; i++) {
                this.instances[i].destroy();
            }
            this.instances = [];

            for (let i = 0; i < this._toggleCleanups.length; i++) {
                this._toggleCleanups[i]();
            }
            this._toggleCleanups = [];
        }
    }

    global.PasswordStrengthValidator = PasswordStrengthValidator;
    if (typeof module !== 'undefined' && module.exports) {
        module.exports = PasswordStrengthValidator;
    }
})(typeof window !== 'undefined' ? window : globalThis);