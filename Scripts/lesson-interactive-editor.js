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
    const $videoAi = $('#lesson-video-ai');
    const $videoAiResult = $('#lesson-video-ai-result');
    const $videoAiFill = $('#lesson-video-ai-fill');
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
            row.querySelector('[data-time]').value = question.time;
            row.querySelector('[data-prompt]').value = question.prompt;
            row.querySelectorAll('[data-option]').forEach((input, i) => { input.value = question.options[i] || ''; });
            row.querySelector('[data-correct]').value = question.correct;
        }
        row.querySelector('[data-remove]').addEventListener('click', () => row.remove());
        $videoQuestions[0].appendChild(row);
    }

    $('#lesson-video-add').on('click', function () {
        if ($videoQuestions[0].children.length < 50) addVideoQuestion();
    });

    function parseAiVideoQuestions(text) {
        const json = text.trim().replace(/^```(?:json)?\s*([\s\S]*?)\s*```$/i, '$1');
        if (!json) throw new Error('Hãy dán kết quả AI trước khi điền câu hỏi.');

        let entries;
        try { entries = JSON.parse(json); }
        catch (_) { throw new Error('Kết quả AI không phải JSON hợp lệ. Hãy sao chép lại toàn bộ mảng JSON.'); }
        if (!Array.isArray(entries) || entries.length < 1 || entries.length > 50)
            throw new Error('Kết quả AI phải là một mảng JSON chứa từ 1 đến 50 câu hỏi.');

        const times = new Set();
        const questions = entries.map((entry, i) => {
            const error = message => new Error('Câu ' + (i + 1) + ': ' + message);
            if (!entry || typeof entry !== 'object' || Array.isArray(entry))
                throw error('phải là một đối tượng JSON.');

            const time = typeof entry.time === 'string' ? entry.time.trim() : '';
            const match = /^([0-9]{2,4}):([0-5][0-9])$/.exec(time);
            if (!match) throw error('mốc thời gian phải theo dạng mm:ss (phút có 2–4 chữ số, giây từ 00 đến 59).');
            const seconds = Number(match[1]) * 60 + Number(match[2]);
            if (times.has(seconds)) throw error('mốc thời gian trùng với một câu trước đó.');
            times.add(seconds);

            const prompt = typeof entry.prompt === 'string' ? entry.prompt.trim() : '';
            if (!prompt || prompt.length > 500 || /[\r\n]/.test(prompt))
                throw error('nội dung câu hỏi phải có từ 1 đến 500 ký tự trên một dòng.');

            if (!Array.isArray(entry.options) || entry.options.length < 2 || entry.options.length > 4)
                throw error('cần có từ 2 đến 4 lựa chọn.');
            const options = entry.options.map(option => typeof option === 'string' ? option.trim() : '');
            if (options.some(option => !option || option.length > 200 || /[\r\n]/.test(option)))
                throw error('mỗi lựa chọn phải có từ 1 đến 200 ký tự trên một dòng.');
            if (new Set(options.map(option => option.toUpperCase())).size !== options.length)
                throw error('các lựa chọn phải khác nhau (không phân biệt hoa thường).');
            if (JSON.stringify(options).replace(/[\u0085\u2028\u2029]/g, '\\u0000').length > 2000)
                throw error('phần lựa chọn quá dài sau khi mã hóa JSON.');
            if (!Number.isInteger(entry.correct) || entry.correct < 0 || entry.correct >= options.length)
                throw error('chỉ số đáp án đúng phải là số nguyên từ 0 đến ' + (options.length - 1) + '.');

            return { time: time, prompt: prompt, options: options, correct: entry.correct };
        });
        if (JSON.stringify(questions).length > 128 * 1024)
            throw new Error('Kết quả AI quá dài. Hãy giảm số câu hỏi hoặc rút ngắn nội dung.');
        return questions;
    }

    $videoAiFill.on('click', function () {
        let questions;
        try { questions = parseAiVideoQuestions($videoAiResult.val()); }
        catch (error) {
            $videoStatus.text(error.message);
            return;
        }
        $videoQuestions.empty();
        questions.forEach(addVideoQuestion);
        $videoStatus.text('Đã điền ' + questions.length + ' câu hỏi. Hãy kiểm tra nội dung, đáp án và mốc thời gian trước khi lưu.');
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
            $videoAi.prop('open', false);
            $videoAiResult.val('');
            $videoAiFill.prop('disabled', isVideo && editing);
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
                    if (isVideo) $videoAiFill.prop('disabled', false);
                    if (!data) {
                        $loadStatus.text('Chưa có nội dung tương tác đã lưu.');
                        return;
                    }
                    if (isVideo) {
                        $videoQuestions.empty();
                        $videoUrl.val('https://www.youtube.com/watch?v=' + data.YouTubeVideoId);
                        data.Checkpoints.forEach(function (question) {
                            const seconds = question.VideoTimeSeconds;
                            addVideoQuestion({
                                time: String(Math.floor(seconds / 60)).padStart(2, '0') + ':' + String(seconds % 60).padStart(2, '0'),
                                prompt: question.Prompt,
                                options: JSON.parse(question.VideoOptionsJson),
                                correct: JSON.parse(question.AnswerJson)
                            });
                        });
                        version = data.Version;
                        $loadStatus.text('Phiên bản đã lưu: ' + version);
                        return;
                    }
                    checkpointKeys = data.Checkpoints.map(entry => entry.Key);
                    $keys.val(checkpointKeys.join('\n'));
                    const entries = data.Checkpoints.map(function (entry) {
                        const checkpoint = { id: entry.Key, prompt: entry.Prompt, answer: JSON.parse(entry.AnswerJson) };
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
                    if (request !== editRequest) return;
                    if (isVideo) $videoAiFill.prop('disabled', false);
                    $loadStatus.text('Không thể tải checkpoint. Hãy mở lại bài học để thử lại.');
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
                const remainingKeys = new Set(checkpointKeys);
                if (!Array.isArray(change) || change.length !== checkpointKeys.length ||
                    change.some(entry => !entry || typeof entry !== 'object' || Array.isArray(entry) || !remainingKeys.delete(entry.id))) {
                    throw new Error('Muốn thay đổi mã checkpoint, hãy tải lại tệp HTML với danh sách mã mới.');
                }
                data.append('InteractiveVersion', version);
                data.append('InteractiveCheckpointsJson', JSON.stringify(change));
            }
            return { data: data, processData: false, contentType: false };
        }
    };
}
