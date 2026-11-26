(function (global) {
    'use strict';

    /**
     * Class tái sử dụng để hiển thị và kiểm tra các yêu cầu của một mật khẩu mạnh.
     * Có thể gắn vào bất kỳ trang nào (ResetPassword, Profile, Activate, Register...).
     *
     * Cách dùng:
     *   const validator = new PasswordStrengthValidator({
     *       passwordInput: '#reset-new-password',
     *       confirmInput: '#reset-confirm-password',
     *       container: '#password-strength-box',
     *       submitButton: '#btn-reset-submit',
     *       disableSubmitUntilValid: true
     *   });
     */
    class PasswordStrengthValidator {
        constructor(options) {
            if (!options || !options.passwordInput) {
                throw new Error('PasswordStrengthValidator requires a passwordInput element or selector.');
            }

            this.passwordInput = this._resolveElement(options.passwordInput);
            this.confirmInput = options.confirmInput ? this._resolveElement(options.confirmInput) : null;
            this.container = options.container ? this._resolveElement(options.container) : null;
            this.submitButton = options.submitButton ? this._resolveElement(options.submitButton) : null;
            this.disableSubmitUntilValid = options.disableSubmitUntilValid !== false;
            this.onValidityChange = typeof options.onValidityChange === 'function' ? options.onValidityChange : null;

            this.rules = Object.assign({
                minLength: 8,
                maxLength: 100,
                requireUppercase: true,
                requireLowercase: true,
                requireDigit: true,
                requireSpecial: true,
                disallowWhitespace: true
            }, options.rules || {});

            if (!this.passwordInput) {
                throw new Error('PasswordStrengthValidator: passwordInput element not found.');
            }

            this._criteriaList = this._buildCriteria();
            this._injectStylesOnce();
            this._renderUI();
            this._bindEvents();
            this.validate();
        }

        _resolveElement(target) {
            if (!target) return null;
            if (typeof target === 'string') return document.querySelector(target);
            return target;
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

        _injectStylesOnce() {
            if (document.getElementById('pw-strength-validator-styles')) return;
            const style = document.createElement('style');
            style.id = 'pw-strength-validator-styles';
            style.textContent =
                '.pwsv-box{margin-top:8px;margin-bottom:12px;padding:10px 12px;border-radius:8px;background:#f8fafc;border:1px solid #e2e8f0;font-size:0.84rem;color:#334155;}' +
                '.pwsv-header{display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;font-weight:600;}' +
                '.pwsv-level{font-size:0.8rem;padding:1px 8px;border-radius:999px;background:#e2e8f0;color:#475569;}' +
                '.pwsv-level-weak{background:#fee2e2;color:#b91c1c;}' +
                '.pwsv-level-medium{background:#fef3c7;color:#b45309;}' +
                '.pwsv-level-good{background:#dbeafe;color:#1d4ed8;}' +
                '.pwsv-level-strong{background:#dcfce7;color:#15803d;}' +
                '.pwsv-bar-track{height:6px;border-radius:999px;background:#e2e8f0;overflow:hidden;margin-bottom:8px;}' +
                '.pwsv-bar-fill{height:100%;width:0%;border-radius:999px;transition:width 0.2s ease,background-color 0.2s ease;background:#ef4444;}' +
                '.pwsv-list{list-style:none;margin:0;padding:0;display:grid;gap:4px;}' +
                '.pwsv-item{display:flex;align-items:center;gap:6px;color:#64748b;transition:color 0.15s ease;}' +
                '.pwsv-item.pwsv-pass{color:#15803d;font-weight:500;}' +
                '.pwsv-icon{display:inline-flex;align-items:center;justify-content:center;width:16px;height:16px;border-radius:50%;font-size:0.72rem;border:1px solid #cbd5e1;color:#94a3b8;flex-shrink:0;}' +
                '.pwsv-item.pwsv-pass .pwsv-icon{background:#16a34a;border-color:#16a34a;color:#ffffff;}' +
                '.pwsv-confirm{margin-top:6px;padding-top:6px;border-top:1px dashed #cbd5e1;font-size:0.82rem;color:#64748b;}' +
                '.pwsv-confirm.pwsv-pass{color:#15803d;font-weight:500;}' +
                '.pwsv-confirm.pwsv-fail{color:#b91c1c;font-weight:500;}';
            document.head.appendChild(style);
        }

        _renderUI() {
            if (!this.container) {
                this.container = document.createElement('div');
                this.passwordInput.insertAdjacentElement('afterend', this.container);
            }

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
                icon.textContent = '•';

                const text = document.createElement('span');
                text.textContent = c.label;

                li.appendChild(icon);
                li.appendChild(text);
                ul.appendChild(li);
                this._itemNodes[c.id] = { li: li, icon: icon };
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

        validate() {
            const pw = this.passwordInput.value || '';
            const confirmPw = this.confirmInput ? (this.confirmInput.value || '') : '';
            const state = this.evaluate(pw, confirmPw);

            for (let i = 0; i < this._criteriaList.length; i++) {
                const id = this._criteriaList[i].id;
                const node = this._itemNodes[id];
                const passed = state.criteria[id];
                node.li.classList.toggle('pwsv-pass', passed);
                node.icon.textContent = passed ? '✓' : '•';
            }

            this._barFill.style.width = state.percent + '%';
            const colorMap = {
                empty: '#cbd5e1',
                weak: '#ef4444',
                medium: '#f59e0b',
                good: '#3b82f6',
                strong: '#16a34a'
            };
            this._barFill.style.backgroundColor = colorMap[state.level] || '#cbd5e1';

            this._levelBadge.className = 'pwsv-level' + (state.level !== 'empty' ? ' pwsv-level-' + state.level : '');
            this._levelBadge.textContent = state.label;

            if (this._confirmNode) {
                this._confirmNode.classList.remove('pwsv-pass', 'pwsv-fail');
                if (confirmPw.length === 0) {
                    this._confirmNode.textContent = 'Nhập lại mật khẩu khớp với mật khẩu mới.';
                } else if (state.confirmMatches) {
                    this._confirmNode.classList.add('pwsv-pass');
                    this._confirmNode.textContent = '✓ Mật khẩu xác nhận đã khớp.';
                } else {
                    this._confirmNode.classList.add('pwsv-fail');
                    this._confirmNode.textContent = '✕ Mật khẩu xác nhận chưa khớp.';
                }
            }

            if (this.submitButton && this.disableSubmitUntilValid) {
                this.submitButton.disabled = !state.isValid;
            }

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
            }
        }
    }

    global.PasswordStrengthValidator = PasswordStrengthValidator;
    if (typeof module !== 'undefined' && module.exports) {
        module.exports = PasswordStrengthValidator;
    }
})(typeof window !== 'undefined' ? window : globalThis);
