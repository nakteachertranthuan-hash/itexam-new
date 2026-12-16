(function ($) {
    'use strict';
    if (!$) return;
    $(function () {
        if (!document.body.classList.contains('workspace-midnight')) return;
        const rail = document.getElementById('teacher-class-rail');
        if (!rail) return;
        const list = document.getElementById('teacher-class-list');
        const filter = document.getElementById('teacher-class-filter');
        const empty = document.getElementById('teacher-class-empty');
        const count = document.getElementById('teacher-class-count');
        const heading = document.getElementById('teacher-selected-class-name');
        const context = document.getElementById('teacher-selected-class-context');
        const progress = document.getElementById('teacher-submission-progress');
        const progressLabel = document.getElementById('teacher-submission-label');
        const tabs = {
            exams: { select: 'exam-filter-class', assessment: 'exam-filter-exam', label: 'Kết quả kiểm tra', prompt: 'Chọn đề kiểm tra' },
            practices: { select: 'practice-filter-class', assessment: 'practice-filter-topic', label: 'Bài thực hành', prompt: 'Chọn bài thực hành' },
            'student-accounts': { select: 'account-filter-class', label: 'Tài khoản học sinh', prompt: 'Quản lý tài khoản học sinh' }
        };
        let selectedId = '';
        let previousTab = '';
        let syncing = false;
        const rosterStates = {};

        function activeTab() { return tabs[location.hash.slice(1)] ? location.hash.slice(1) : 'exams'; }
        function normalize(value) {
            return String(value || '').normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().trim();
        }
        function allowedOptions(select) {
            // Existing server-scoped selects remain the source of truth. In particular,
            // practice classes may be a subset, and account classes may be broader.
            return Array.from(select.options).filter(function (option) {
                return option.value !== '' && !option.disabled && !option.hidden;
            });
        }
        function element(tag, className, text) {
            const node = document.createElement(tag);
            if (className) node.className = className;
            if (text !== undefined) node.textContent = text;
            return node;
        }
        function updateProgress() {
            const tab = activeTab();
            const info = tabs[tab];
            const state = rosterStates[tab];
            const assessment = info.assessment && document.getElementById(info.assessment);
            progress.hidden = true;
            progress.value = 0;
            progressLabel.textContent = selectedId ? info.prompt : 'Chưa có lớp phù hợp';
            if (!state || state.classId !== selectedId || !assessment || state.assessmentId !== assessment.value) return;
            if (state.state === 'loading') progressLabel.textContent = 'Đang tải tiến độ…';
            if (state.state === 'error') progressLabel.textContent = 'Không tải được tiến độ';
            if (state.state !== 'ready') return;
            progressLabel.textContent = state.submitted + ' / ' + state.total + ' đã nộp bài';
            progress.max = Math.max(1, state.total);
            progress.value = state.submitted;
            progress.hidden = false;
        }
        function applyFilter() {
            const query = normalize(filter.value);
            let visibleCount = 0;
            list.querySelectorAll('.teacher-class-card').forEach(function (card) {
                card.hidden = !card.dataset.search.includes(query);
                if (!card.hidden) visibleCount++;
            });
            list.querySelectorAll('.teacher-class-group').forEach(function (group) {
                group.hidden = !group.querySelector('.teacher-class-card:not([hidden])');
            });
            const total = list.querySelectorAll('.teacher-class-card').length;
            count.textContent = query ? visibleCount + ' / ' + total + ' lớp' : total + ' lớp';
            empty.hidden = visibleCount > 0;
            empty.textContent = total ? 'Không tìm thấy lớp phù hợp.' : 'Chưa có lớp trong năm học này.';
        }
        function sync() {
            if (syncing) return;
            syncing = true;
            const tab = activeTab();
            const info = tabs[tab];
            const select = document.getElementById(info.select);
            const options = allowedOptions(select);
            const switched = previousTab !== tab;
            const candidate = switched ? selectedId : select.value;
            const selected = options.find(function (option) { return option.value === candidate; }) || options[0];
            selectedId = selected ? selected.value : '';
            previousTab = tab;
            if (select.value !== selectedId) {
                // Reuse the existing subject/grade/assessment filtering and AJAX handlers.
                $(select).val(selectedId).trigger('change');
            }
            const focusedId = document.activeElement && document.activeElement.dataset.classId;
            const scrollTop = list.scrollTop;
            list.replaceChildren();
            const groups = new Map();
            options.sort(function (a, b) {
                return Number(a.dataset.grade) - Number(b.dataset.grade)
                    || (a.dataset.className || a.text).localeCompare(b.dataset.className || b.text, 'vi', { numeric: true });
            }).forEach(function (option) {
                const grade = option.dataset.grade || '';
                if (!groups.has(grade)) {
                    const group = element('section', 'teacher-class-group');
                    group.appendChild(element('h3', '', grade ? 'Khối ' + grade : 'Các lớp'));
                    const grid = element('div', 'teacher-class-grid');
                    group.appendChild(grid);
                    groups.set(grade, grid);
                    list.appendChild(group);
                }
                const name = option.dataset.className || option.text;
                const card = element('button', 'teacher-class-card');
                card.type = 'button';
                card.dataset.classId = option.value;
                card.dataset.search = normalize('Lớp ' + name + ' Khối ' + grade);
                card.setAttribute('aria-pressed', String(option.value === selectedId));
                card.setAttribute('aria-label', 'Lớp ' + name + (grade ? ', khối ' + grade : '')
                    + (option.dataset.schoolYear ? ', ' + option.dataset.schoolYear : ''));
                card.appendChild(element('strong', '', name));
                if (option.dataset.studentCount !== undefined) card.appendChild(element('small', '', option.dataset.studentCount + ' HS'));
                if (option.dataset.schoolYear) card.appendChild(element('span', '', option.dataset.schoolYear));
                card.addEventListener('click', function () {
                    if (select.value === option.value) return;
                    $(select).val(option.value).trigger('change');
                });
                groups.get(grade).appendChild(card);
            });
            heading.textContent = selected ? 'Lớp ' + (selected.dataset.className || selected.text) : 'Chưa có lớp học';
            context.textContent = info.label + (selected && selected.dataset.schoolYear ? ' · ' + selected.dataset.schoolYear : '');
            applyFilter();
            list.scrollTop = scrollTop;
            if (focusedId) {
                const card = Array.from(list.querySelectorAll('.teacher-class-card')).find(function (node) { return node.dataset.classId === focusedId; });
                if (card && !card.hidden) card.focus({ preventScroll: true });
            }
            syncing = false;
            updateProgress();
        }
        filter.addEventListener('input', applyFilter);
        filter.addEventListener('keydown', function (event) {
            if (event.key === 'Escape' && !event.isComposing) {
                filter.value = '';
                applyFilter();
            }
        });
        $('#exam-filter-class, #practice-filter-class, #account-filter-class').on('change', sync);
        $('#dashboard-school-year-filter').on('change', sync);
        $('#exam-filter-exam, #practice-filter-topic').on('change', updateProgress);
        $(window).on('hashchange', sync);
        document.addEventListener('itexam:roster-state', function (event) {
            const state = event.detail;
            rosterStates[state.tab] = state;
            updateProgress();
        });
        sync();
        rail.hidden = false;
        document.getElementById('teacher-selected-class').hidden = false;
        document.body.classList.add('teacher-midnight-ready');
    });
})(window.jQuery);
