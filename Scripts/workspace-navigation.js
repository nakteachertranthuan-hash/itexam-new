(function () {
    'use strict';
    const sidebar = document.getElementById('workspace-sidebar');
    if (!sidebar) return;
    const body = document.body;
    const toggle = document.getElementById('workspace-menu-toggle');
    const close = document.getElementById('workspace-drawer-close');
    const backdrop = document.getElementById('workspace-backdrop');
    const focusToggle = document.getElementById('workspace-focus-toggle');
    const submenuToggles = document.querySelectorAll('.workspace-submenu-toggle, .exam-result-actions-toggle');
    const midnight = body.classList.contains('workspace-midnight');
    const mobile = window.matchMedia('(max-width: 991.98px)');
    const storageKey = 'itexam.workspace.sidebarCollapsed';
    let collapsed = window.matchMedia('(max-width: 1199.98px)').matches;
    let drawerOpen = false;
    let focused = false;
    let openGroup = null;
    let restoringSubmenuFocus = false;
    try {
        const saved = localStorage.getItem(storageKey);
        if (saved !== null) collapsed = saved === 'true';
    } catch (error) { /* Navigation must also work with storage disabled. */ }

    function isCollapsedSidebar() {
        return collapsed && !mobile.matches && !midnight;
    }

    function canOpen(entry) {
        if (!entry.isNavigation) return !drawerOpen;
        return !sidebar.inert && (midnight || isCollapsedSidebar());
    }

    function dismissOutsideSubmenu(event) {
        // Inline drawer links must stay in place from press and focus through click.
        if (openGroup && !drawerOpen && !openGroup.group.contains(event.target)) closeSubmenu();
    }

    function closeSubmenu(restoreFocus) {
        if (!openGroup) return;
        const entry = openGroup;
        const {group, submenu, submenuToggle} = entry;
        const hadFocus = submenu.contains(document.activeElement);
        openGroup = null;
        group.classList.remove('is-submenu-open');
        submenuToggle.setAttribute('aria-expanded', 'false');
        if ((restoreFocus || hadFocus) && canOpen(entry)) {
            restoringSubmenuFocus = true;
            submenuToggle.focus();
            restoringSubmenuFocus = false;
        }
    }

    function openSubmenu(entry, pin, focusFirst) {
        if (!canOpen(entry)) return;
        if (openGroup !== entry) {
            closeSubmenu();
            openGroup = entry;
            entry.pinned = false;
        }
        const {group, submenu, submenuToggle} = entry;
        entry.pinned = entry.pinned || pin;
        group.classList.add('is-submenu-open');
        submenuToggle.setAttribute('aria-expanded', 'true');
        if (entry.isNavigation && isCollapsedSidebar()) {
            const anchor = submenuToggle.getBoundingClientRect();
            group.style.setProperty('--workspace-submenu-trigger-top', anchor.top + 'px');
            group.style.setProperty('--workspace-submenu-trigger-right', anchor.right + 'px');
            group.style.setProperty('--workspace-submenu-trigger-height', anchor.height + 'px');
            const top = Math.min(anchor.top, window.innerHeight - submenu.offsetHeight - 8);
            submenu.style.top = Math.max(8, top) + 'px';
        }
        if (focusFirst) {
            const first = submenu.querySelector('a[href], button:not([disabled])');
            if (first) first.focus();
        }
    }

    function render() {
        const sidebarHidden = mobile.matches ? !drawerOpen : focused;
        body.classList.toggle('workspace-collapsed', collapsed);
        body.classList.toggle('workspace-drawer-open', mobile.matches && drawerOpen);
        body.classList.toggle('workspace-focus', !mobile.matches && focused);
        sidebar.inert = sidebarHidden;
        sidebar.setAttribute('aria-hidden', String(sidebarHidden));
        if (mobile.matches && drawerOpen) {
            sidebar.setAttribute('role', 'dialog');
            sidebar.setAttribute('aria-modal', 'true');
        } else {
            sidebar.removeAttribute('role');
            sidebar.removeAttribute('aria-modal');
        }
        backdrop.hidden = !(mobile.matches && drawerOpen);
        ['workspace-main', 'login-owner-alerts'].forEach(function (id) {
            const element = document.getElementById(id);
            if (element) element.inert = mobile.matches && drawerOpen;
        });
        document.querySelectorAll('.workspace-topbar-actions, .workspace-footer, .workspace-notice').forEach(function (element) {
            element.inert = mobile.matches && drawerOpen;
        });
        toggle.setAttribute('aria-expanded', String(mobile.matches ? drawerOpen : !collapsed && !focused));
        const label = mobile.matches ? (drawerOpen ? 'Đóng menu' : 'Mở menu') : focused || collapsed ? 'Mở rộng menu' : 'Thu gọn menu';
        toggle.setAttribute('aria-label', label);
        toggle.title = label;
        focusToggle.setAttribute('aria-pressed', String(focused));
        focusToggle.setAttribute('aria-label', focused ? 'Thoát chế độ tập trung' : 'Chế độ tập trung');
        focusToggle.title = focusToggle.getAttribute('aria-label');
        closeSubmenu();
        if (!midnight && !isCollapsedSidebar() && !sidebarHidden && document.activeElement.matches('.workspace-submenu-toggle')) {
            document.activeElement.parentElement.querySelector('a.workspace-link').focus();
        }
    }

    function setDrawer(open, restoreFocus) {
        drawerOpen = open;
        render();
        if (open) close.focus();
        else if (restoreFocus) toggle.focus();
    }

    toggle.addEventListener('click', function () {
        if (mobile.matches) {
            setDrawer(!drawerOpen, false);
        } else {
            if (focused) { focused = false; collapsed = false; }
            else collapsed = !collapsed;
            try { localStorage.setItem(storageKey, String(collapsed)); } catch (error) {}
            render();
            window.dispatchEvent(new Event('resize'));
        }
    });
    close.addEventListener('click', function () { setDrawer(false, true); });
    backdrop.addEventListener('click', function () { setDrawer(false, true); });
    focusToggle.addEventListener('click', function () {
        focused = !focused;
        render();
        window.dispatchEvent(new Event('resize'));
    });
    sidebar.querySelectorAll('a').forEach(function (link) {
        link.addEventListener('click', function () {
            if (mobile.matches) setDrawer(false, true);
        });
    });

    document.addEventListener('keydown', function (event) {
        if (event.key === 'Escape' && openGroup) {
            event.preventDefault();
            closeSubmenu(true);
        } else if (event.key === 'Escape' && drawerOpen) {
            event.preventDefault();
            setDrawer(false, true);
        } else if (event.key === 'Escape' && focused && !event.defaultPrevented) {
            focused = false;
            render();
            focusToggle.focus();
        } else if (event.key === 'Tab' && mobile.matches && drawerOpen) {
            const elements = Array.from(sidebar.querySelectorAll('a[href], button:not([disabled])'))
                .filter(function (element) { return element.getClientRects().length > 0; });
            const first = elements[0];
            const last = elements[elements.length - 1];
            if (event.shiftKey && (document.activeElement === first || !sidebar.contains(document.activeElement))) {
                event.preventDefault(); last.focus();
            } else if (!event.shiftKey && (document.activeElement === last || !sidebar.contains(document.activeElement))) {
                event.preventDefault(); first.focus();
            }
        }
    });
    document.addEventListener('focusin', function (event) {
        dismissOutsideSubmenu(event);
        if (mobile.matches && drawerOpen && !sidebar.contains(event.target)) close.focus();
    });
    function resetForViewport() {
        const restoreFocus = sidebar.contains(document.activeElement) && mobile.matches;
        drawerOpen = false;
        focused = false;
        render();
        if (restoreFocus) toggle.focus();
    }
    if (mobile.addEventListener) mobile.addEventListener('change', resetForViewport);
    else mobile.addListener(resetForViewport);
    window.addEventListener('pageshow', resetForViewport);

    submenuToggles.forEach(function (submenuToggle) {
        const submenu = document.getElementById(submenuToggle.getAttribute('aria-controls'));
        const group = submenuToggle.parentElement;
        const entry = {group, submenu, submenuToggle, pinned: false, isNavigation: sidebar.contains(group)};
        if (!entry.isNavigation) {
            submenuToggle.addEventListener('focus', function (event) {
                if (!restoringSubmenuFocus && submenuToggle.matches(':focus-visible') && !group.contains(event.relatedTarget)) openSubmenu(entry, false, false);
            });
        }
        submenuToggle.addEventListener('click', function (event) {
            if (openGroup === entry && entry.pinned) closeSubmenu(true);
            else openSubmenu(entry, true, event.detail === 0);
        });
        submenuToggle.addEventListener('keydown', function (event) {
            if (event.key === 'ArrowDown' && canOpen(entry)) {
                event.preventDefault();
                openSubmenu(entry, true, true);
            }
        });
        group.addEventListener('pointerenter', function (event) {
            if (event.pointerType === 'mouse' && !(entry.isNavigation && mobile.matches)) openSubmenu(entry, false, false);
        });
        group.addEventListener('pointerleave', function () {
            if (openGroup === entry && !entry.pinned && !group.contains(document.activeElement)) closeSubmenu();
        });
        submenu.querySelectorAll('a[href]').forEach(function (item) {
            item.addEventListener('click', function () {
                if (openGroup === entry) closeSubmenu();
            });
        });
    });
    document.addEventListener('pointerdown', dismissOutsideSubmenu);
    sidebar.querySelector('.workspace-menu').addEventListener('scroll', function () {
        if (isCollapsedSidebar() && openGroup && openGroup.isNavigation) closeSubmenu();
    });
    window.addEventListener('resize', function () { closeSubmenu(); });

    function updateDashboardLink() {
        const links = sidebar.querySelectorAll('[data-dashboard-tab]');
        const dashboard = document.querySelector('.teacher-dashboard-page');
        const tab = window.location.hash.slice(1) || 'exams';
        links.forEach(function (link) {
            const active = !!dashboard && link.dataset.dashboardTab === tab;
            link.classList.toggle('is-active', active);
            if (active) link.setAttribute('aria-current', 'page');
            else link.removeAttribute('aria-current');
        });
    }
    window.addEventListener('hashchange', updateDashboardLink);
    updateDashboardLink();

    const examTabs = document.getElementById('teacherExamTabs');
    if (examTabs) {
        const links = sidebar.querySelectorAll('[data-teacher-exam-tab]');
        const tabs = Array.from(examTabs.querySelectorAll('[role="tab"]'));

        function updateExamLinks() {
            const active = examTabs.querySelector('[role="tab"].active');
            links.forEach(function (link) {
                const current = !!active && active.id === 'tab-' + link.dataset.teacherExamTab;
                link.classList.toggle('is-active', current);
                if (current) link.setAttribute('aria-current', 'page');
                else link.removeAttribute('aria-current');
            });
        }

        function openExamTabFromHash() {
            const tab = tabs.find(function (button) { return 'tab-' + window.location.hash.slice(1) === button.id; }) || tabs[0];
            bootstrap.Tab.getOrCreateInstance(tab).show();
            updateExamLinks();
        }

        examTabs.addEventListener('shown.bs.tab', function (event) {
            const hash = '#' + event.target.id.slice(4);
            if (window.location.hash !== hash) {
                const url = new URL(window.location.href);
                url.hash = hash;
                history.replaceState(history.state, '', url);
            }
            updateExamLinks();
        });
        window.addEventListener('hashchange', openExamTabFromHash);
        document.addEventListener('DOMContentLoaded', openExamTabFromHash);
    }
    render();
}());
