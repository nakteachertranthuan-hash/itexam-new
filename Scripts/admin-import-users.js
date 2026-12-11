(function ($) {
    'use strict';

    var api = new CustomFetch({
        credentials: 'same-origin',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    });
    var lastCodesWorkbook = null;
    var previewedFile = null;
    var previewedDestination = null;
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
        api.post($btn.data('url'), buildForm(file), {
            beforeSend: function () { $btn.prop('disabled', true); setSummary('Đang đọc tệp...', 'text-muted'); },
            success: function (res) {
                if (!res || !res.IsSuccess) { setSummary(''); renderRows([]); fail(res && res.Message); return; }
                renderRows(res.Data.Rows);
                setSummary(res.Message, res.Data.ErrorRows ? 'text-danger fw-semibold' : 'text-success fw-semibold');
                if (res.Data.ValidRows > 0) {
                    previewedFile = file;
                    previewedDestination = destinationKey();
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
        if (importing) return;
        if (!getSchoolYear()) { fail('Vui lòng chọn năm học trước khi nhập tài khoản.'); resetState(); return; }
        var file = selectedFile();
        if (!file || file !== previewedFile) { fail('Tệp đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        if (previewedDestination !== destinationKey()) { fail('Trường hoặc năm học đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        var $btn = $('#btn-import-execute');
        if (!$btn.data('progress-url')) {
            fail('Giao diện nhập Excel chưa được cập nhật. Vui lòng tải lại trang để xem tiến độ.');
            return;
        }
        Swal.fire({
            icon: 'question',
            text: 'Lưu các dòng hợp lệ? Dòng lỗi sẽ được bỏ qua.',
            showCancelButton: true,
            confirmButtonText: 'Lưu',
            cancelButtonText: 'Hủy'
        }).then(function (choice) {
            if (!choice.isConfirmed || importing) return;
            if (file !== selectedFile() || file !== previewedFile || previewedDestination !== destinationKey()) {
                resetState();
                fail('Tệp hoặc nơi nhập đã thay đổi. Vui lòng kiểm tra lại tệp.');
                return;
            }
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
})(jQuery);
