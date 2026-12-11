(function (window, $) {
    'use strict';

    function esc(value) {
        return $('<div>').text(value == null ? '' : String(value)).html();
    }

    function download(base64) {
        if (!base64) return;
        var binary = atob(base64);
        var bytes = new Uint8Array(binary.length);
        for (var i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
        var blob = new Blob([bytes], { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
        var a = document.createElement('a');
        a.href = URL.createObjectURL(blob);
        a.download = 'ma_kich_hoat_moi_' + new Date().toISOString().slice(0, 10) + '.xlsx';
        document.body.appendChild(a);
        a.click();
        a.remove();
        setTimeout(function () { URL.revokeObjectURL(a.href); }, 1000);
    }

    function show(res) {
        var data = res.Data || {};
        var rows = (data.Rows || []).map(function (r) {
            var ok = r.Status === 'reissued';
            return '<tr class="' + (ok ? 'table-success' : 'table-danger') + '">' +
                '<td>' + esc(r.Username) + '</td><td>' + esc(r.FullName) + '</td><td>' + esc(r.ClassOrSubject) + '</td>' +
                '<td class="fw-bold font-monospace">' + esc(ok ? r.ActivationCode : '') + '</td>' +
                '<td class="small">' + esc(r.Message) + '</td></tr>';
        }).join('');
        var html = '<div class="text-start small mb-2">' + esc(res.Message) +
            ' Mã chỉ hiện một lần, hãy tải tệp để phát riêng cho từng người.</div>' +
            '<div style="max-height:360px;overflow:auto"><table class="table table-sm table-bordered text-start small mb-2">' +
            '<thead><tr><th>Tên đăng nhập</th><th>Họ và tên</th><th>Lớp / Môn</th><th>Mã mới</th><th>Ghi chú</th></tr></thead>' +
            '<tbody>' + rows + '</tbody></table></div>' +
            (data.ActivationCodesXlsxBase64
                ? '<button type="button" class="btn btn-success btn-sm" id="btn-download-reissued-codes">Tải danh sách mã (.xlsx)</button>'
                : '');
        Swal.fire({
            title: 'Mã kích hoạt mới',
            html: html,
            width: 860,
            confirmButtonText: 'Đóng',
            didOpen: function (popup) {
                $(popup).find('#btn-download-reissued-codes').on('click', function () {
                    download(data.ActivationCodesXlsxBase64);
                });
            }
        });
    }

    function reissue(url, token, userIds) {
        return $.ajax({
            url: url,
            type: 'POST',
            traditional: true,
            data: { __RequestVerificationToken: token, userIds: userIds }
        }).done(function (res) {
            if (!res || !res.IsSuccess) {
                Swal.fire('Không cấp lại được mã', esc((res && res.Message) || 'Có lỗi xảy ra.'), 'error');
                return;
            }
            show(res);
        }).fail(function () {
            Swal.fire('Lỗi', 'Không kết nối được máy chủ.', 'error');
        });
    }

    function activateStudent(url, token, student, password, $button, onSuccess) {
        Swal.fire({
            title: 'Kích hoạt tài khoản học sinh?',
            text: 'Kích hoạt tài khoản ' + student.Username + ' với mật khẩu ' + password + '? Mã kích hoạt cũ sẽ hết hiệu lực.',
            icon: 'warning',
            showCancelButton: true,
            focusCancel: true,
            confirmButtonText: 'Kích hoạt',
            cancelButtonText: 'Hủy'
        }).then(function (r) {
            if (!r.isConfirmed) return;
            $button.prop('disabled', true);
            $.post(url, { __RequestVerificationToken: token, studentId: student.Id })
                .done(function (res) {
                    var success = res && res.IsSuccess;
                    Swal.fire({
                        icon: success ? 'success' : 'error',
                        text: (res && res.Message) || 'Có lỗi xảy ra.'
                    });
                    if (success) onSuccess();
                }).fail(function () {
                    Swal.fire('Lỗi', 'Không kết nối được máy chủ.', 'error');
                }).always(function () {
                    $button.prop('disabled', false);
                });
        });
    }

    window.ActivationCodes = { reissue: reissue, show: show, download: download, esc: esc, activateStudent: activateStudent };
})(window, jQuery);
