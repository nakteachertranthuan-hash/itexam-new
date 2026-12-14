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

        window.addEventListener('message', function (event) {
            if (blocked || event.source !== frame.contentWindow || !event.data) return;
            var message = event.data;
            if (message.type === 'itexam:resize' && Number.isFinite(message.height)) {
                var minHeight = Math.max(320, Math.ceil(window.innerHeight * 0.75));
                frame.height = Math.max(minHeight, Math.min(1600, Math.ceil(message.height)));
            } else if (message.type === 'itexam:checkpoint' &&
                typeof message.id === 'string' && message.id.length > 0 && message.id.length <= 128) {
                if (checkpoints.size < 100) checkpoints.add(message.id);
                status.textContent = 'Đã nhận ' + checkpoints.size + ' checkpoint (chưa xác minh).';
            } else if (message.type === 'itexam:finish') {
                status.textContent = 'Đã nhận yêu cầu kết thúc. Tiến độ chưa được xác minh.';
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
