/*

    Tooplate 2169 Hustle Bee

    https://www.tooplate.com/view/2169-hustle-bee

    Free HTML CSS Template

*/

function observeMediaChange(mediaQuery, callback) {
  if (mediaQuery.addEventListener) {
    mediaQuery.addEventListener('change', callback);
  } else {
    mediaQuery.addListener(callback);
  }
}

// ===== NAV =====
const nav = document.getElementById('nav');
const navToggle = document.getElementById('navToggle');
const navLinks = document.getElementById('navLinks');
if (nav && navToggle && navLinks) {
window.addEventListener('scroll', () => nav.classList.toggle('scrolled', window.scrollY > 40));
const compactNav = window.matchMedia('(max-width: 991.98px)');
function setNavOpen(open) {
  navToggle.classList.toggle('active', open);
  navLinks.classList.toggle('open', open);
  navToggle.setAttribute('aria-expanded', String(open));
}
navToggle.addEventListener('click', () => setNavOpen(!navLinks.classList.contains('open')));
navLinks.querySelectorAll('a').forEach(link => link.addEventListener('click', () => {
  if (compactNav.matches) setNavOpen(false);
}));
observeMediaChange(compactNav, () => setNavOpen(false));
nav.addEventListener('focusout', event => {
  if (!nav.contains(event.relatedTarget) && navLinks.classList.contains('open')) {
    setNavOpen(false);
  }
});
nav.addEventListener('keydown', event => {
  if (event.key === 'Escape' && navLinks.classList.contains('open') && !event.defaultPrevented) {
    setNavOpen(false);
    navToggle.focus();
  }
});
}

// ===== SCROLL REVEAL =====
const observer = new IntersectionObserver((entries) => {
  entries.forEach(e => { if (e.isIntersecting) e.target.classList.add('visible'); });
}, { threshold: 0.12, rootMargin: '0px 0px -30px 0px' });
document.querySelectorAll('.reveal, .reveal-scale').forEach(el => observer.observe(el));

// ===== ACTIVE NAV LINK =====
const sections = document.querySelectorAll('section[id]');
const navLinkList = document.querySelectorAll('.nav-links a');
window.addEventListener('scroll', () => {
  let current = '';
  sections.forEach(s => { if (scrollY >= s.offsetTop - 120) current = s.id; });
  navLinkList.forEach(link => {
    link.style.color = ''; link.style.background = '';
    if (link.getAttribute('href') === '#' + current && !link.classList.contains('nav-cta')) {
      link.style.color = 'var(--dark)'; link.style.background = 'var(--honey-glow)';
    }
  });
});


const EditorHelper = {
    currentSelector: '.tinymce-editor',
    isStyleInjected: false,

    defaultOptions: {
        selector: '.tinymce-editor',
        license_key: 'gpl',
        menubar: false,
        inline: true,

        // KÍCH HOẠT TÍNH NĂNG GOM NÚT THỪA VÀO DẤU BA CHẤM '...'
        toolbar_mode: 'floating',

        autoresize_bottom_margin: 15,
        plugins: [
            "autoresize", "advlist", "anchor", "autolink", "charmap", "code", "fullscreen",
            "help", "image", "insertdatetime", "link", "lists", "media",
            "preview", "searchreplace", "table", "visualblocks",
        ],
        toolbar: "undo redo | styles | bold italic underline strikethrough | forecolor backcolor | alignleft aligncenter alignright alignjustify | bullist numlist outdent indent | link image",
    },

    injectStyles: function () {
        if (this.isStyleInjected) return;

        const css = `
            /* Khung div nhập liệu tự co giãn theo view */
            .tinymce-editor {
              border: 1px solid #ccc;
              padding: 12px;
              min-height: 100px;
              background: #fff;
              margin-bottom: 20px;
              box-sizing: border-box;
            }

            /* Trả lại thuộc tính CSS nguyên bản cho TinyMCE tính toán dấu ... */
            .tox-tinymce-inline {
              box-shadow: 0 2px 8px rgba(0,0,0,0.15) !important;
              border: 1px solid #ccc !important;
            }
        `;

        $('<style>')
            .prop('type', 'text/css')
            .html(css)
            .appendTo('head');

        this.isStyleInjected = true;
    },

    init: function (customOptions) {
        this.injectStyles();
        let config = $.extend(true, {}, this.defaultOptions, customOptions || {});
        this.currentSelector = config.selector;
        return this.bindNewElements(config);
    },

    bindNewElements: function (customConfig) {
        let config = customConfig || $.extend(true, {}, this.defaultOptions, { selector: this.currentSelector });
        let targetSelector = this.currentSelector;
        const pendingEditors = [];

        $(targetSelector).each(function () {
            let $el = $(this);

            if ($el.hasClass('mce-content-body') || $el.data('tinymce-initialized')) {
                return;
            }

            let elementId = $el.attr('id');
            if (!elementId) {
                elementId = 'tiny-editor-' + Math.random().toString(36).substring(2, 9);
                $el.attr('id', elementId);
            }

            // Bản sao cấu hình riêng cho phần tử này
            let localConfig = $.extend(true, {}, config);
            delete localConfig.selector;
            localConfig.target = $el[0];

            // CẤU HÌNH QUAN TRỌNG: Giới hạn độ rộng tối đa của Toolbar bằng đúng độ rộng thực tế của DIV
            let currentWidth = $el.outerWidth();
            localConfig.width = currentWidth;

            // Đăng ký sự kiện cập nhật lại độ rộng khi người dùng thay đổi kích thước cửa sổ (Responsive)
            $(window).off('resize.tinymce_' + elementId).on('resize.tinymce_' + elementId, function () {
                let editor = tinymce.get(elementId);
                if (editor && editor.inline) {
                    let newWidth = $el.outerWidth();
                    // Giới hạn chiều rộng vùng chứa giao diện trực tiếp qua CSS của lớp bọc
                    $('.tox-tinymce-inline').css('max-width', newWidth + 'px');
                }
            });

            pendingEditors.push(tinymce.init(localConfig));
            $el.data('tinymce-initialized', true);
        });
        return Promise.all(pendingEditors);
    },

    setContent: function (id, htmlContent) {
        if (id.startsWith("#")) id = id.substring(1);
        let editor = tinymce.get(id);
        if (editor) {
            editor.setContent(htmlContent || '');
        } else {
            $('#' + id).html(htmlContent || '');
        }
    },

    getContent: function (id) {
        if (id.startsWith("#")) id = id.substring(1);
        let editor = tinymce.get(id);
        if (editor) {
            return editor.getContent();
        } else {
            return $('#' + id).html();
        }
    },

    clearAll: function (customSelector) {
        if (typeof tinymce !== 'undefined' && tinymce.editors.length > 0) {
            tinymce.editors.forEach(function (editor) {
                editor.setContent('');
            });
        }
        let target = customSelector || this.currentSelector;
        $(target).each(function () {
            if ($(this).is('input, textarea')) {
                $(this).val('');
            } else {
                $(this).html('');
            }
        });
    }
};