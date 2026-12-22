/* Progressive enhancements: the original page remains usable without JS. */
(function () {
    'use strict';
    const page = document.getElementById('workspace-main');
    if (!page) return;

    function fold(value) {
        return value.toLowerCase().normalize('NFD').replace(/[\u0300-\u036f]/g, '')
            .replace(/đ/g, 'd').replace(/\s+/g, ' ').trim();
    }

    const form = page.querySelector('.itx-search');
    if (form) {
        const items = Array.from(page.querySelectorAll('[data-itx-title]'));
        const input = form.querySelector('input');
        const status = form.querySelector('[role="status"]');
        const clear = form.querySelector('button');
        const titles = items.map(item => fold(item.dataset.itxTitle));
        function filter() {
            const words = fold(input.value).split(' ');
            let found = 0;
            items.forEach((item, i) => {
                item.hidden = !words.every(word => titles[i].includes(word));
                if (!item.hidden) found++;
            });
            clear.hidden = !input.value;
            status.textContent = found ? found + ' / ' + items.length + ' bài' : 'Không tìm thấy bài phù hợp.';
        }
        input.addEventListener('input', filter);
        clear.addEventListener('click', () => {
            input.value = '';
            filter();
            input.focus();
        });
        filter();
        form.hidden = items.length < 2;
    }

    const reading = page.querySelector('.itx-reading');
    const zoom = page.querySelector('.itx-zoom');
    if (reading && zoom) {
        let size = 100;
        const buttons = zoom.querySelectorAll('button');
        const key = 'itexam.reading.scale';
        function apply(value) {
            size = Math.min(160, Math.max(90, value));
            reading.style.fontSize = size / 100 * 1.1 + 'rem';
            buttons[0].disabled = size <= 90;
            buttons[1].textContent = size + '%';
            buttons[2].disabled = size >= 160;
        }
        try { apply(Number(localStorage.getItem(key)) || 100); } catch (_) { apply(100); }
        buttons.forEach((button, i) => button.addEventListener('click', () => {
            apply(i === 1 ? 100 : size + (i === 0 ? -10 : 10));
            try { localStorage.setItem(key, String(size)); } catch (_) { /* session only */ }
        }));
        zoom.hidden = false;
    }

    // Read the existing controls, leaving scoring and autosave in charge of state.
    function follow(id, update) {
        const source = document.getElementById(id);
        if (!source) return;
        const refresh = () => update(source.textContent.trim());
        refresh();
        new MutationObserver(refresh).observe(source, { childList: true, subtree: true, characterData: true });
    }
    const output = document.getElementById('itx-score');
    if (output) follow('exam-total-score', text => {
        output.textContent = text + ' điểm';
        output.parentElement.hidden = false;
    });
    const progress = document.getElementById('itx-answer-progress');
    if (progress) follow('answered-counter', text => {
        const pair = text.match(/^(\d+)\s*\/\s*(\d+)/);
        if (!pair || !Number(pair[2])) return;
        progress.max = Number(pair[2]);
        progress.value = Number(pair[1]);
        progress.hidden = false;
    });

    // The four dashboard links target existing Bootstrap tabs only.
    if (page.querySelector('#adminManageTabs')) {
        const openManagementTab = () => {
            const key = location.hash.slice(1);
            if (!['classes', 'users', 'assign', 'subjects'].includes(key)) return;
            const tab = document.getElementById('admin-tab-' + key);
            if (tab && !tab.disabled && tab.getAttribute('aria-selected') !== 'true') tab.click();
        };
        window.addEventListener('hashchange', openManagementTab);
        if (document.readyState === 'complete') openManagementTab();
        else window.addEventListener('load', openManagementTab, { once: true });
    }

    const menu = document.querySelector('.workspace-menu');
    const actions = document.querySelector('.workspace-topbar-actions');
    if (!menu || !actions || !window.HTMLDialogElement || !HTMLDialogElement.prototype.showModal ||
        page.querySelector('#questions-container, .workspace-wrapper, .lesson-reader-container')) return;

    // Only render links already supplied by the server for this role.
    const shortcuts = Array.from(menu.querySelectorAll('a[href]')).filter(a =>
        a.origin === location.origin && a.textContent.trim() && !a.closest('[hidden]'));
    if (shortcuts.length < 2) return;
    const trigger = document.createElement('button');
    trigger.type = 'button';
    trigger.className = 'itx-open';
    trigger.setAttribute('aria-haspopup', 'dialog');
    trigger.setAttribute('aria-label', 'Tìm chức năng');
    trigger.innerHTML = '<svg aria-hidden="true" width="19" height="19" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2"><circle cx="10" cy="10" r="7"/><path d="m15 15 6 6"/></svg><span>Tìm nhanh</span>';
    const dialog = document.createElement('dialog');
    dialog.className = 'itx-finder';
    dialog.setAttribute('aria-labelledby', 'itx-find-label');
    dialog.innerHTML = '<div><label id="itx-find-label" for="itx-find-input">Tìm chức năng</label><button type="button" aria-label="Đóng">×</button></div>' +
        '<input type="search" id="itx-find-input" placeholder="Nhập tên chức năng…" autocomplete="off" autofocus>' +
        '<nav aria-label="Kết quả tìm chức năng"></nav><p role="status"></p>';
    const search = dialog.querySelector('input');
    const list = dialog.querySelector('nav');
    const status = dialog.querySelector('p');
    function render() {
        list.textContent = '';
        const words = fold(search.value).split(' ');
        shortcuts.forEach(source => {
            const label = source.textContent.trim().replace(/\s+/g, ' ');
            const title = fold(label);
            if (!words.every(word => title.includes(word))) return;
            const link = document.createElement('a');
            link.href = source.href;
            link.textContent = label;
            link.addEventListener('click', () => dialog.close());
            list.appendChild(link);
        });
        status.textContent = list.children.length ? '' : 'Không tìm thấy chức năng. Hãy thử từ khóa khác.';
    }
    let opener = trigger;
    function openFinder(event) {
        opener = event.currentTarget;
        search.value = '';
        render();
        dialog.showModal();
        search.focus();
    }
    trigger.addEventListener('click', openFinder);
    const overview = page.querySelector('.studio-overview');
    if (overview) {
        const mobile = trigger.cloneNode(true);
        mobile.classList.add('itx-mobile-find');
        mobile.querySelector('span').textContent = 'Tìm chức năng';
        mobile.addEventListener('click', openFinder);
        overview.before(mobile);
    }
    dialog.querySelector('button').addEventListener('click', () => dialog.close());
    dialog.addEventListener('close', () => opener.focus());
    search.addEventListener('input', render);
    search.addEventListener('keydown', e => {
        if (e.isComposing || !list.firstChild) return;
        if (e.key === 'Enter' && list.children.length === 1) {
            e.preventDefault();
            list.firstChild.click();
        } else if (e.key === 'ArrowDown') {
            e.preventDefault();
            list.firstChild.focus();
        }
    });
    list.addEventListener('keydown', e => {
        if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return;
        e.preventDefault();
        const next = e.key === 'ArrowDown' ? e.target.nextElementSibling : e.target.previousElementSibling;
        (next || search).focus();
    });
    document.body.appendChild(dialog);
    actions.prepend(trigger);
})();
