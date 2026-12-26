(function ($) {
    'use strict';

    var api = new CustomFetch({
        credentials: 'same-origin',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    });
    var marker = document.getElementById('importUsersModal');
    if (!marker) return;
    var mode = marker.dataset.importMode;
    function blockedModal() {
        $('#btn-import-preview, #btn-import-execute, #btn-import-retry-progress, #btn-import-check-unknown, #btn-import-cancel, #btn-import-download-codes, #btn-import-download-template, #import-users-file').prop('disabled', true);
        $('#import-users-summary').text('Giao diện nhập Excel chưa đồng bộ hoặc đang tạm dừng. Vui lòng tải lại trang.');
        function openBlocked() { bootstrap.Modal.getOrCreateInstance(marker).show(); }
        $(document).on('click', '#importUsersModal [data-import-close]', function () {
            bootstrap.Modal.getOrCreateInstance(marker).hide();
        });
        window.AdminImportUsersModal = { open: openBlocked };
        if (marker.dataset.restoreOnly !== 'true') openBlocked();
    }
    if (marker.dataset.importUiVersion !== '3' ||
        String($('#btn-open-import-users').data('import-ui-version')) !== '3' ||
        !/^(legacy-v2|durable-v1|durable-paused-v1)$/.test(mode)) {
        blockedModal(); return;
    }
    if (mode !== 'legacy-v2') { runDurableImport(marker, mode); return; }

    var lastCodesWorkbook = null;
    var previewedFile = null;
    var previewedDestination = null;
    var legacyPreviewGeneration = 0, legacyConfirming = false;
    var importing = false;
    var importId = null;
    var previewTotal = 0;
    var resultReady = false;
    var codesDownloaded = false;
    var explicitClose = false;
    var modal = modalEl();
    if (!modal) return;
    var restoreOnly = modal.dataset.restoreOnly === 'true';
    var storageKey = $('#btn-open-import-users').data('import-storage-key');

    function modalEl() { return document.getElementById('importUsersModal'); }
    function readImportId() {
        try { return window.sessionStorage.getItem(storageKey); }
        catch (err) { return null; }
    }
    function saveImportId(id) {
        try {
            if (id) window.sessionStorage.setItem(storageKey, id);
            else window.sessionStorage.removeItem(storageKey);
        } catch (err) {
        }
    }

    function showModal() {
        restoreOnly = false;
        bootstrap.Modal.getOrCreateInstance(modalEl()).show();
    }

    function markImportRunning() {
        importing = true;
        $('#btn-import-execute, #btn-import-preview, #import-users-file').prop('disabled', true);
        $('#import-users-progress-bar').removeAttr('value');
        $('#import-users-progress').removeClass('d-none');
    }

    function closeResult() {
        if (!resultReady) return;
        resultReady = false;
        saveImportId(null);
        resetState();
        setSummary('');
        renderRows([]);
    }

    function confirmDiscardCodes(action) {
        if (!lastCodesWorkbook || codesDownloaded) { action(); return; }
        Swal.fire({
            icon: 'warning',
            text: 'Bạn chưa tải danh sách mã kích hoạt. Nếu tiếp tục, bạn sẽ mất kết quả nhập này.',
            showCancelButton: true,
            confirmButtonText: 'Tiếp tục',
            cancelButtonText: 'Quay lại'
        }).then(function (choice) {
            if (choice.isConfirmed) action();
        });
    }

    function requestClose() {
        confirmDiscardCodes(function () {
            explicitClose = true;
            bootstrap.Modal.getOrCreateInstance(modalEl()).hide();
            explicitClose = false;
        });
    }

    function getToken() {
        return $('#admin-manage-token-form input[name="__RequestVerificationToken"]').val();
    }
    function getSchoolId() { return $('#global-school-selector').val() || ''; }
    function getSchoolYear() { return ($('#global-school-year').val() || '').trim(); }
    function selectedFile() {
        var input = document.getElementById('import-users-file');
        return input && input.files && input.files.length ? input.files[0] : null;
    }

    function buildForm(file) {
        var fd = new FormData();
        fd.append('__RequestVerificationToken', getToken());
        fd.append('file', file);
        fd.append('schoolId', getSchoolId());
        fd.append('schoolYear', getSchoolYear());
        return fd;
    }

    function setSummary(text, cls) {
        $('#import-users-summary').attr('class', 'small mb-2 ' + (cls || '')).text(text || '');
    }

    function renderRows(rows) {
        var $body = $('#import-users-rows').empty();
        if (!rows || !rows.length) {
            $body.append($('<tr>').append($('<td colspan="7" class="text-center text-muted py-3">').text('Không có dòng nào.')));
            return;
        }
        rows.forEach(function (r) {
            var cls = r.Status === 'error' ? 'table-danger' : (r.Status === 'created' ? 'table-success' : '');
            var label = r.Status === 'error' ? 'Lỗi' : (r.Status === 'created' ? 'Đã hoàn thành' : 'Hợp lệ');
            var $status = $('<td>').append($('<span class="fw-semibold">').text(label));
            if (r.Status === 'error') {
                $status.append($('<div class="text-danger small">').text(r.Message || ''));
            }
            $body.append($('<tr>').addClass(cls)
                .append($('<td>').text(r.RowNumber))
                .append($('<td>').text(r.Role || ''))
                .append($('<td>').text(r.Username || ''))
                .append($('<td>').text(r.FullName || ''))
                .append($('<td>').text(r.ClassOrSubject || ''))
                .append($('<td class="font-monospace">').text(r.ActivationCode || ''))
                .append($status));
        });
    }

    function fail(message) {
        Swal.fire({ icon: 'error', text: message || 'Có lỗi xảy ra. Vui lòng thử lại.' });
    }

    function requestError(err, status) {
        if (err && err.data && err.data.Message) return err.data.Message;
        if (status === 401 || status === 403) return 'Phiên đăng nhập đã hết hạn hoặc bạn không có quyền nhập tài khoản.';
        if (status === 413) return 'Tệp vượt quá dung lượng tải lên cho phép.';
        if (status === 504 || status === 524) return 'Máy chủ phản hồi quá thời gian chờ (HTTP ' + status + ').';
        if (status === 'NETWORK_ERROR') return 'Mất kết nối với máy chủ.';
        return 'Không nhận được phản hồi hợp lệ từ máy chủ (HTTP ' + status + ').';
    }

    function destinationKey() { return getSchoolId() + '|' + getSchoolYear(); }

    function resetState() {
        if (importing || resultReady) return;
        ++legacyPreviewGeneration;
        lastCodesWorkbook = null;
        previewedFile = null;
        previewedDestination = null;
        previewTotal = 0;
        $('#btn-import-execute').prop('disabled', true);
        $('#import-users-codes-box').addClass('d-none');
        $('#import-users-progress').addClass('d-none');
    }

    function preview() {
        confirmDiscardCodes(previewFile);
    }

    function previewFile() {
        if (!getSchoolYear()) { fail('Vui lòng chọn năm học trước khi nhập tài khoản.'); return; }
        var file = selectedFile();
        if (!file) { fail('Vui lòng chọn tệp Excel (.xlsx).'); return; }
        var $btn = $('#btn-import-preview');
        closeResult();
        resetState();
        var requestedDestination = destinationKey(), generation = legacyPreviewGeneration;
        api.post($btn.data('url'), buildForm(file), {
            beforeSend: function () { $btn.prop('disabled', true); setSummary('Đang đọc tệp...', 'text-muted'); },
            success: function (res) {
                if (generation !== legacyPreviewGeneration || file !== selectedFile() || requestedDestination !== destinationKey()) return;
                if (!res || !res.IsSuccess) { setSummary(''); renderRows([]); fail(res && res.Message); return; }
                renderRows(res.Data.Rows);
                setSummary(res.Message, res.Data.ErrorRows ? 'text-danger fw-semibold' : 'text-success fw-semibold');
                if (res.Data.ValidRows > 0) {
                    previewedFile = file;
                    previewedDestination = requestedDestination;
                    previewTotal = res.Data.TotalRows;
                    $('#btn-import-execute').prop('disabled', false);
                }
            },
            error: function (err, status) { setSummary(''); fail(requestError(err, status)); },
            complete: function () { $btn.prop('disabled', false); }
        });
    }

    function finishImport(result) {
        importing = false;
        importId = null;
        previewedFile = null;
        previewedDestination = null;
        $('#btn-import-preview, #import-users-file').prop('disabled', false);
        $('#btn-import-retry-progress').addClass('d-none');
        $('#import-users-progress').addClass('d-none');
        if (result.Data) {
            renderRows(result.Data.Rows);
            lastCodesWorkbook = result.Data.ActivationCodesXlsxBase64 || null;
            codesDownloaded = false;
            $('#import-users-codes-box').toggleClass('d-none', !result.Data.CreatedRows);
            $('#btn-import-download-codes').toggleClass('d-none', !lastCodesWorkbook);
            if (result.Data.CreatedRows && typeof window.AdminManageRefreshAfterImport === 'function') {
                window.AdminManageRefreshAfterImport();
            }
        } else {
            renderRows([]);
        }
        setSummary(result.Message, !result.IsSuccess || result.Data.ErrorRows ? 'text-danger fw-semibold' : 'text-success fw-semibold');
    }

    function pollImport(failures) {
        var url = $('#btn-import-execute').data('progress-url');
        if (!url) {
            finishImport({ IsSuccess: false, Message: 'Giao diện nhập Excel chưa được cập nhật. Vui lòng tải lại trang để xem tiến độ.' });
            return;
        }
        var controller = new AbortController();
        var timeout = setTimeout(function () { controller.abort(); }, 15000);
        api.get(url + '?id=' + encodeURIComponent(importId), {
            signal: controller.signal,
            success: function (res, status, response) {
                if (!res || typeof res.IsSuccess !== 'boolean') {
                    if (response.redirected) {
                        finishImport({ IsSuccess: false, Message: requestError(null, 401) +
                            ' Hãy kiểm tra danh sách tài khoản trước khi thử lại.' });
                        return;
                    }
                    reconnect('Không nhận được tiến độ từ máy chủ. (HTTP ' + response.status + ')');
                    return;
                }
                if (!res.IsSuccess) {
                    saveImportId(null);
                    finishImport(res);
                    return;
                }
                if (restoreOnly) showModal();
                var progress = res.Data;
                if (progress.Result) {
                    resultReady = true;
                    finishImport(progress.Result);
                    return;
                }
                var total = progress.Total || previewTotal;
                var bar = document.getElementById('import-users-progress-bar');
                bar.max = total || 1;
                if (progress.Total) bar.value = progress.Processed;
                else bar.removeAttribute('value');
                var phase = !progress.Total ? 'Đang kiểm tra lại tệp. ' :
                    (progress.Processed === total ? 'Đang chuẩn bị kết quả. ' : '');
                setSummary(phase + 'Đã xử lý ' + progress.Processed + '/' + total + ' dòng · Đã tạo ' +
                    progress.Created + ' · Lỗi ' + progress.Errors, 'text-muted');
                setTimeout(function () { pollImport(0); }, 1500);
            },
            error: function (err, status) {
                if (status === 401 || status === 403) {
                    finishImport({ IsSuccess: false, Message: requestError(err, status) +
                        ' Hãy kiểm tra danh sách tài khoản trước khi thử lại.' });
                    return;
                }
                reconnect(controller.signal.aborted ? 'Quá thời gian chờ phản hồi tiến độ.' : requestError(err, status));
            },
            complete: function () { clearTimeout(timeout); }
        });

        function reconnect(message) {
            if (failures < 4) {
                setSummary(message + ' Đang kết nối lại để xem tiến độ...', 'text-warning');
                setTimeout(function () { pollImport(failures + 1); }, 3000);
            } else {
                setSummary(message + ' Lượt nhập có thể vẫn đang chạy.', 'text-warning');
                $('#btn-import-retry-progress').removeClass('d-none');
            }
        }
    }

    function execute() {
        if (importing || legacyConfirming) return;
        if (!getSchoolYear()) { fail('Vui lòng chọn năm học trước khi nhập tài khoản.'); resetState(); return; }
        var file = selectedFile();
        if (!file || file !== previewedFile) { fail('Tệp đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        if (previewedDestination !== destinationKey()) { fail('Trường hoặc năm học đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        var $btn = $('#btn-import-execute');
        if (!$btn.data('progress-url')) {
            fail('Giao diện nhập Excel chưa được cập nhật. Vui lòng tải lại trang để xem tiến độ.');
            return;
        }
        legacyConfirming = true;
        Swal.fire({
            icon: 'question',
            text: 'Lưu các dòng hợp lệ? Dòng lỗi sẽ được bỏ qua.',
            showCancelButton: true,
            confirmButtonText: 'Lưu',
            cancelButtonText: 'Hủy'
        }).then(function (choice) {
            legacyConfirming = false;
            if (!choice.isConfirmed || importing) return;
            if (file !== selectedFile() || file !== previewedFile || previewedDestination !== destinationKey()) {
                resetState();
                fail('Tệp hoặc nơi nhập đã thay đổi. Vui lòng kiểm tra lại tệp.');
                return;
            }
            markImportRunning();
            api.post($btn.data('url'), buildForm(file), {
                beforeSend: function () {
                    markImportRunning();
                    setSummary('Đang gửi tệp · Đã xử lý 0/' + previewTotal + ' dòng · Đã tạo 0 · Lỗi 0', 'text-muted');
                },
                success: function (res) {
                    if (!res || !res.IsSuccess) {
                        finishImport({ IsSuccess: false, Message: (res && res.Message) || 'Không nhận được phản hồi khi bắt đầu nhập.' });
                        return;
                    }
                    importId = res.Data;
                    saveImportId(importId);
                    setSummary('Đang chờ phản hồi tiến độ · Đã xử lý 0/' + previewTotal + ' dòng · Đã tạo 0 · Lỗi 0', 'text-muted');
                    pollImport(0);
                },
                error: function (err, status) {
                    finishImport({ IsSuccess: false, Message: requestError(err, status) +
                        ' Hãy kiểm tra danh sách tài khoản trước khi thử lại.' });
                }
            });
        });
    }

    function downloadCodes() {
        if (!lastCodesWorkbook) return;
        var binary = atob(lastCodesWorkbook);
        var bytes = new Uint8Array(binary.length);
        for (var i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
        var blob = new Blob([bytes], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = 'ma_kich_hoat_' + new Date().toISOString().slice(0, 10) + '.xlsx';
        document.body.appendChild(a);
        a.click();
        codesDownloaded = true;
        setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 0);
    }

    function downloadTemplate() {
        if (!getSchoolYear()) { fail('Vui lòng chọn năm học trước khi tải mẫu.'); return; }
        var url = $('#btn-import-download-template').data('url') +
            '?schoolId=' + encodeURIComponent(getSchoolId()) +
            '&schoolYear=' + encodeURIComponent(getSchoolYear());
        window.location.href = url;
    }

    $(document)
        .on('click', '#btn-import-preview', preview)
        .on('click', '#btn-import-execute', execute)
        .on('click', '#btn-import-retry-progress', function () {
            $(this).addClass('d-none');
            pollImport(0);
        })
        .on('click', '#btn-import-download-codes', downloadCodes)
        .on('click', '#btn-import-download-template', downloadTemplate)
        .on('click', '#importUsersModal [data-import-close]', requestClose)
        .on('hide.bs.modal', '#importUsersModal', function (event) {
            if ((importing || resultReady) && !explicitClose) event.preventDefault();
        })
        .on('hidden.bs.modal', '#importUsersModal', closeResult)
        .on('change', '#global-school-selector, #global-school-year', resetState)
        .on('change', '#import-users-file', resetState);

    window.AdminImportUsersModal = {
        open: showModal
    };

    if (!restoreOnly) showModal();
    importId = readImportId();
    if (importId) {
        markImportRunning();
        setSummary('Đang khôi phục tiến độ nhập...', 'text-muted');
        pollImport(0);
    }

    function runDurableImport(modal, mode) {
        var protocol = 'durable-v1';
        var enabled = mode === 'durable-v1';
        var paused = mode === 'durable-paused-v1';
        var opened = false;
        var restore = modal.dataset.restoreOnly === 'true';
        var storageKey = $('#btn-open-import-users').data('import-storage-key');
        var preview = null, previewGeneration = 0, previewBusy = false, confirmBusy = false, confirmPending = null;
        var previewAbort = null, previewTimeout = null;
        var starting = null, cancelling = null, downloading = null;
        var job = null, jobScope = null, jobFresh = false, uncertain = false, uncertainBaseline = null, uncertainReplay = null;
        var uncertainScopes = new Map();
        var discovering = false, discoveryNeeded = true;
        var scopeGeneration = 0, readGeneration = 0, readAbort = null, readTimeout = null, pollTimer = null;
        var pollDeadline = 0, pollCount = 0, pollFailures = 0;
        var refreshed = new Set();
        var MAX_DOWNLOAD = 16 * 1024 * 1024;

        function uuid(value) {
            return typeof value === 'string' && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value) &&
                value !== '00000000-0000-0000-0000-000000000000' ? value.toLowerCase() : null;
        }
        function storedId() {
            try { return uuid(window.sessionStorage.getItem(storageKey)); } catch (err) { return null; }
        }
        function storeId(id) {
            try {
                if (uuid(id)) window.sessionStorage.setItem(storageKey, uuid(id));
                else window.sessionStorage.removeItem(storageKey);
            } catch (err) {}
        }
        function scope() {
            var school = String($('#global-school-selector').val() || '').trim();
            var year = String($('#global-school-year').val() || '').trim();
            return { school: school, year: year, key: school + '|' + year };
        }
        function validScope(s) { return !!s && (!s.school || /^[1-9]\d*$/.test(s.school)) && /^\d{4}-\d{4}$/.test(s.year); }
        function sameScope(s) { return !!s && scope().key === s.key; }
        function selected() {
            var el = document.getElementById('import-users-file');
            return el && el.files && el.files.length === 1 ? el.files[0] : null;
        }
        function clearFile() {
            var el = document.getElementById('import-users-file');
            if (el) el.value = '';
        }
        function visible() { return opened && document.hidden !== true; }
        function urlOf(selector, key) {
            var value = $(selector).data(key);
            return typeof value === 'string' && /^\/(?!\/)[^\s\\?#]*$/.test(value) ? value : null;
        }
        function token() { return $('#admin-manage-token-form input[name="__RequestVerificationToken"]').val(); }
        function body(s, file, ticket, id) {
            var fd = new FormData();
            fd.append('__RequestVerificationToken', token());
            fd.append('protocol', protocol);
            fd.append('schoolId', s.school);
            fd.append('schoolYear', s.year);
            if (file) fd.append('file', file);
            if (ticket) fd.append('ticket', ticket);
            if (id) fd.append('id', id);
            return fd;
        }
        function query(url, s, id) {
            return url + '?schoolId=' + encodeURIComponent(s.school) + '&schoolYear=' + encodeURIComponent(s.year) +
                '&protocol=' + encodeURIComponent(protocol) + (id ? '&id=' + encodeURIComponent(id) : '');
        }
        function summary(text, cls) { $('#import-users-summary').attr('class', 'small mb-2 ' + (cls || '')).text(text || ''); }
        function warning(text) { summary(text, 'text-warning fw-semibold'); }
        function fail(text) { Swal.fire({ icon: 'error', text: text || 'Không thể xác minh yêu cầu nhập tài khoản.' }); }
        function retryVisible(show) { $('#btn-import-retry-progress').toggleClass('d-none', !show); }
        function rows(items) {
            var table = $('#import-users-rows').empty();
            if (!items || !items.length) {
                table.append($('<tr>').append($('<td colspan="7" class="text-center text-muted py-3">').text('Không có dòng xem trước.')));
                return;
            }
            items.forEach(function (item) {
                var error = item.Status === 'error';
                var status = $('<td>').append($('<span class="fw-semibold">').text(error ? 'Lỗi' : 'Hợp lệ'));
                if (error) status.append($('<div class="text-danger small">').text(item.Message || ''));
                table.append($('<tr>').addClass(error ? 'table-danger' : '')
                    .append($('<td>').text(item.RowNumber)).append($('<td>').text(item.Role || ''))
                    .append($('<td>').text(item.Username || '')).append($('<td>').text(item.FullName || ''))
                    .append($('<td>').text(item.ClassOrSubject || '')).append($('<td>').text(''))
                    .append(status));
            });
        }
        function clearPreview(clearInput) {
            ++previewGeneration;
            if (previewTimeout !== null) { clearTimeout(previewTimeout); previewTimeout = null; }
            var old = previewAbort; previewAbort = null; if (old) old.abort();
            preview = null;
            previewBusy = false;
            if (clearInput) clearFile();
            rows([]);
        }
        function currentJob() { return job && sameScope(jobScope) ? job : null; }
        function freshJob() { return !discoveryNeeded && !discovering && jobFresh ? currentJob() : null; }
        function markUnverified() { jobFresh = false; discoveryNeeded = true; controls(); }
        function setUncertain(s, baseline, replay) {
            uncertainScopes.set(s.key, { baseline: baseline, replay: replay });
            if (sameScope(s)) { uncertain = true; uncertainBaseline = baseline; uncertainReplay = replay; }
        }
        function clearUncertain(s) {
            uncertainScopes.delete(s.key);
            if (sameScope(s)) { uncertain = false; uncertainBaseline = null; uncertainReplay = null; }
        }
        // Scope/visibility/close/pagehide discard sensitive volatile File and
        // ticket handles. The non-sensitive uncertainty latch survives on
        // the live page, but never persists in browser storage.
        function discardReplay() {
            uncertainScopes.forEach(function (value) { value.replay = null; });
            uncertainReplay = null;
            if (starting) starting.replay = null;
            if (confirmPending) { confirmPending.frozen = null; confirmPending = null; confirmBusy = false; }
        }
        function integer(n) { return Number.isInteger(n) && n >= 0 && n <= 1000; }
        function checkedProgress(res) {
            var p = res && res.IsSuccess === true && res.Data;
            if (!p || p.Protocol !== protocol || !uuid(p.Id) || !integer(p.Total) || p.Total < 1 ||
                !integer(p.Processed) || !integer(p.Created) || !integer(p.Errors) || !integer(p.Stopped) ||
                p.Created + p.Errors !== p.Processed || p.Processed + p.Stopped > p.Total ||
                typeof p.IsTerminal !== 'boolean' || typeof p.CanCancel !== 'boolean' || typeof p.CanDownload !== 'boolean' ||
                (p.IsTerminal && p.Processed + p.Stopped !== p.Total) || (p.IsTerminal && p.CanCancel) ||
                (!p.IsTerminal && (p.CanDownload || p.Stopped !== 0)) || !/^(queued|running|cancelling|completed|cancelled|deadline|held)$/.test(p.State) ||
                p.IsTerminal !== /^(completed|cancelled|deadline|held)$/.test(p.State) || (p.State === 'cancelling' && p.CanCancel)) return null;
            p.Id = uuid(p.Id);
            return p;
        }
        function controls() {
            var p = currentJob();
            var canPrepare = enabled && validScope(scope()) && !discoveryNeeded && !discovering && !starting &&
                !uncertain && !(p && !p.IsTerminal);
            $('#import-users-file').prop('disabled', !canPrepare || confirmBusy);
            $('#btn-import-preview').prop('disabled', !canPrepare || previewBusy || confirmBusy);
            $('#btn-import-execute').prop('disabled', !canPrepare || previewBusy || confirmBusy || !preview ||
                !sameScope(preview.scope) || preview.file !== selected() || preview.valid < 1);
            var verified = freshJob();
            var canCancel = !uncertain && verified && verified.CanCancel;
            var canDownload = !uncertain && verified && verified.IsTerminal && verified.CanDownload;
            var checkUnknown = uncertain && uncertainReplay && sameScope(uncertainReplay.scope) && (enabled || paused) && visible();
            $('#btn-import-check-unknown').toggleClass('d-none', !checkUnknown)
                .prop('disabled', !checkUnknown || !!starting || confirmBusy || discovering);
            $('#btn-import-cancel').toggleClass('d-none', !canCancel)
                .prop('disabled', !canCancel || !!cancelling || !!starting);
            $('#import-users-codes-box').toggleClass('d-none', !canDownload);
            $('#btn-import-download-codes').toggleClass('d-none', !canDownload)
                .prop('disabled', !canDownload || !!downloading);
            $('#btn-import-download-template').prop('disabled', !validScope(scope()));
        }
        function stopRead() {
            ++readGeneration;
            if (readTimeout !== null) { clearTimeout(readTimeout); readTimeout = null; }
            if (pollTimer !== null) { clearTimeout(pollTimer); pollTimer = null; }
            var old = readAbort; readAbort = null;
            if (old) old.abort();
            discovering = false;
        }
        function cancelDownload() {
            var old = downloading; downloading = null;
            if (old) old.controller.abort();
        }
        function show() {
            opened = true; restore = false;
            bootstrap.Modal.getOrCreateInstance(modal).show();
        }
        function resetPollBudget() {
            pollDeadline = Date.now() + 120000;
            pollCount = 0; pollFailures = 0;
        }
        function present(p, s, prefix) {
            job = p; jobScope = s; discoveryNeeded = false; jobFresh = true;
            if (visible()) {
                var bar = document.getElementById('import-users-progress-bar');
                bar.max = p.Total; bar.value = p.Processed + p.Stopped;
                $('#import-users-progress').removeClass('d-none');
                var labels = { queued: 'Đang chờ', running: 'Đang xử lý', cancelling: 'Đang yêu cầu dừng',
                    completed: 'Đã hoàn thành', cancelled: 'Đã dừng', deadline: 'Hết thời hạn', held: 'Tạm giữ xử lý' };
                summary((uncertain ? 'Chưa xác nhận lượt gửi mới. Đang xem lượt nhập trong phạm vi này. ' : prefix ? prefix + ' ' : '') + labels[p.State] + ' · Đã xử lý ' + p.Processed + '/' + p.Total +
                    ' dòng · Đã tạo ' + p.Created + ' · Lỗi ' + p.Errors + ' · Dừng ' + p.Stopped +
                    (p.IsTerminal && !p.CanDownload && p.Created + p.Errors > 0 ? ' · Không có quyền tải mã trong phiên này hoặc kết quả đã hết hạn.' : ''),
                    p.IsTerminal && (p.Errors || p.Stopped) ? 'text-warning fw-semibold' : 'text-muted');
                if (p.IsTerminal && p.Created > 0 && !refreshed.has(p.Id)) {
                    refreshed.add(p.Id);
                    if (typeof window.AdminManageRefreshAfterImport === 'function') window.AdminManageRefreshAfterImport();
                }
            }
            storeId(p.Id);
            controls();
        }
        // One read at a time; callbacks from aborted, hidden, switched-scope
        // or superseded requests cannot restore stale data or trigger a write.
        function read(url, s, id, allowHidden, done, failed) {
            var wasDiscovering = discovering;
            stopRead(); discovering = wasDiscovering;
            var generation = readGeneration, scopeEpoch = scopeGeneration;
            var controller = new AbortController();
            readAbort = controller;
            function current() {
                return generation === readGeneration && scopeEpoch === scopeGeneration && sameScope(s) &&
                    (visible() || (allowHidden && restore && document.hidden !== true));
            }
            function complete() {
                if (generation !== readGeneration) return;
                if (readTimeout !== null) { clearTimeout(readTimeout); readTimeout = null; }
                readAbort = null;
            }
            readTimeout = setTimeout(function () {
                if (!current()) return;
                ++readGeneration; readAbort = null; readTimeout = null;
                controller.abort(); failed('Quá thời gian chờ phản hồi tiến độ.');
            }, 15000);
            try {
                api.get(query(url, s, id), {
                    signal: controller.signal,
                    success: function (res, status, response) {
                        if (!current()) return;
                        complete(); ++readGeneration;
                        if (response && response.redirected) { failed('Phiên đăng nhập đã hết hạn.'); return; }
                        done(res);
                    },
                    error: function (err, status) {
                        if (!current()) return;
                        complete(); ++readGeneration;
                        failed(status === 401 || status === 403 ? 'Phiên đăng nhập hoặc quyền truy cập đã thay đổi.' : 'Không nhận được tiến độ từ máy chủ.');
                    },
                    complete: complete
                });
            } catch (err) {
                if (current()) { complete(); ++readGeneration; failed('Không nhận được tiến độ từ máy chủ.'); }
            }
        }
        function schedulePoll(delay) {
            var p = currentJob();
            if (!visible() || !p || p.IsTerminal) return;
            if (Date.now() >= pollDeadline || pollCount >= 80) {
                warning('Tạm dừng cập nhật tự động. Lượt nhập có thể vẫn đang chạy; bấm Kết nối lại để kiểm tra.');
                retryVisible(true); return;
            }
            pollTimer = setTimeout(function () { pollTimer = null; poll(); }, delay || 1500);
        }
        function poll() {
            var p = currentJob(), s = scope();
            if (!visible() || !p || p.IsTerminal) return;
            if (Date.now() >= pollDeadline || pollCount >= 80) { schedulePoll(); return; }
            var url = urlOf('#btn-import-execute', 'progress-url');
            if (!url) { warning('Giao diện nhập Excel chưa đồng bộ. Vui lòng tải lại trang.'); retryVisible(true); return; }
            ++pollCount;
            read(url, s, p.Id, false, function (res) {
                var next = checkedProgress(res);
                if (!next || next.Id !== p.Id) {
                    markUnverified(); warning('Không thể xác minh lượt nhập. Hãy kết nối lại hoặc đăng nhập lại.'); retryVisible(true); return;
                }
                pollFailures = 0; present(next, s);
                retryVisible(uncertain && next.IsTerminal); schedulePoll();
            }, function (message) {
                markUnverified();
                if (!/^Phiên/.test(message) && ++pollFailures <= 2 && visible() && Date.now() < pollDeadline && pollCount < 80) {
                    warning(message + ' Đang kết nối lại...'); schedulePoll(3000);
                } else { warning(message + ' Lượt nhập có thể vẫn đang chạy.'); retryVisible(true); }
            });
        }
        function discover(allowHidden) {
            var s = scope();
            if ((!visible() && !allowHidden) || document.hidden === true) return;
            stopRead(); clearPreview(false); discovering = true; discoveryNeeded = true; jobFresh = false; controls(); retryVisible(false);
            if (!validScope(s)) {
                discovering = false; warning('Vui lòng chọn năm học trước khi nhập tài khoản.'); controls(); return;
            }
            var url = urlOf('#btn-import-execute', 'current-url');
            if (!url) {
                discovering = false; warning('Giao diện nhập Excel chưa đồng bộ. Vui lòng tải lại trang.'); controls(); return;
            }
            summary('Đang kiểm tra lượt nhập trong phạm vi đang chọn...', 'text-muted');
            read(url, s, null, allowHidden, function (res) {
                discovering = false;
                var found = checkedProgress(res);
                if (found) {
                    // Current is authoritative scoped discovery, not proof
                    // that an unknown Start created this specific job.
                    if (restore && found.IsTerminal && found.Id !== storedId()) { discoveryNeeded = true; storeId(null); controls(); return; }
                    if (restore) show();
                    present(found, s, uncertain ? 'Tìm thấy lượt nhập trong phạm vi này.' : '');
                    // Neither running nor terminal Current is correlated to
                    // the lost nonce. Scope discovery/monitoring and admission
                    // certainty remain separate even for a different ID.
                    resetPollBudget(); retryVisible(uncertain && found.IsTerminal); schedulePoll(); return;
                }
                if (res && res.IsSuccess === false && res.Message === 'Không có lượt nhập được xác minh trong phạm vi này.' && !uncertain) {
                    job = null; jobScope = null; jobFresh = false; discoveryNeeded = false; storeId(null);
                    $('#import-users-progress').addClass('d-none'); rows([]);
                    if (visible()) summary(paused ? 'Đang tạm dừng nhận tệp mới.' : 'Chọn tệp Excel rồi bấm Đọc file & Kiểm tra.');
                    controls(); return;
                }
                markUnverified(); warning(uncertain ? 'Chưa xác nhận được lượt gửi. Kiểm tra danh sách tài khoản và kết nối lại; không tự gửi tệp mới.' :
                    'Không thể xác minh lượt nhập hiện tại. Hãy kết nối lại.');
                retryVisible(true); controls();
            }, function (message) {
                discovering = false; markUnverified();
                warning(message + ' Hãy kết nối lại để xác minh lượt nhập.'); retryVisible(true); controls();
            });
        }
        function readPreview() {
            if (!enabled || !visible() || discoveryNeeded || discovering || uncertain || starting || confirmBusy ||
                (currentJob() && !currentJob().IsTerminal)) return;
            var s = scope(), file = selected();
            if (!validScope(s) || !file) { fail('Vui lòng chọn năm học và tệp Excel (.xlsx).'); return; }
            if (!token()) { fail('Phiên đăng nhập đã hết hạn.'); return; }
            var url = urlOf('#btn-import-preview', 'url');
            if (!url) { fail('Giao diện nhập Excel chưa đồng bộ. Vui lòng tải lại trang.'); return; }
            clearPreview(false);
            var generation = previewGeneration, scopeEpoch = scopeGeneration;
            var controller = new AbortController(); previewAbort = controller;
            previewBusy = true; controls(); summary('Đang đọc tệp...', 'text-muted');
            function current() { return generation === previewGeneration && scopeEpoch === scopeGeneration &&
                visible() && sameScope(s) && selected() === file; }
            function finish() {
                if (current()) {
                    if (previewTimeout !== null) { clearTimeout(previewTimeout); previewTimeout = null; }
                    previewAbort = null; previewBusy = false; controls();
                }
            }
            previewTimeout = setTimeout(function () {
                if (!current()) return;
                clearPreview(false); controller.abort(); controls(); fail('Quá thời gian chờ đọc tệp.');
            }, 30000);
            try {
                api.post(url, body(s, file, null, null), {
                    signal: controller.signal,
                    success: function (res) {
                        if (!current()) return;
                        finish();
                        var d = res && res.IsSuccess === true && res.Data;
                        if (!d || d.Protocol !== protocol || typeof d.Ticket !== 'string' || !d.Ticket ||
                            d.Ticket.length > 2732 || !integer(d.TotalRows) || d.TotalRows < 1 ||
                            !integer(d.ValidRows) || !integer(d.ErrorRows) || d.ValidRows + d.ErrorRows !== d.TotalRows ||
                            !Array.isArray(d.Rows) || d.Rows.length !== d.TotalRows || d.Rows.some(function (row) { return !row || (row.Status !== 'valid' && row.Status !== 'error'); }) ||
                            d.Rows.filter(function (row) { return row.Status === 'valid'; }).length !== d.ValidRows ||
                            d.Rows.filter(function (row) { return row.Status === 'error'; }).length !== d.ErrorRows) {
                            rows([]); fail('Không thể xác minh bản xem trước. Vui lòng thử lại.'); return;
                        }
                        rows(d.Rows);
                        summary(res.Message || 'Đã kiểm tra tệp.', d.ErrorRows ? 'text-danger fw-semibold' : 'text-success fw-semibold');
                        preview = { file: file, scope: s, ticket: d.Ticket, valid: d.ValidRows, total: d.TotalRows, generation: generation };
                        controls();
                    },
                    error: function () { if (current()) { finish(); fail('Không thể đọc tệp. Vui lòng thử lại.'); } },
                    complete: finish
                });
            } catch (err) { if (current()) { finish(); fail('Không thể đọc tệp. Vui lòng thử lại.'); } }
        }
        function sendFrozenStart(frozen, scopeEpoch, baseline, exactCheck) {
            var url = urlOf('#btn-import-execute', 'url');
            if (!url || !token()) { controls(); fail('Giao diện hoặc phiên đăng nhập đã thay đổi.'); return; }
            var total = frozen.total, flight = { scope: frozen.scope, epoch: scopeEpoch, baseline: baseline,
                replay: exactCheck ? null : { file: frozen.file, ticket: frozen.ticket, scope: frozen.scope, total: total } };
            var fd = body(frozen.scope, frozen.file, frozen.ticket, null);
            frozen = null;
            starting = flight; stopRead();
            // During the explicit same-ticket check, do not retain another
            // retry handle. The same nonce is the only permitted replay.
            if (exactCheck) discardReplay();
            clearPreview(true); markUnverified();
            var bar = document.getElementById('import-users-progress-bar');
            bar.max = total; bar.value = 0; $('#import-users-progress').removeClass('d-none');
            summary(exactCheck ? 'Đang xác minh lại đúng lượt gửi trước...' : 'Đang gửi tệp · Đã xử lý 0/' + total + ' dòng', 'text-muted');
            var startTimeout = setTimeout(function () { accepted(null); }, 60000);
            function accepted(res) {
                if (starting !== flight) return;
                clearTimeout(startTimeout); starting = null;
                var id = res && res.IsSuccess === true ? uuid(res.Data) : null;
                if (flight.epoch !== scopeGeneration || !sameScope(flight.scope)) {
                    if (id) clearUncertain(flight.scope);
                    else setUncertain(flight.scope, flight.baseline, null);
                    flight.replay = null; controls(); if (visible()) discover(false); return;
                }
                if (id) {
                    clearUncertain(flight.scope); flight.replay = null;
                    storeId(id); job = { Id: id, IsTerminal: false, CanCancel: false, CanDownload: false };
                    jobScope = flight.scope; discoveryNeeded = false; jobFresh = false;
                    summary('Đã tiếp nhận lượt nhập. Đang kiểm tra tiến độ...', 'text-muted');
                    controls(); if (visible()) { resetPollBudget(); poll(); }
                    return;
                }
                // No automatic POST/new nonce. Keep only same-page frozen
                // file/ticket for one explicitly confirmed exact replay; a
                // hidden/closed/changed scope drops that sensitive handle.
                setUncertain(flight.scope, flight.baseline, visible() ? flight.replay : null);
                flight.replay = null; markUnverified();
                warning('Chưa xác nhận được lượt gửi. Đang kiểm tra lượt nhập hiện tại...'); controls();
                if (visible()) discover(false);
            }
            try { api.post(url, fd, { success: accepted, error: function () { accepted(null); } }); }
            catch (err) { accepted(null); }
        }
        function executePreview() {
            var frozen = preview, scopeEpoch = scopeGeneration;
            if (!enabled || !visible() || !frozen || frozen.valid < 1 || confirmBusy || starting || uncertain ||
                discoveryNeeded || discovering || !sameScope(frozen.scope) || selected() !== frozen.file ||
                (currentJob() && !currentJob().IsTerminal)) return;
            if (!token() || !urlOf('#btn-import-execute','url')) { fail('Giao diện hoặc phiên đăng nhập đã thay đổi.'); return; }
            var pending = { frozen: frozen, epoch: scopeEpoch };
            frozen = null; confirmPending = pending; confirmBusy = true; controls();
            Swal.fire({ icon: 'question', text: 'Lưu các dòng hợp lệ? Dòng lỗi sẽ được ghi nhận. Hãy tải kết quả lượt trước nếu cần.',
                showCancelButton: true, confirmButtonText: 'Lưu', cancelButtonText: 'Hủy' }).then(function (choice) {
                if (confirmPending !== pending) return;
                confirmPending = null; confirmBusy = false;
                var exact = pending.frozen; pending.frozen = null;
                if (!choice.isConfirmed || !exact || !visible() || starting || uncertain || discoveryNeeded ||
                    pending.epoch !== scopeGeneration || preview !== exact || exact.generation !== previewGeneration ||
                    selected() !== exact.file || !sameScope(exact.scope)) { controls(); return; }
                var before = freshJob();
                sendFrozenStart(exact, pending.epoch, before ? before.Id : null, false);
            });
        }
        function checkUnknownStart() {
            if (!uncertain || !uncertainReplay || !visible() || starting || confirmBusy || discovering ||
                !sameScope(uncertainReplay.scope) || !(enabled || paused) || !token()) return;
            var pending = { frozen: uncertainReplay, epoch: scopeGeneration, baseline: uncertainBaseline };
            confirmPending = pending; confirmBusy = true; controls();
            Swal.fire({ icon: 'warning', text: 'Xác minh lại đúng tệp và mã xem trước đã gửi? Không tạo lượt nhập bằng mã mới.',
                showCancelButton: true, confirmButtonText: 'Xác minh lượt gửi', cancelButtonText: 'Quay lại' }).then(function (choice) {
                if (confirmPending !== pending) return;
                confirmPending = null; confirmBusy = false;
                var exact = pending.frozen; pending.frozen = null;
                if (!choice.isConfirmed || !exact || !visible() || starting || !uncertain ||
                    uncertainReplay !== exact || pending.epoch !== scopeGeneration || !sameScope(exact.scope) || !token()) { controls(); return; }
                sendFrozenStart(exact, pending.epoch, pending.baseline, true);
            });
        }
        function requestCancel() {
            var p = freshJob(), s = scope(), epoch = scopeGeneration;
            if (!visible() || uncertain || !p || !p.CanCancel || cancelling || starting) return;
            if (!token()) { fail('Phiên đăng nhập đã hết hạn.'); return; }
            var url = urlOf('#btn-import-cancel', 'cancel-url');
            if (!url) { fail('Giao diện nhập Excel chưa đồng bộ. Vui lòng tải lại trang.'); return; }
            cancelling = { id: p.Id, scope: s }; var flight = cancelling; controls();
            Swal.fire({ icon: 'warning', text: 'Dừng các dòng chưa xử lý? Tài khoản đã tạo sẽ không bị xóa.',
                showCancelButton: true, confirmButtonText: 'Dừng', cancelButtonText: 'Tiếp tục nhập' }).then(function (choice) {
                if (cancelling !== flight) return;
                if (!choice.isConfirmed || !visible() || epoch !== scopeGeneration || !sameScope(s) ||
                    uncertain || !freshJob() || freshJob().Id !== flight.id || !freshJob().CanCancel) { cancelling = null; controls(); return; }
                if (!token()) { cancelling = null; controls(); fail('Phiên đăng nhập đã hết hạn.'); return; }
                var cancelTimeout = setTimeout(function () { result(null); }, 30000);
                function result(res) {
                    if (cancelling !== flight) return;
                    clearTimeout(cancelTimeout); cancelling = null;
                    if (epoch !== scopeGeneration || !sameScope(s) || !visible()) { controls(); return; }
                    markUnverified();
                    if (!res || !res.IsSuccess) warning('Chưa xác nhận được yêu cầu dừng. Hãy kiểm tra tiến độ.');
                    else summary('Đã tiếp nhận yêu cầu dừng. Đang kiểm tra các dòng còn lại...', 'text-muted');
                    resetPollBudget(); poll();
                }
                try { api.post(url, body(s, null, null, p.Id), { success: result, error: function () { result(null); } }); }
                catch (err) { result(null); }
            });
        }
        async function downloadCodes() {
            var p = freshJob(), s = scope(), epoch = scopeGeneration;
            if (!visible() || uncertain || !p || !p.IsTerminal || !p.CanDownload || downloading) return;
            if (!token()) { fail('Phiên đăng nhập đã hết hạn.'); return; }
            var url = urlOf('#btn-import-download-codes', 'download-url');
            if (!url) { fail('Giao diện nhập Excel chưa đồng bộ. Vui lòng tải lại trang.'); return; }
            var flight = { controller: new AbortController(), id: p.Id }; downloading = flight; controls();
            var downloadTimeout = setTimeout(function () { flight.controller.abort(); }, 30000);
            try {
                var response = await window.fetch(url, { method: 'POST', credentials: 'same-origin', redirect: 'error',
                    headers: { 'X-Requested-With': 'XMLHttpRequest' }, body: body(s, null, null, p.Id), signal: flight.controller.signal });
                var type = response.headers.get('Content-Type') || '';
                var length = response.headers.get('Content-Length');
                if (!response.ok || response.redirected || type.split(';')[0].trim().toLowerCase() !==
                    'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' ||
                    (length && Number(length) > MAX_DOWNLOAD)) throw new Error('Receipt unavailable');
                if (flight.controller.signal.aborted || downloading !== flight || !visible() || uncertain || epoch !== scopeGeneration || !sameScope(s) ||
                    !freshJob() || freshJob().Id !== flight.id || !freshJob().CanDownload) return;
                var blob = await response.blob();
                if (!blob || blob.size < 1 || blob.size > MAX_DOWNLOAD) throw new Error('Receipt unavailable');
                if (flight.controller.signal.aborted || downloading !== flight || !visible() || uncertain ||
                    epoch !== scopeGeneration || !sameScope(s) || !freshJob() || freshJob().Id !== flight.id || !freshJob().CanDownload) return;
                var link = document.createElement('a'), objectUrl = URL.createObjectURL(blob);
                try {
                    link.href = objectUrl; link.download = 'Ma_kich_hoat.xlsx'; document.body.appendChild(link); link.click();
                } finally { link.remove(); setTimeout(function () { URL.revokeObjectURL(objectUrl); }, 0); }
            } catch (err) {
                if (downloading === flight && visible() && epoch === scopeGeneration)
                    warning('Không thể tải mã. Có thể kết quả đã hết hạn, phiên hoặc tài khoản đã thay đổi. Hãy kiểm tra tiến độ, không tự cấp lại mã.');
            } finally { clearTimeout(downloadTimeout); if (downloading === flight) { downloading = null; controls(); } }
        }
        function downloadTemplate() {
            var s = scope(), url = urlOf('#btn-import-download-template', 'url');
            if (!validScope(s) || !url) { fail('Vui lòng chọn năm học trước khi tải mẫu.'); return; }
            window.location.href = url + '?schoolId=' + encodeURIComponent(s.school) + '&schoolYear=' + encodeURIComponent(s.year);
        }
        function openModal() {
            if (opened) { if (visible()) discover(false); return; }
            show(); discover(false);
        }
        function closeModal() { bootstrap.Modal.getOrCreateInstance(modal).hide(); }
        function hidden() {
            opened = false; stopRead(); cancelDownload(); discardReplay(); clearPreview(true); summary('');
            retryVisible(false); markUnverified();
        }
        function switchScope() {
            ++scopeGeneration; stopRead(); cancelDownload(); discardReplay(); clearPreview(true);
            job = null; jobScope = null; jobFresh = false;
            var nextScope = scope(), prior = uncertainScopes.get(nextScope.key);
            uncertain = !!prior; uncertainBaseline = prior ? prior.baseline : null; uncertainReplay = prior ? prior.replay : null;
            storeId(null); discoveryNeeded = true; retryVisible(false); controls();
            if (visible() && !starting) discover(false);
        }
        $(document)
            .on('click', '#btn-import-preview', readPreview)
            .on('click', '#btn-import-execute', executePreview)
             .on('click', '#btn-import-retry-progress', function () { if (visible()) discover(false); })
            .on('click', '#btn-import-check-unknown', checkUnknownStart)
            .on('click', '#btn-import-cancel', requestCancel)
            .on('click', '#btn-import-download-codes', downloadCodes)
            .on('click', '#btn-import-download-template', downloadTemplate)
            .on('click', '#importUsersModal [data-import-close]', closeModal)
            .on('hidden.bs.modal', '#importUsersModal', hidden)
            .on('change', '#global-school-selector, #global-school-year', switchScope)
            .on('change', '#import-users-file', function () { clearPreview(false); controls(); });
        document.addEventListener('visibilitychange', function () {
            if (document.hidden) { stopRead(); cancelDownload(); discardReplay(); clearPreview(true); markUnverified(); }
            else if (opened && !starting) discover(false);
        });
        window.addEventListener('pagehide', function () { opened = false; stopRead(); cancelDownload(); discardReplay(); clearPreview(true); markUnverified(); });
        window.addEventListener('pageshow', function (event) {
            if (event.persisted && modal.classList && modal.classList.contains('show') && document.hidden !== true) { opened = true; discover(false); }
        });
        window.AdminImportUsersModal = { open: openModal };
        controls();
        if (!restore) openModal();
        else if (storedId() && document.hidden !== true) discover(true);
    }

})(jQuery);
