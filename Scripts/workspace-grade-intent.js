/* Actual manual Workspace Grade client, no storage, no token in URLs.
 * Server is authoritative: only a matched typed Applied receipt is a grade ACK.
 */
(function (root, factory) {
    const api = factory();
    if (typeof module === 'object' && module.exports) module.exports = api;
    else root.itexamWorkspaceGrade = api;
}(typeof window !== 'undefined' ? window : globalThis, function () {
    'use strict';
    const pendingText = 'Chưa xác nhận lưu điểm. Hãy kiểm tra trạng thái hoặc thử lại đúng yêu cầu.';
    const unavailableText = 'Không thể tải trạng thái chấm điểm. Hãy thử tải lại.';
    const reloadText = 'Hãy tải lại điểm hiện tại trước khi thực hiện yêu cầu mới.';
    const guid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
    const revision = /^(0|[1-9][0-9]{0,18})$/;
    const maxRevision = '9223372036854775807';
    const validRevision = value => typeof value === 'string' && revision.test(value) &&
        (value.length < maxRevision.length || value <= maxRevision);
    // Decimal strings only: never coerce a SQL bigint through Number, even when
    // browser BigInt support is unavailable. The only operation is exact +1.
    function nextRevision(value) {
        if (!validRevision(value) || value === maxRevision) return null;
        const digits = value.split('');
        for (let i = digits.length - 1; i >= 0; --i) {
            if (digits[i] !== '9') { digits[i] = '123456789'['012345678'.indexOf(digits[i])]; return digits.join(''); }
            digits[i] = '0';
        }
        return '1' + digits.join('');
    }
    const asText = value => value == null ? '' : String(value);
    const sameNonce = (a, b) => typeof a === 'string' && typeof b === 'string' && a.toLowerCase() === b.toLowerCase();
    const validTicket = data => data && typeof data.ContextToken === 'string' && data.ContextToken.length > 0 &&
        data.ContextToken.length <= 16384 && guid.test(data.RequestId || '');

    function create(practiceId, initialAdapter) {
        let adapter = initialAdapter;
        let mode = 'loading', busy = false, everTyped = false, context = null, frozen = null, values = null;
        let message = '', reloadRequired = false, explicitReload = false;
        let epoch = 0;
        const current = () => adapter && adapter.isCurrent();
        const isUnresolved = () => !!frozen;
        const needsRetention = () => isUnresolved() || busy && everTyped;
        const display = () => {
            if (!current()) return;
            adapter.render({
                mode, busy, message, values,
                canEdit: !busy && (mode === 'ready' || mode === 'legacy'),
                canSave: !busy && (mode === 'ready' || mode === 'legacy' || !!frozen && !reloadRequired),
                canStatus: !busy && !!frozen && !explicitReload,
                canReload: !busy && (reloadRequired || mode === 'blocked' && !frozen),
                frozen: !!frozen
            });
        };
        const request = (name, data) => adapter.send(name, data);
        function matchReceipt(data) {
            return !!frozen && data && data.PracticeId === practiceId && sameNonce(data.RequestId, frozen.requestId) &&
                data.ExpectedGradeRevision === frozen.revision;
        }
        function setBlocked(text) {
            mode = 'blocked'; message = text || unavailableText; reloadRequired = true;
        }
        function loadContext(allowExplicitReload) {
            if (busy || frozen && !(allowExplicitReload && (reloadRequired || explicitReload))) return Promise.resolve(false);
            const reconciling = !!frozen;
            // An explicit reload is itself fallible. Keep the exact frozen request
            // and displayed fields until a successful authoritative context proves
            // what to display/recover. Never abandon it on network/malformed/scope error.
            if (!reconciling) { context = null; reloadRequired = false; explicitReload = false; values = null; }
            const version = ++epoch;
            busy = true; mode = 'loading'; message = 'Đang tải điểm hiện tại...'; display();
            function failed(text) {
                if (reconciling) {
                    mode = 'reload'; reloadRequired = true; explicitReload = true;
                    message = (text || unavailableText) + ' ' + reloadText;
                } else setBlocked(text);
                return false;
            }
            function reconciled() { frozen = null; context = null; reloadRequired = false; explicitReload = false; }
            return Promise.resolve().then(() => request('context', { practiceId })).then(res => {
                if (version !== epoch) return false;
                const data = res && res.IsSuccess && res.Data;
                if (!data) return failed(res && res.Message);
                if (data.Mode === 'Legacy' && !everTyped && !reconciling) {
                    reconciled(); mode = 'legacy'; message = ''; return true;
                }
                if ((data.Mode !== 'Enabled' && data.Mode !== 'Paused') || data.PracticeId !== practiceId ||
                    !validRevision(data.Revision) || !Object.prototype.hasOwnProperty.call(data,'Score') ||
                    !Object.prototype.hasOwnProperty.call(data,'TeacherFeedback') ||
                    (data.Score != null && typeof data.Score !== 'number') ||
                    (data.TeacherFeedback != null && typeof data.TeacherFeedback !== 'string')) {
                    return failed(unavailableText);
                }
                everTyped = true;
                const currentValues = { score: asText(data.Score), feedback: asText(data.TeacherFeedback) };
                if (data.Pending) {
                    const p = data.Pending;
                    if (!validTicket(data) || p.PracticeId !== practiceId || !sameNonce(p.RequestId, data.RequestId) ||
                        !validRevision(p.ExpectedGradeRevision) || (p.Status !== 'Pending' && p.Status !== 'Hold') ||
                        !Object.prototype.hasOwnProperty.call(data,'RequestedScore') ||
                        !Object.prototype.hasOwnProperty.call(data,'RequestedFeedback') ||
                        (data.RequestedScore != null && typeof data.RequestedScore !== 'string') ||
                        (data.RequestedFeedback != null && typeof data.RequestedFeedback !== 'string')) {
                        return failed(unavailableText);
                    }
                    // Reload recovery uses canonical immutable requested values from the durable row.
                    reconciled();
                    frozen = Object.freeze({ practiceId, requestId: data.RequestId, contextToken: data.ContextToken,
                        revision: p.ExpectedGradeRevision, score: asText(data.RequestedScore), teacherFeedback: asText(data.RequestedFeedback) });
                    values = { score: frozen.score, feedback: frozen.teacherFeedback };
                    mode = p.Status === 'Hold' ? 'hold' : 'pending'; message = mode === 'hold' ? 'Chưa xác nhận lưu điểm. ' + (p.Message || pendingText) : p.Message || pendingText;
                    return true;
                }
                if (data.Mode !== 'Enabled' || data.CanEdit !== true || data.IsBlocked || !validTicket(data)) {
                    // A blocked context or token-generation failure may be temporarily
                    // unresolvable. Keep any previous exact request until a valid editable
                    // current context or valid owner recovery is actually returned.
                    if (reconciling) return failed(data.IsBlocked ? 'Bài đang có yêu cầu xử lý khác. Chưa thể chấm điểm.' : 'Chấm điểm đang tạm dừng.');
                    values = currentValues;
                    setBlocked(data.IsBlocked ? 'Bài đang có yêu cầu xử lý khác. Chưa thể chấm điểm.' : 'Chấm điểm đang tạm dừng.');
                    return false;
                }
                if (nextRevision(data.Revision) === null) return failed(unavailableText);
                reconciled(); values = currentValues;
                context = Object.freeze({ requestId: data.RequestId, contextToken: data.ContextToken, revision: data.Revision });
                mode = 'ready'; message = ''; return true;
            }).catch(() => { if (version === epoch) return failed(unavailableText); return false; }).finally(() => {
                if (version === epoch) { busy = false; display(); }
            });
        }

        function perform(kind) {
            if (!frozen || busy || reloadRequired) return Promise.resolve(false);
            const exact = frozen, version = ++epoch;
            busy = true; message = 'Đang kiểm tra yêu cầu...'; display();
            const body = { practiceId, requestId: exact.requestId, contextToken: exact.contextToken };
            if (kind === 'accept') { body.score = exact.score; body.teacherFeedback = exact.teacherFeedback; }
            let applied = null;
            return Promise.resolve().then(() => request(kind, body)).then(res => {
                if (version !== epoch || frozen !== exact) return false;
                const data = res && res.Data;
                if (!matchReceipt(data)) { mode = 'ambiguous'; message = pendingText; return false; }
                if (res.IsSuccess === true && data.IsSuccess === true && data.Status === 'Applied' &&
                    nextRevision(exact.revision) !== null && data.AppliedGradeRevision === nextRevision(exact.revision)) {
                    // Do not populate the displayed grade from a historical receipt.
                    // Adapter refreshes the current grade (Review) or current roster (Dashboard).
                    applied = { message: res.Message || data.Message, practiceId, requestId: exact.requestId };
                    frozen = null; context = null; values = null; mode = 'applied'; message = applied.message || 'Đã xác nhận lưu điểm.';
                    return true;
                }
                if (data.ReloadRequired === true || data.DefinitiveNoIntent === true && data.Status === 'Rejected') {
                    // Do not auto-mint a new token or release frozen values. Explicit reload
                    // reconciles current grade and any durable pending request.
                    reloadRequired = true; explicitReload = true; mode = 'reload';
                    message = (data.Message || res.Message || '') + ' ' + reloadText; return false;
                }
                mode = data.Status === 'Hold' ? 'hold' : data.Status === 'Pending' ? 'pending' : 'ambiguous';
                message = mode === 'ambiguous' ? pendingText : mode === 'hold' ? 'Chưa xác nhận lưu điểm. ' + (data.Message || res.Message || pendingText) : data.Message || res.Message || pendingText;
                return false;
            }).catch(() => {
                if (version === epoch && frozen === exact) { mode = 'ambiguous'; message = pendingText; }
                return false;
            }).finally(() => {
                if (version !== epoch) return;
                busy = false; display();
                if (applied && current()) adapter.applied(applied);
            });
        }
        return {
            attach(next) { adapter = next; display(); },
            start() { return loadContext(false); },
            reload() { return loadContext(true); },
            save(score, feedback) {
                if (mode === 'legacy' || busy || reloadRequired) return Promise.resolve(false);
                if (!frozen) {
                    if (mode !== 'ready' || !context) return Promise.resolve(false);
                    frozen = Object.freeze({ practiceId, requestId: context.requestId, contextToken: context.contextToken,
                        revision: context.revision, score: asText(score), teacherFeedback: asText(feedback) });
                    values = { score: frozen.score, feedback: frozen.teacherFeedback };
                }
                mode = 'pending'; return perform('accept');
            },
            status() { return perform('status'); },
            isLegacy() { return mode === 'legacy'; },
            isBusy() { return busy; },
            needsRetention,
            isUnresolved,
            // Only current in-memory state, never a persistence or draft export.
            state() { return { mode, busy, unresolved: !!frozen }; }
        };
    }
    return { create };
}));
