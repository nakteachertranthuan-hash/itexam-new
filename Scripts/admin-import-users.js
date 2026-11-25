(function ($) {
    'use strict';

    var api = new CustomFetch({
        credentials: 'same-origin',
        headers: { 'X-Requested-With': 'XMLHttpRequest' }
    });
    var lastCreated = [];
    var previewedFile = null;
    var previewedDestination = null;

    function modalEl() { return document.getElementById('importUsersModal'); }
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

    function destinationKey() { return getSchoolId() + '|' + getSchoolYear(); }

    function resetState() {
        lastCreated = [];
        previewedFile = null;
        previewedDestination = null;
        $('#btn-import-execute').prop('disabled', true);
        $('#import-users-codes-box').addClass('d-none');
    }

    function preview() {
        var file = selectedFile();
        if (!file) { fail('Vui lòng chọn tệp Excel (.xlsx).'); return; }
        var $btn = $('#btn-import-preview');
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
                    $('#btn-import-execute').prop('disabled', false);
                }
            },
            error: function () { setSummary(''); fail('Không thể kiểm tra tệp. Vui lòng tải lại trang và thử lại.'); },
            complete: function () { $btn.prop('disabled', false); }
        });
    }

    function execute() {
        var file = selectedFile();
        if (!file || file !== previewedFile) { fail('Tệp đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        if (previewedDestination !== destinationKey()) { fail('Trường hoặc năm học đã thay đổi, vui lòng bấm "Đọc file & Kiểm tra" lại.'); resetState(); return; }
        var $btn = $('#btn-import-execute');
        Swal.fire({
            icon: 'question',
            text: 'Lưu các dòng hợp lệ? Dòng lỗi sẽ được bỏ qua.',
            showCancelButton: true,
            confirmButtonText: 'Lưu',
            cancelButtonText: 'Hủy'
        }).then(function (choice) {
            if (!choice.isConfirmed) return;
            api.post($btn.data('url'), buildForm(file), {
                beforeSend: function () { $btn.prop('disabled', true); setSummary('Đang lưu...', 'text-muted'); },
                success: function (res) {
                    if (!res || !res.IsSuccess) { setSummary(''); fail(res && res.Message); $btn.prop('disabled', false); return; }
                    renderRows(res.Data.Rows);
                    setSummary(res.Message, res.Data.ErrorRows ? 'text-danger fw-semibold' : 'text-success fw-semibold');
                    previewedFile = null;
                    lastCreated = res.Data.Rows.filter(function (r) { return r.Status === 'created'; });
                    $('#import-users-codes-box').toggleClass('d-none', lastCreated.length === 0);
                    if (typeof window.AdminManageRefreshAfterImport === 'function') window.AdminManageRefreshAfterImport();
                },
                error: function () { setSummary(''); fail('Không thể lưu danh sách. Vui lòng tải lại trang và kiểm tra bảng Tài khoản.'); $btn.prop('disabled', false); }
            });
        });
    }

    function csvCell(value) {
        var s = value === null || value === undefined ? '' : String(value);
        if (/^[=+\-@]/.test(s)) s = "'" + s;
        return '"' + s.replace(/"/g, '""') + '"';
    }

    function csvTextCell(value) {
        var s = value === null || value === undefined ? '' : String(value);
        return /^[A-Za-z0-9_.\-]+$/.test(s) ? '"=""' + s + '"""' : csvCell(s);
    }

    function downloadCodes() {
        if (!lastCreated.length) return;
        var lines = [['Tên đăng nhập', 'Họ và tên', 'Vai trò', 'Lớp / Mã môn', 'Mã kích hoạt'].map(csvCell).join(',')];
        lastCreated.forEach(function (r) {
            lines.push([csvTextCell(r.Username), csvCell(r.FullName), csvCell(r.Role), csvCell(r.ClassOrSubject), csvTextCell(r.ActivationCode)].join(','));
        });
        var blob = new Blob(['\ufeff' + lines.join('\r\n')], { type: 'text/csv;charset=utf-8' });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = 'ma_kich_hoat_' + new Date().toISOString().slice(0, 10) + '.csv';
        document.body.appendChild(a);
        a.click();
        setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 0);
    }

    function downloadTemplate() {
        var url = $('#btn-import-download-template').data('url') +
            '?schoolId=' + encodeURIComponent(getSchoolId()) +
            '&schoolYear=' + encodeURIComponent(getSchoolYear());
        window.location.href = url;
    }

    $(document)
        .on('click', '#btn-import-preview', preview)
        .on('click', '#btn-import-execute', execute)
        .on('click', '#btn-import-download-codes', downloadCodes)
        .on('click', '#btn-import-download-template', downloadTemplate)
        .on('change', '#import-users-file', resetState);

    window.AdminImportUsersModal = {
        open: function () {
            bootstrap.Modal.getOrCreateInstance(modalEl()).show();
        }
    };

    window.AdminImportUsersModal.open();
})(jQuery);
