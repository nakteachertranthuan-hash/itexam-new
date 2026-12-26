(function (root) {
    'use strict';

    // This formatter accepts only an explicit instant (new ISO UTC or the legacy MVC
    // epoch wire value). Never guess the time zone of a plain/local date string.
    function format(raw) {
        if (typeof raw !== 'string' || !raw) return '';
        const mvc = /^\/Date\((-?\d+)\)\/$/.exec(raw);
        let date;
        if (mvc) {
            const milliseconds = Number(mvc[1]);
            if (!Number.isSafeInteger(milliseconds)) return '';
            date = new Date(milliseconds);
        } else {
            if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/.test(raw)) return '';
            date = new Date(raw);
        }
        if (isNaN(date.getTime())) return '';
        return date.toLocaleString('vi-VN', {
            timeZone: 'Asia/Ho_Chi_Minh',
            day: '2-digit', month: '2-digit', year: 'numeric', hour: '2-digit', minute: '2-digit'
        });
    }
    const api = { format: format };
    if (typeof module === 'object' && module.exports) module.exports = api;
    else root.itexamLessonNoteTime = api;
})(typeof window !== 'undefined' ? window : globalThis);
