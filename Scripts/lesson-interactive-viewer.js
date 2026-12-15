(function () {
    'use strict';

    document.querySelectorAll('[data-interactive-viewer]').forEach(function (viewer) {
        var template = viewer.querySelector('[data-interactive-frame]');
        var frame = template.content.querySelector('iframe').cloneNode();
        var status = viewer.querySelector('[data-interactive-status]');
        var fullscreen = viewer.querySelector('[data-interactive-fullscreen]');
        var checkpoints = new Set();
        var loads = 0;
        var blocked = false;

        frame.addEventListener('load', function () {
            if (blocked || ++loads === 1) return;
            blocked = true;
            frame.src = 'about:blank';
            frame.hidden = true;
            fullscreen.hidden = true;
            status.textContent = 'Bài học đã cố chuyển sang trang khác nên đã bị chặn. Hãy tải lại trang.';
        });

        var options = viewer.dataset || {};
        var pending = new Set();
        var states = new Map();
        var completed = false;
        var progress = viewer.querySelector('[data-interactive-progress]');
        var count = viewer.querySelector('[data-interactive-count]');
        var toggle = viewer.querySelector('[data-interactive-details-toggle]');
        var details = viewer.querySelector('[data-interactive-details]');
        if (toggle && details) {
            toggle.addEventListener('click', function () {
                details.hidden = !details.hidden;
                toggle.setAttribute('aria-expanded', String(!details.hidden));
                toggle.textContent = details.hidden ? 'Xem chi tiết' : 'Thu gọn';
            });
        }
        if (options.submitUrl) {
            viewer.querySelectorAll('[data-checkpoint-key]').forEach(function (element) {
                states.set(element.dataset.checkpointKey, element);
            });
        }

        async function submit(message) {
            var state = states.get(message.id);
            if (!state || pending.has(message.id)) return;
            var answer;
            try {
                answer = JSON.stringify(message.answer);
            } catch (_) { return; }
            if (!answer || answer.length > 4096) return;
            pending.add(message.id);
            try {
                var token = document.querySelector('#lesson-antiforgery-form input[name="__RequestVerificationToken"]');
                var body = new URLSearchParams({
                    __RequestVerificationToken: token.value,
                    LessonId: options.lessonId, Version: options.version, CheckpointId: message.id, AnswerJson: answer
                });
                var response = await fetch(options.submitUrl, { method: 'POST', body: body, credentials: 'same-origin' });
                var result = await response.json();
                if (blocked) return;
                if (!result.IsSuccess) {
                    status.textContent = result.Message || 'Không thể kiểm tra câu trả lời.';
                    frame.contentWindow.postMessage({ type: 'itexam:checkpoint-result', id: message.id,
                        error: status.textContent }, '*');
                    return;
                }
                var data = result.Data;
                if (data.Verified) {
                    state.dataset.verified = '1';
                    state.classList.add('text-success');
                    state.querySelector('[data-checkpoint-pending]').hidden = true;
                    state.querySelector('[data-checkpoint-done]').hidden = false;
                }
                state.querySelector('[data-checkpoint-retry]').hidden = state.dataset.verified === '1';
                progress.value = Math.max(progress.value, data.VerifiedCount);
                count.textContent = progress.value + ' / ' + progress.max;
                count.classList.toggle('text-success', progress.value === progress.max);
                if (data.Completed && !completed) {
                    completed = true;
                    document.dispatchEvent(new Event('itexam:lesson-completed'));
                }
                status.textContent = completed ? 'Đã hoàn thành bài học.' : '';
                frame.contentWindow.postMessage({ type: 'itexam:checkpoint-result', id: message.id,
                    verified: data.Verified, completed: completed }, '*');
            } catch (_) {
                if (blocked) return;
                status.textContent = 'Không thể kết nối để kiểm tra câu trả lời.';
                frame.contentWindow.postMessage({ type: 'itexam:checkpoint-result', id: message.id,
                    error: status.textContent }, '*');
            } finally {
                pending.delete(message.id);
            }
        }

        window.addEventListener('message', function (event) {
            if (blocked || event.source !== frame.contentWindow || !event.data) return;
            var message = event.data;
            if (message.type === 'itexam:resize' && Number.isFinite(message.height)) {
                var minHeight = Math.max(320, Math.ceil(window.innerHeight * 0.75));
                frame.height = Math.max(minHeight, Math.min(1600, Math.ceil(message.height)));
            } else if (message.type === 'itexam:checkpoint' &&
                typeof message.id === 'string' && message.id.length > 0 && message.id.length <= 128) {
                if (options.submitUrl) submit(message);
                else {
                    if (checkpoints.size < 100) checkpoints.add(message.id);
                    status.textContent = 'Đã nhận ' + checkpoints.size + ' checkpoint (chưa xác minh).';
                }
            } else if (message.type === 'itexam:finish') {
                if (!options.submitUrl) status.textContent = 'Đã nhận yêu cầu kết thúc. Tiến độ chưa được xác minh.';
            }
        });

        fullscreen.hidden = !document.fullscreenEnabled || !frame.requestFullscreen;
        fullscreen.addEventListener('click', function () {
            frame.requestFullscreen().catch(function () {
                status.textContent = 'Không thể mở chế độ toàn màn hình.';
            });
        });
        frame.src = frame.dataset.frameUrl;
        template.replaceWith(frame);
    });
})();
