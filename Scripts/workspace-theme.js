(function () {
    'use strict';
    const root = document.documentElement;
    if (!root.dataset.workspaceStyle || root.dataset.workspaceStyle === 'classic') return;
    const key = 'itexam.workspace.theme';
    let media = null;
    let preference = null;
    try { media = window.matchMedia('(prefers-color-scheme: dark)'); } catch (_) { /* Light fallback. */ }
    try {
        const saved = localStorage.getItem(key);
        if (saved === 'light' || saved === 'dark') preference = saved;
    } catch (_) { /* Private browsing still has a working switch. */ }

    function apply(theme) {
        root.dataset.theme = theme;
        const button = document.getElementById('workspace-theme-toggle');
        if (!button) return;
        button.setAttribute('aria-checked', String(theme === 'dark'));
        button.title = theme === 'dark' ? 'Chuyển sang giao diện sáng' : 'Chuyển sang giao diện tối';
    }
    function systemTheme() { return media && media.matches ? 'dark' : 'light'; }
    // This script is intentionally in <head>, before styles, to avoid a light flash.
    apply(preference || systemTheme());
    document.addEventListener('DOMContentLoaded', function () {
        apply(root.dataset.theme);
        const button = document.getElementById('workspace-theme-toggle');
        if (!button) return;
        button.addEventListener('click', function () {
            preference = root.dataset.theme === 'dark' ? 'light' : 'dark';
            apply(preference);
            try { localStorage.setItem(key, preference); } catch (_) { /* Session-only theme. */ }
        });
    });
    function onSystemChange() { if (!preference) apply(systemTheme()); }
    if (media && media.addEventListener) media.addEventListener('change', onSystemChange);
    else if (media && media.addListener) media.addListener(onSystemChange);
    window.addEventListener('storage', function (event) {
        if (event.key !== key && event.key !== null) return;
        preference = event.newValue === 'light' || event.newValue === 'dark' ? event.newValue : null;
        apply(preference || systemTheme());
    });
})();
