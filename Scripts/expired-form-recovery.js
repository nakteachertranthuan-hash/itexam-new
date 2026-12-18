(function (window, document, $) {
    'use strict';

    const header = 'X-ITExam-Expired-Form';
    const dialog = document.getElementById('expired-form-dialog');
    const alert = window.alert.bind(window);
    const user = document.body.dataset.expiredFormUser;
    const hooks = new Map();
    const fieldSelector = '#workspace-main :is(input, textarea, select)';
    const key = () => user && 'itexam:expired-form:' + user + ':' +
        window.location.pathname + window.location.search + window.location.hash;

    function fields() {
        const counts = new Map();
        return Array.from(document.querySelectorAll(fieldSelector)).flatMap(function (field) {
            if (field.closest('[data-expired-form-managed]') ||
                field.autocomplete === 'one-time-code' ||
                /^(hidden|password|file|submit|button|reset|image)$/i.test(field.type)) return [];
            const name = field.id ? ['id', field.id] : ['name', field.form?.id || '', field.name, field.type];
            if (!field.id && !field.name) return [];
            const group = JSON.stringify(name);
            const index = counts.get(group) || 0;
            counts.set(group, index + 1);
            return [[JSON.stringify([group, index]), field]];
        });
    }

    function valueOf(field, defaults) {
        if (field.type === 'radio' || field.type === 'checkbox') return defaults ? field.defaultChecked : field.checked;
        if (field.tagName === 'SELECT') {
            const options = Array.from(field.options);
            const selected = options.filter(option => defaults ? option.defaultSelected : option.selected);
            if (defaults && !selected.length && !field.multiple && options.length) return [options[0].value];
            return selected.map(option => option.value);
        }
        return defaults ? field.defaultValue : field.value;
    }

    function saveDraft() {
        const storageKey = key();
        if (!storageKey) return;
        const values = Object.create(null);
        fields().forEach(function ([id, field]) {
            const visible = field.tomselect?.wrapper || field;
            if (!visible.getClientRects().length || window.getComputedStyle(visible).visibility === 'hidden') return;
            const value = valueOf(field, false);
            if (JSON.stringify(value) !== JSON.stringify(valueOf(field, true))) values[id] = value;
        });
        const pages = Object.create(null);
        hooks.forEach((hook, name) => { pages[name] = hook.capture(); });
        window.sessionStorage.setItem(storageKey, JSON.stringify({ values, pages }));
    }

    async function restoreDraft() {
        const storageKey = key();
        if (!storageKey) return;
        try {
            const raw = window.sessionStorage.getItem(storageKey);
            if (!raw) return;
            const draft = JSON.parse(raw);
            fields().forEach(function ([id, field]) {
                if (!Object.prototype.hasOwnProperty.call(draft.values, id)) return;
                const value = draft.values[id];
                if (field.type === 'radio' || field.type === 'checkbox') field.checked = value;
                else if (field.tagName === 'SELECT') {
                    if (field.tomselect) field.tomselect.setValue(value, true);
                    else Array.from(field.options).forEach(option => { option.selected = value.includes(option.value); });
                } else field.value = value;
            });
            await Promise.all(Array.from(hooks, ([name, hook]) =>
                draft.pages[name] == null ? null : hook.restore(draft.pages[name])));
            window.sessionStorage.removeItem(storageKey);
        } catch {
            // Keep the draft if restoration cannot finish.
        }
    }

    function isExpired(response) {
        return response?.status === 400 &&
            (typeof response.getResponseHeader === 'function'
                ? response.getResponseHeader(header) : response.headers?.get(header)) === '1';
    }

    function handleResponse(response) {
        if (isExpired(response) && !dialog.open) dialog.showModal();
    }

    dialog.addEventListener('cancel', event => event.preventDefault());
    dialog.addEventListener('focusin', event => event.stopPropagation());
    dialog.addEventListener('keydown', event => event.stopPropagation());
    dialog.querySelector('button').addEventListener('click', function () {
        try {
            saveDraft();
        } catch {
            alert('Không thể giữ dữ liệu trong trình duyệt. Vui lòng sao chép nội dung trước khi tải lại.');
            dialog.close();
            return;
        }
        window.location.reload();
    });

    window.alert = function (message) {
        if (!dialog.open) alert(message);
    };

    if ($) {
        $.ajaxPrefilter(function (options, originalOptions, xhr) {
            xhr.fail(handleResponse);
        });
    }
    if (window.fetch) {
        const fetch = window.fetch.bind(window);
        window.fetch = function (input, init) {
            const request = input instanceof window.Request ? input : null;
            const url = new URL(request ? request.url : input, document.baseURI);
            const method = (init?.method || request?.method || 'GET').toUpperCase();
            if (url.origin === window.location.origin && method !== 'GET' && method !== 'HEAD' &&
                (init?.mode || request?.mode) !== 'no-cors') {
                const headers = new Headers(init?.headers ?? request?.headers);
                headers.set('X-Requested-With', 'XMLHttpRequest');
                init = Object.assign({}, init, { headers });
            }
            return fetch(input, init).then(function (response) {
                if (init?.recoverExpiredForm !== false) handleResponse(response);
                return response;
            });
        };
    }
    window.itexamExpiredForm = {
        isExpired,
        register(name, hook) { hooks.set(name, hook); }
    };
    document.addEventListener('DOMContentLoaded', function () {
        return $ ? $(restoreDraft) : restoreDraft();
    }, { once: true });
})(window, document, window.jQuery);
