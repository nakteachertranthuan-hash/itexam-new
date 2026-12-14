(function (root) {
    'use strict';

    function firstUnanswered(questions) {
        return questions.find(question => !question.Verified);
    }

    function controlPlayback(player, questions, active, reachedEnd) {
        var first = firstUnanswered(questions);
        if (reachedEnd) return first || null;
        if (player.getPlaybackRate() > 1) player.setPlaybackRate(1);
        if (!first) return null;
        var duration = player.getDuration();
        if (duration > 0 && first.TimeSeconds >= duration) return null;
        var time = player.getCurrentTime();
        if (active !== first && time < first.TimeSeconds) return null;
        player.pauseVideo();
        if (time > first.TimeSeconds + 0.15) player.seekTo(first.TimeSeconds, true);
        return first;
    }

    function start(rootElement) {
        var options = rootElement.dataset;
        var questions = JSON.parse(rootElement.querySelector('[data-video-questions]').textContent);
        var frame = rootElement.querySelector('iframe');
        var status = rootElement.querySelector('[data-video-status]');
        var progress = rootElement.querySelector('[data-video-progress]');
        var questionPanel = rootElement.querySelector('[data-video-question]');
        var prompt = rootElement.querySelector('[data-video-prompt]');
        var choices = rootElement.querySelector('[data-video-options]');
        var form = rootElement.querySelector('[data-video-answer-form]');
        var submit = form.querySelector('button[type="submit"]');
        var retryEnd = rootElement.querySelector('[data-video-retry-end]');
        var active = null;
        var player;
        var reportingEnd = false;
        var reachedEnd = false;
        var completed = false;

        function allAnswered() {
            return questions.length > 0 && questions.every(question => question.Verified);
        }

        function updateProgress() {
            progress.textContent = questions.filter(question => question.Verified).length + ' / ' + questions.length + ' câu đạt';
        }

        function showQuestion(question) {
            if (!question || question === active) return;
            active = question;
            prompt.textContent = question.Prompt;
            choices.replaceChildren();
            question.Options.forEach(function (text, index) {
                var label = document.createElement('label');
                label.className = 'd-block mt-2';
                var input = document.createElement('input');
                input.type = 'radio';
                input.name = 'video-answer';
                input.value = index;
                input.required = true;
                label.append(input, document.createTextNode(' ' + text));
                choices.append(label);
            });
            questionPanel.hidden = false;
            status.textContent = reachedEnd ? 'Video đã kết thúc. Hãy trả lời các câu hỏi còn lại.' :
                options.submitUrl ? 'Trả lời đúng để xem tiếp.' : 'Xem trước: chọn một đáp án để xem tiếp.';
            choices.querySelector('input').focus();
        }

        function tick() {
            if (reachedEnd || player.getDuration() > 0)
                showQuestion(controlPlayback(player, questions, active, reachedEnd));
        }

        async function post(url, fields) {
            var token = document.querySelector('#lesson-antiforgery-form input[name="__RequestVerificationToken"]');
            var body = new URLSearchParams(Object.assign({
                __RequestVerificationToken: token.value, LessonId: options.lessonId, Version: options.version
            }, fields));
            var response = await fetch(url, { method: 'POST', credentials: 'same-origin', body: body });
            return response.json();
        }

        async function recordEnd() {
            if (!reachedEnd || !allAnswered() || reportingEnd || completed) return;
            if (!options.endUrl) {
                status.textContent = 'Video xem trước đã kết thúc.';
                return;
            }
            reportingEnd = true;
            retryEnd.hidden = true;
            try {
                var result = await post(options.endUrl);
                if (!result.IsSuccess) throw new Error(result.Message);
                completed = true;
                status.textContent = 'Đã hoàn thành bài học.';
                document.dispatchEvent(new Event('itexam:lesson-completed'));
            } catch (error) {
                status.textContent = error.message || 'Không thể lưu hoàn thành video.';
                retryEnd.hidden = false;
            } finally {
                reportingEnd = false;
            }
        }

        form.addEventListener('submit', async function (event) {
            event.preventDefault();
            var selected = choices.querySelector('input:checked');
            if (!selected || !active || submit.disabled) return;
            submit.disabled = true;
            try {
                if (options.submitUrl) {
                    var result = await post(options.submitUrl, { CheckpointId: active.Key, AnswerJson: selected.value });
                    if (!result.IsSuccess) {
                        status.textContent = result.Message || 'Không thể kiểm tra câu trả lời.';
                        return;
                    }
                    if (!result.Data.Verified) {
                        status.textContent = 'Chưa đúng. Em hãy thử lại.';
                        return;
                    }
                }
                active.Verified = true;
                active = null;
                questionPanel.hidden = true;
                updateProgress();
                if (reachedEnd) {
                    tick();
                    await recordEnd();
                    return;
                }
                status.textContent = allAnswered() ? 'Đã trả lời đủ câu hỏi. Hãy xem đến hết video.' : 'Tiếp tục xem video.';
                player.playVideo();
            } catch (_) {
                status.textContent = 'Không thể kết nối để kiểm tra câu trả lời.';
            } finally {
                submit.disabled = false;
            }
        });

        retryEnd.addEventListener('click', recordEnd);
        updateProgress();
        var source = new URL(frame.dataset.videoSrc);
        source.search = new URLSearchParams({ enablejsapi: '1', playsinline: '1', origin: root.location.origin });
        frame.src = source.href;
        player = new root.YT.Player(frame, { events: {
            onReady: function () {
                status.textContent = 'Phát video để bắt đầu.';
                root.setInterval(tick, 150);
            },
            onPlaybackRateChange: function (event) {
                if (event.data > 1) event.target.setPlaybackRate(1);
            },
            onStateChange: function (event) {
                if (event.data === root.YT.PlayerState.ENDED) {
                    var pending = firstUnanswered(questions);
                    var duration = player.getDuration() || player.getCurrentTime();
                    if (pending && pending.TimeSeconds < duration) {
                        reachedEnd = false;
                        player.seekTo(pending.TimeSeconds, true);
                        player.pauseVideo();
                        showQuestion(pending);
                        return;
                    }
                    reachedEnd = true;
                    tick();
                    recordEnd();
                } else if (event.data === root.YT.PlayerState.PLAYING) {
                    tick();
                }
            },
            onError: function () {
                status.textContent = 'Không phát được video. Hãy kiểm tra quyền nhúng và chế độ “Không công khai” trên YouTube.';
            }
        } });
    }

    if (typeof module === 'object' && module.exports) {
        module.exports = controlPlayback;
    } else {
        root.onYouTubeIframeAPIReady = function () {
            document.querySelectorAll('[data-video-lesson]').forEach(start);
        };
    }
})(typeof window === 'undefined' ? null : window);
