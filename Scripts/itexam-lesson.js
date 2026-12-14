(function () {
    'use strict';

    function send(message) {
        if (window.parent !== window) window.parent.postMessage(message, '*');
    }

    window.ITExamLesson = {
        checkpoint: function (id, answer) {
            send({ type: 'itexam:checkpoint', id: id, answer: answer });
        },
        finish: function () {
            send({ type: 'itexam:finish' });
        }
    };

    function observe() {
        var lastHeight = 0;
        function resize() {
            var body = document.body;
            if (!body) return;
            var bounds = body.getBoundingClientRect();
            var height = Math.ceil(Math.max(document.documentElement.scrollHeight,
                Math.max(bounds.height, body.scrollHeight) + bounds.top + window.scrollY));
            if (height !== lastHeight) {
                lastHeight = height;
                send({ type: 'itexam:resize', height: height });
            }
        }

        resize();
        window.addEventListener('load', resize);
        if (window.ResizeObserver) new ResizeObserver(resize).observe(document.body);
    }

    document.addEventListener('DOMContentLoaded', observe);
})();
