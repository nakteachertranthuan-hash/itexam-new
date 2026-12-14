(function () {
    'use strict';

    document.querySelectorAll('[data-interactive-viewer]').forEach(function (viewer) {
        var frame = viewer.querySelector('iframe');
        var status = viewer.querySelector('[data-interactive-status]');
        var fullscreen = viewer.querySelector('[data-interactive-fullscreen]');
        var checkpoints = new Set();

        window.addEventListener('message', function (event) {
            if (event.source !== frame.contentWindow || !event.data) return;
            var message = event.data;
            if (message.type === 'itexam:resize' && Number.isFinite(message.height)) {
                frame.height = Math.min(1600, Math.max(320, Math.ceil(message.height)));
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
    });
})();
