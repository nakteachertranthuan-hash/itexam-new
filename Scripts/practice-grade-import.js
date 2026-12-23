(function (window, jQuery) {
    'use strict';

    window.createPracticeGradeImport = function (root, onCommitted) {
        const $ = selector => jQuery(root).find(selector);
        let selection = null;

        function resetPracticeGradeImportUi() {
            $('#practice-grade-import-alert').addClass('d-none').removeClass('alert-danger alert-warning alert-success alert-info').text('');
            $('#practice-grade-import-summary').addClass('d-none').empty();
            $('#practice-grade-import-preview').addClass('d-none').empty();
            $('#btn-commit-practice-grade-import').prop('disabled', true).text('Xác nhận nhập điểm');
        }

        function showPracticeGradeImportAlert(type, message) {
            $('#practice-grade-import-alert')
                .removeClass('d-none alert-danger alert-warning alert-success alert-info')
                .addClass('alert-' + type)
                .text(message);
        }

        function renderPracticeGradeImportPreview(data) {
            const $summary = $('#practice-grade-import-summary').empty().removeClass('d-none');
            $summary.append(
                jQuery('<span class="badge bg-success"></span>').text('Hợp lệ: ' + data.ValidCount),
                jQuery('<span class="badge bg-warning text-dark"></span>').text('Ghi đè: ' + data.OverwriteCount),
                jQuery('<span class="badge bg-secondary"></span>').text('Bỏ qua (trống điểm): ' + data.SkippedCount),
                jQuery('<span class="badge bg-danger"></span>').text('Lỗi: ' + data.ErrorCount)
            );

            const rows = Array.isArray(data.Rows) ? data.Rows : [];
            const $container = $('#practice-grade-import-preview').empty().removeClass('d-none');
            if (!rows.length) {
                $container.append(jQuery('<div class="text-muted small py-2"></div>').text('Không có dòng dữ liệu nào trong tệp Excel.'));
                $('#btn-commit-practice-grade-import').prop('disabled', true);
                return;
            }

            const $table = jQuery('<table class="table table-sm table-bordered align-middle small mb-0"></table>');
            $table.append(
                jQuery('<thead class="table-light"><tr><th>Dòng</th><th>Học sinh</th><th>Lớp</th><th>Câu</th><th>Điểm</th><th>Nhận xét</th><th>Trạng thái</th></tr></thead>')
            );
            const $tbody = jQuery('<tbody></tbody>');
            rows.forEach(function (row) {
                const statusBadge = row.Status === 'Valid'
                    ? jQuery('<span class="badge bg-success">Hợp lệ</span>')
                    : row.Status === 'Overwrite'
                        ? jQuery('<span class="badge bg-warning text-dark">Ghi đè</span>')
                        : row.Status === 'Skipped'
                            ? jQuery('<span class="badge bg-secondary">Bỏ qua</span>')
                            : jQuery('<span class="badge bg-danger">Lỗi</span>');

                const $tr = jQuery('<tr></tr>');
                if (row.Status === 'Error') $tr.addClass('table-danger');
                else if (row.Status === 'Overwrite') $tr.addClass('table-warning');

                const scoreText = row.NewScore != null
                    ? (row.MaxScore != null ? (row.NewScore + ' / ' + row.MaxScore) : String(row.NewScore))
                    : '—';
                const $statusCell = jQuery('<td></td>').append(statusBadge);
                if (row.Message) {
                    $statusCell.append(jQuery('<div class="text-muted mt-1" style="font-size:0.78rem;"></div>').text(row.Message));
                }

                $tr.append(
                    jQuery('<td></td>').text(row.RowNumber),
                    jQuery('<td></td>').text(row.StudentName || row.FileName || '—'),
                    jQuery('<td></td>').text(row.ClassName || '—'),
                    jQuery('<td></td>').text(row.DisplayOrder ? ('Câu ' + row.DisplayOrder) : (row.QuestionId ? ('#' + row.QuestionId) : '—')),
                    jQuery('<td class="fw-semibold"></td>').text(scoreText),
                    jQuery('<td style="max-width:260px; white-space:pre-wrap;"></td>').text(row.Feedback || ''),
                    $statusCell
                );
                $tbody.append($tr);
            });
            $table.append($tbody);
            $container.append($table);

            const canCommit = data.ValidCount > 0;
            $('#btn-commit-practice-grade-import')
                .prop('disabled', !canCommit)
                .text(canCommit ? ('Xác nhận nhập ' + data.ValidCount + ' dòng hợp lệ') : 'Xác nhận nhập điểm');
        }

        function setContext(context) {
            selection = context;
            const { examId, examTitle, classId, classLabel } = context || {};
            $('#import-grade-exam-title').text(examId == null ? '' : examTitle + ' (ID: ' + examId + ')');
            const $scope = $('#import-grade-template-scope');
            $scope.find('option[value="class"]')
                .prop('disabled', classId == null)
                .text(classId == null ? 'Lớp đang chọn (chưa chọn lớp)' : 'Lớp đang chọn (' + classLabel + ')');
            $scope.val(classId == null ? 'all' : 'class');
            $('#practice-grade-import-file').val('');
            resetPracticeGradeImportUi();
        }

        $('#practice-grade-import-file').on('change', function () {
            resetPracticeGradeImportUi();
        });

        $('#btn-download-practice-grade-template').on('click', function () {
            const examId = selection?.examId;
            if (examId == null) return;
            const scope = $('#import-grade-template-scope').val();
            const classId = scope === 'class' ? selection.classId : null;
            let url = root.dataset.templateUrl + '?examId=' + encodeURIComponent(examId);
            if (classId != null) url += '&classId=' + encodeURIComponent(classId);
            window.location.href = url;
        });

        function buildPracticeGradeImportFormData() {
            const file = $('#practice-grade-import-file')[0].files[0];
            if (selection?.examId == null || !file) return null;
            const fd = new FormData();
            fd.append('__RequestVerificationToken', $('input[name="__RequestVerificationToken"]').val());
            fd.append('examId', selection.examId);
            fd.append('file', file);
            return fd;
        }

        $('#btn-preview-practice-grade-import').on('click', function () {
            const fd = buildPracticeGradeImportFormData();
            if (!fd) {
                showPracticeGradeImportAlert('warning', 'Vui lòng chọn tệp Excel (.xlsx) trước khi kiểm tra.');
                return;
            }
            const context = selection;
            const $file = $('#practice-grade-import-file').prop('disabled', true);
            const $btn = jQuery(this).prop('disabled', true).text('Đang kiểm tra...');
            resetPracticeGradeImportUi();
            jQuery.ajax({
                url: root.dataset.previewUrl,
                type: 'POST',
                data: fd,
                processData: false,
                contentType: false
            }).done(function (res) {
                if (selection !== context) return;
                if (res && res.IsSuccess && res.Data) {
                    if (res.Data.ErrorCount > 0 && res.Data.ValidCount > 0) {
                        showPracticeGradeImportAlert('warning', 'Có ' + res.Data.ErrorCount + ' dòng lỗi sẽ bị bỏ qua. Bạn có thể bấm Xác nhận để nhập ' + res.Data.ValidCount + ' dòng hợp lệ.');
                    } else if (res.Data.ErrorCount > 0) {
                        showPracticeGradeImportAlert('danger', 'Tệp chưa có dòng hợp lệ nào để nhập. Vui lòng xem cột Trạng thái bên dưới.');
                    } else if (res.Data.ValidCount > 0) {
                        showPracticeGradeImportAlert('success', 'Tất cả ' + res.Data.ValidCount + ' dòng hợp lệ và sẵn sàng nhập điểm.');
                    } else {
                        showPracticeGradeImportAlert('info', 'Không có dòng nào có điểm cần cập nhật.');
                    }
                    renderPracticeGradeImportPreview(res.Data);
                } else {
                    showPracticeGradeImportAlert('danger', (res && res.Message) || 'Không thể đọc tệp Excel.');
                }
            }).fail(function () {
                if (selection === context) showPracticeGradeImportAlert('danger', 'Lỗi kết nối máy chủ khi kiểm tra tệp Excel.');
            }).always(function () {
                $file.prop('disabled', false);
                $btn.prop('disabled', false).text('Kiểm tra tệp (Xem trước)');
            });
        });

        $('#btn-commit-practice-grade-import').on('click', function () {
            const fd = buildPracticeGradeImportFormData();
            if (!fd) return;
            const context = selection;
            const $file = $('#practice-grade-import-file').prop('disabled', true);
            const $btn = jQuery(this);
            let succeeded = false;
            const commitLabel = $btn.text();
            const canCommit = !$btn.prop('disabled');
            $btn.prop('disabled', true).text('Đang nhập điểm...');
            const $previewBtn = $('#btn-preview-practice-grade-import').prop('disabled', true);
            jQuery.ajax({
                url: root.dataset.commitUrl,
                type: 'POST',
                data: fd,
                processData: false,
                contentType: false
            }).done(function (res) {
                if (selection !== context) {
                    if (res && res.IsSuccess && res.Data) onCommitted(res, context);
                    return;
                }
                if (res && res.IsSuccess && res.Data) {
                    succeeded = true;
                    resetPracticeGradeImportUi();
                    $('#practice-grade-import-file').val('');
                    showPracticeGradeImportAlert('success', res.Message || ('Đã lưu ' + res.Data.AppliedCount + ' bài thực hành.'));
                    onCommitted(res, context);
                } else {
                    showPracticeGradeImportAlert('danger', (res && res.Message) || 'Không thể lưu điểm từ tệp Excel.');
                }
            }).fail(function () {
                if (selection === context) showPracticeGradeImportAlert('danger', 'Lỗi kết nối máy chủ khi lưu điểm từ tệp Excel.');
            }).always(function () {
                $file.prop('disabled', false);
                $previewBtn.prop('disabled', false);
                if (selection === context && canCommit && !succeeded) $btn.prop('disabled', false).text(commitLabel);
            });
        });

        return { setContext };
    };
})(window, window.jQuery);
