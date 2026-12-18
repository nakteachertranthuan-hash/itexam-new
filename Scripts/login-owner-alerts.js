(function () {
    const container = document.getElementById('login-owner-alerts');
    const token = document.querySelector('#global-logout-form input[name="__RequestVerificationToken"]');
    if (!container || !token) return;
    const teacherList = document.getElementById('teacher-login-requests');
    const unreadBadge = document.getElementById('teacher-login-unread');
    const readKey = 'itexam.loginHelp.read.' + container.dataset.userId;
    const clock = new Intl.DateTimeFormat('vi-VN', { hour: '2-digit', minute: '2-digit', timeZone: 'Asia/Ho_Chi_Minh' });
    const exam = document.querySelector('[data-session-resume]:not([data-session-resume=""])');
    const activityIntervalMs = 60000;
    let activityVersion = 0;
    let reportedActivity = 0;
    let lastActivityPing = -Infinity;
    let currentId = null;
    let pendingFetch = null;
    let refreshQueued = false;
    let connection = null;
    let reconnectTimer = null;
    let reconnectDelay = 1000;
    let signedOut = false;
    let read = new Set();
    try { read = new Set(JSON.parse(sessionStorage.getItem(readKey) || '[]')); } catch (error) {}

    function post(url, fields, recoverExpiredForm = true) {
        const body = new URLSearchParams(fields);
        body.set('__RequestVerificationToken', token.value);
        return fetch(url, { method: 'POST', body: body, headers: { Accept: 'application/json' }, recoverExpiredForm }).then(function (response) {
            if (!response.ok) throw new Error('Request failed');
            return response.json();
        });
    }

    function render(notice) {
        const id = notice ? notice.id : null;
        if (currentId === id) return;
        currentId = id;
        container.textContent = '';
        if (!notice) return;
        const box = document.createElement('div');
        box.className = 'alert alert-warning';
        const text = document.createElement('p');
        const time = clock.format(new Date(notice.createdAt));
        text.textContent = 'Có yêu cầu đăng nhập tài khoản của em từ một máy khác lúc ' + time + '. Có phải em đang chuyển máy không?';
        const details = document.createElement('p');
        details.className = 'small text-break';
        details.textContent = [notice.ip && 'IP: ' + notice.ip, notice.device && 'Thiết bị: ' + notice.device]
            .filter(Boolean).join(' · ');
        const message = document.createElement('p');
        message.setAttribute('role', 'status');
        message.className = 'small mb-0 mt-2';
        const buttons = [true, false].map(function (approve) {
            const button = document.createElement('button');
            button.type = 'button';
            button.className = approve ? 'btn btn-sm btn-primary me-2' : 'btn btn-sm btn-outline-danger';
            button.textContent = approve ? 'Đúng, chuyển máy' : 'Không phải em';
            button.addEventListener('click', function () {
                buttons.forEach(function (b) { b.disabled = true; });
                post(container.dataset.decide, { id: id, approve: approve }).then(function (result) {
                    if (!result.IsSuccess) message.textContent = result.Message;
                    else {
                        render(null);
                        if (!approve) showPasswordAdvice();
                    }
                    refresh();
                }).catch(function () {
                    message.textContent = 'Không thể kết nối. Vui lòng thử lại.';
                }).finally(function () {
                    buttons.forEach(function (b) { b.disabled = false; });
                });
            });
            return button;
        });
        box.append(text, details, buttons[0], buttons[1], message);
        container.appendChild(box);
    }

    function showPasswordAdvice() {
        const advice = document.createElement('p');
        advice.className = 'alert alert-info';
        advice.textContent = 'Đã từ chối yêu cầu. Nếu em không nhận ra lần đăng nhập này, hãy ';
        if (container.dataset.profile) {
            const link = document.createElement('a');
            link.href = container.dataset.profile;
            link.textContent = 'đổi mật khẩu';
            advice.append(link, '.');
        } else {
            advice.textContent += 'đổi mật khẩu.';
        }
        container.appendChild(advice);
    }

    function renderTeacherNotices(notices) {
        if (!teacherList) return;
        teacherList.replaceChildren();
        const ids = new Set(notices.map(function (n) { return n.id; }));
        read = new Set(Array.from(read).filter(function (id) { return ids.has(id); }));
        function updateUnread() {
            const count = notices.filter(function (n) { return !read.has(n.id); }).length;
            unreadBadge.textContent = count;
            unreadBadge.hidden = count === 0;
            try { sessionStorage.setItem(readKey, JSON.stringify(Array.from(read))); } catch (error) {}
        }
        updateUnread();
        if (notices.length === 0) {
            const empty = document.createElement('p');
            empty.className = 'dropdown-item-text mb-0';
            empty.textContent = 'Không có yêu cầu đang chờ.';
            teacherList.appendChild(empty);
        }
        notices.forEach(function (notice) {
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'dropdown-item text-wrap' + (read.has(notice.id) ? '' : ' fw-bold');
            button.textContent = [notice.fullName, notice.className, clock.format(new Date(notice.createdAt))].join(' · ');
            button.addEventListener('click', function () {
                read.add(notice.id);
                button.classList.remove('fw-bold');
                updateUnread();
                openTeacherNotice(notice);
            });
            teacherList.appendChild(button);
        });
    }

    function openTeacherNotice(notice) {
        const info = document.createElement('div');
        info.className = 'text-start text-break';
        [
            'Học sinh: ' + notice.fullName + ' · Tài khoản: ' + notice.username,
            'Lớp: ' + notice.className + ' · Gửi lúc: ' + clock.format(new Date(notice.createdAt)),
            'Thiết bị: ' + (notice.device || 'Không rõ'),
            'IP: ' + (notice.ip || 'Không rõ'),
            'Thầy/cô chỉ hủy phiên sau khi đã xác minh đúng học sinh.'
        ].forEach(function (line) {
            const row = document.createElement('p');
            row.textContent = line;
            info.appendChild(row);
        });
        Swal.fire({
            title: 'Yêu cầu hủy phiên đăng nhập',
            html: info,
            showDenyButton: true,
            showCancelButton: true,
            confirmButtonText: 'Hủy phiên cũ',
            denyButtonText: 'Từ chối',
            cancelButtonText: 'Để sau'
        }).then(function (action) {
            if (!action.isConfirmed && !action.isDenied) return;
            post(container.dataset.teacherDecide, { requestId: notice.id, endSession: action.isConfirmed })
                .then(function (result) {
                    Swal.fire({ text: result.Message, icon: result.IsSuccess ? 'success' : 'error' });
                }).catch(function () {
                    Swal.fire({ text: 'Không thể kết nối. Vui lòng thử lại.', icon: 'error' });
                }).finally(refresh);
        });
    }

    function refresh() {
        if (signedOut) return Promise.resolve(null);
        if (pendingFetch) {
            refreshQueued = true;
            return pendingFetch;
        }
        let fields;
        const version = activityVersion;
        const now = performance.now();
        if (now - lastActivityPing >= activityIntervalMs && (exam || version !== reportedActivity)) {
            fields = exam ? { examAttemptId: exam.dataset.sessionExamAttempt } : { userActivity: 'true' };
            lastActivityPing = now;
        }
        pendingFetch = post(container.dataset.ping, fields, false).then(function (data) {
            if (data.active === false) {
                signedOut = true;
                if (connection) connection.stop();
                render(null);
                const login = new URL(container.dataset.login, window.location.href);
                login.searchParams.set('returnUrl', exam ? exam.dataset.sessionResume :
                    window.location.pathname + window.location.search + window.location.hash);
                window.location.replace(login.href);
                return null;
            }
            if (data.active !== true) return null;
            if (fields) reportedActivity = version;
            render(data.notices[0]);
            renderTeacherNotices(data.teacherNotices);
            return data.ticket;
        }).catch(function () {
            return null;
        }).finally(function () {
            pendingFetch = null;
            if (refreshQueued) {
                refreshQueued = false;
                refresh();
            }
        });
        return pendingFetch;
    }

    function scheduleReconnect() {
        if (signedOut || connection || reconnectTimer || !window.jQuery || !jQuery.hubConnection) return;
        reconnectTimer = setTimeout(function () {
            refresh().then(function (ticket) {
                reconnectTimer = null;
                if (ticket) connect(ticket);
                else scheduleReconnect();
            });
        }, reconnectDelay);
        reconnectDelay = Math.min(30000, reconnectDelay * 2);
    }

    function connect(ticket) {
        if (signedOut || connection || !ticket || !window.jQuery || !jQuery.hubConnection) return;
        const hub = jQuery.hubConnection(container.dataset.hub, { useDefaultPath: false, qs: { ticket: ticket } });
        connection = hub;
        hub.createHubProxy('loginAlerts').on('alertsChanged', refresh);
        hub.reconnecting(function () { hub.stop(); });
        function retry() {
            if (connection !== hub) return;
            connection = null;
            scheduleReconnect();
        }
        hub.disconnected(retry);
        hub.start().done(function () {
            reconnectDelay = 1000;
            refresh();
        }).fail(retry);
    }

    function onResume() {
        refresh().then(function (ticket) {
            if (!connection && ticket) connect(ticket);
        });
    }

    document.addEventListener('visibilitychange', function () {
        if (!document.hidden) onResume();
    });
    window.addEventListener('online', onResume);
    if (!exam) {
        ['keydown', 'click', 'wheel', 'touchmove', 'scroll', 'input'].forEach(function (name) {
            document.addEventListener(name, function (event) {
                if (!event.isTrusted || document.hidden) return;
                activityVersion++;
                if (performance.now() - lastActivityPing >= activityIntervalMs) refresh();
            }, { capture: true, passive: true });
        });
    }
    setInterval(function () {
        if (!signedOut && (exam || (!document.hidden && activityVersion !== reportedActivity))) refresh();
    }, activityIntervalMs);
    connect(container.dataset.ticket);
    refresh();
})();
