function createLessonInteractiveEditor($, checkpointsUrl, getAntiForgeryToken, maxBytes) {
    const richText = 'RichText';
    const interactive = 'InteractiveHtml';
    const $type = $('#lesson-content-type');
    const $richText = $('#lesson-rich-text-fields');
    const $fields = $('#lesson-interactive-fields');
    const $file = $('#lesson-interactive-file');
    const $paste = $('#lesson-interactive-paste');
    const $current = $('#lesson-interactive-current');
    const $checkpoints = $('#lesson-interactive-checkpoints');
    const $keys = $('#lesson-interactive-keys');
    const $status = $('#lesson-interactive-status');
    let editRequest = 0;
    let version = null;
    let originalCheckpoints = '';
    let checkpointKeys = [];

    function selectedFile() {
        return $file[0].files[0];
    }

    function toggleFields() {
        const isInteractive = $type.val() === interactive;
        $richText.prop('hidden', isInteractive);
        $fields.prop('hidden', !isInteractive);
    }

    function toggleCheckpoints() {
        $checkpoints.prop('disabled', !!selectedFile() || !!$paste.val().trim());
    }

    $type.on('change', toggleFields);
    $file.on('change', toggleCheckpoints);
    $paste.on('input', toggleCheckpoints);

    return {
        setLesson: function (id, isInteractive) {
            const request = ++editRequest;
            const editing = id !== null;
            version = null;
            originalCheckpoints = '';
            checkpointKeys = [];
            $type.val(isInteractive ? interactive : richText).prop('disabled', editing);
            $file.val('');
            $paste.val('');
            $status.text('');
            $checkpoints.val('').prop('disabled', false);
            $keys.val('');
            $current.prop('hidden', true);
            toggleFields();

            if (!editing || !isInteractive) return;
            $status.text('Đang tải checkpoint…');
            $.post(checkpointsUrl, { lessonId: id, __RequestVerificationToken: getAntiForgeryToken() }, null, 'json')
                .done(function (data) {
                    if (request !== editRequest) return;
                    if (!data) {
                        $status.text('Chưa có bản HTML đã lưu.');
                        return;
                    }
                    checkpointKeys = data.Checkpoints.map(entry => entry.Key);
                    $keys.val(checkpointKeys.join('\n'));
                    const entries = data.Checkpoints.map(function (entry) {
                        const checkpoint = { prompt: entry.Prompt, answer: JSON.parse(entry.AnswerJson) };
                        if (entry.IgnoreAnswerOrder) checkpoint.ignoreOrder = true;
                        return checkpoint;
                    });
                    version = data.Version;
                    originalCheckpoints = JSON.stringify(entries, null, 2);
                    $checkpoints.val(originalCheckpoints);
                    $current.prop('hidden', false);
                    $status.text('Phiên bản đã lưu: ' + version);
                    toggleCheckpoints();
                }).fail(function () {
                    if (request === editRequest) $status.text('Không thể tải checkpoint. Hãy mở lại bài học để thử lại.');
                });
        },

        buildSubmission: function (fields) {
            const file = selectedFile();
            const html = $paste.val();
            const pasted = !!html.trim();
            if (file && pasted) throw new Error('Chỉ chọn một cách: tải tệp HTML hoặc dán mã.');
            if (file && !/\.html$/i.test(file.name)) throw new Error('Chỉ hỗ trợ tệp .html.');
            const payload = file || (pasted ? new Blob([html], { type: 'text/html;charset=UTF-8' }) : null);
            if (payload && (payload.size === 0 || payload.size > maxBytes)) {
                throw new Error('Tệp HTML phải có dung lượng từ 1 byte đến 3 MB.');
            }

            const data = new FormData();
            Object.keys(fields).forEach(function (key) {
                data.append(key, fields[key] == null ? '' : fields[key]);
            });
            if (payload) {
                data.append('interactiveFile', payload, file ? file.name : 'bai-hoc.html');
            } else if (version !== null && $checkpoints.val() !== originalCheckpoints) {
                let change;
                try { change = JSON.parse($checkpoints.val()); }
                catch (_) { throw new Error('Danh sách checkpoint phải là JSON hợp lệ.'); }
                if (!Array.isArray(change) || change.length !== checkpointKeys.length ||
                    change.some(entry => !entry || typeof entry !== 'object' || Array.isArray(entry) || 'id' in entry)) {
                    throw new Error('Muốn thay đổi mã checkpoint, hãy tải lại tệp HTML với danh sách mã mới.');
                }
                const edits = change.map((entry, i) => Object.assign({ id: checkpointKeys[i] }, entry));
                data.append('InteractiveVersion', version);
                data.append('InteractiveCheckpointsJson', JSON.stringify(edits));
            }
            return { data: data, processData: false, contentType: false };
        }
    };
}
