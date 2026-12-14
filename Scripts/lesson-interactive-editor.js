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
    const $videoFields = $('#lesson-video-fields');
    const $videoUrl = $('#lesson-youtube-url');
    const $videoQuestions = $('#lesson-video-questions');
    const $videoStatus = $('#lesson-video-status');
    let editRequest = 0;
    let version = null;
    let originalCheckpoints = '';
    let checkpointKeys = [];

    function selectedFile() {
        return $file[0].files[0];
    }

    function toggleFields() {
        const isInteractive = $type.val() === interactive;
        const isVideo = $type.val() === 'Video';
        $richText.prop('hidden', isInteractive || isVideo);
        $fields.prop('hidden', !isInteractive);
        $videoFields.prop('hidden', !isVideo);
    }

    function toggleCheckpoints() {
        $checkpoints.prop('disabled', !!selectedFile() || !!$paste.val().trim());
    }

    $type.on('change', toggleFields);
    $file.on('change', toggleCheckpoints);
    $paste.on('input', toggleCheckpoints);

    function addVideoQuestion(question) {
        const template = document.getElementById('lesson-video-question-template');
        const row = template.content.firstElementChild.cloneNode(true);
        if (question) {
            const seconds = question.VideoTimeSeconds;
            row.querySelector('[data-time]').value = String(Math.floor(seconds / 60)).padStart(2, '0') + ':' +
                String(seconds % 60).padStart(2, '0');
            row.querySelector('[data-prompt]').value = question.Prompt;
            const choices = JSON.parse(question.VideoOptionsJson);
            row.querySelectorAll('[data-option]').forEach((input, i) => { input.value = choices[i] || ''; });
            row.querySelector('[data-correct]').value = JSON.parse(question.AnswerJson);
        }
        row.querySelector('[data-remove]').addEventListener('click', () => row.remove());
        $videoQuestions[0].appendChild(row);
    }

    $('#lesson-video-add').on('click', function () {
        if ($videoQuestions[0].children.length < 50) addVideoQuestion();
    });

    return {
        setLesson: function (id, isInteractive, isVideo) {
            const request = ++editRequest;
            const editing = id !== null;
            version = null;
            originalCheckpoints = '';
            checkpointKeys = [];
            $type.val(isVideo ? 'Video' : isInteractive ? interactive : richText).prop('disabled', editing);
            $videoUrl.val('');
            $videoQuestions.empty();
            $videoStatus.text('');
            $file.val('');
            $paste.val('');
            $status.text('');
            $checkpoints.val('').prop('disabled', false);
            $keys.val('');
            $current.prop('hidden', true);
            toggleFields();

            if (!editing || (!isInteractive && !isVideo)) return;
            const $loadStatus = isVideo ? $videoStatus : $status;
            $loadStatus.text('Đang tải checkpoint…');
            $.post(checkpointsUrl, { lessonId: id, __RequestVerificationToken: getAntiForgeryToken() }, null, 'json')
                .done(function (data) {
                    if (request !== editRequest) return;
                    if (!data) {
                        $loadStatus.text('Chưa có nội dung tương tác đã lưu.');
                        return;
                    }
                    if (isVideo) {
                        $videoQuestions.empty();
                        $videoUrl.val('https://www.youtube.com/watch?v=' + data.YouTubeVideoId);
                        data.Checkpoints.forEach(addVideoQuestion);
                        version = data.Version;
                        $loadStatus.text('Phiên bản đã lưu: ' + version);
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
                    if (request === editRequest) $loadStatus.text('Không thể tải checkpoint. Hãy mở lại bài học để thử lại.');
                });
        },

        buildVideoSubmission: function (fields) {
            if (fields.Id !== null && version === null) throw new Error('Hãy đợi tải phiên bản video đã lưu.');
            const rows = Array.from($videoQuestions[0].children);
            const questions = rows.map(row => {
                const read = selector => row.querySelector(selector).value.trim();
                const options = Array.from(row.querySelectorAll('[data-option]'), input => input.value.trim());
                while (options.length > 2 && !options[options.length - 1]) options.pop();
                const correct = Number(read('[data-correct]'));
                if (options.some(option => !option) || correct >= options.length)
                    throw new Error('Hãy nhập đầy đủ các lựa chọn và chọn một đáp án đúng.');
                return { time: read('[data-time]'), prompt: read('[data-prompt]'), options: options, correct: correct };
            });
            return { data: Object.assign({}, fields, {
                YouTubeUrl: $videoUrl.val(), InteractiveVersion: version, VideoQuestionsJson: JSON.stringify(questions)
            }) };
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
