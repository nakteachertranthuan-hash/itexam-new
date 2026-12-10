/* Progressive enhancement: native selects remain the source of form values and metadata. */
(function (window, document, $) {
    'use strict';
    if (!window.TomSelect) return;

    var selector = 'select.js-searchable-select';
    var records = new Map();
    var watch = { childList: true, subtree: true, characterData: true, attributes: true,
        attributeFilter: ['disabled', 'hidden', 'selected', 'value', 'label', 'style'] };

    // Tom Select normally moves selected options to the end of the native select.
    // These lists are server-owned: keep their order, metadata and optgroups intact.
    window.TomSelect.define('itexam_native_options', function () {
        this.hook('instead', 'updateOriginalInput', function (opts) {
            var tom = this;
            Array.from(tom.input.options).forEach(function (option) {
                option.selected = tom.items.indexOf(option.value) !== -1;
            });
            if (!tom.items.length) tom.input.selectedIndex = -1;
            if (tom.isSetup && !(opts && opts.silent)) tom.trigger('change', tom.getValue());
        });
    });

    function snapshot(select) {
        return JSON.stringify([select.disabled, Array.from(select.options, function (option) {
            return [option.value, option.text, option.selected, option.disabled, option.hidden,
                option.style.display, option.parentElement.disabled];
        })]);
    }

    function refresh(select) {
        var record = records.get(select);
        if (!record || record.busy || record.state === snapshot(select)) return;
        var tom = select.tomselect;
        var selected = Array.from(select.selectedOptions, function (option) { return option.value; });
        var options = Array.from(select.options).filter(function (option) {
            return !option.hidden && option.style.display !== 'none';
        }).map(function (option, index) {
            return { value: option.value, text: option.text, $option: option, $order: index + 1,
                disabled: option.disabled || !!option.parentElement.disabled };
        });
        record.busy = true;
        record.observer.disconnect();
        try {
            // sync() alone retains removed options. Rebuild silently after AJAX/filter changes.
            tom.clear(true);
            tom.clearOptions();
            tom.addOptions(options);
            tom.setValue(selected, true);
            if (tom.isDisabled !== select.disabled) tom.setDisabled(select.disabled);
            tom.refreshOptions(false);
            record.state = snapshot(select);
        } finally {
            record.busy = false;
            record.observer.observe(select, watch);
        }
    }

    function enhance(select) {
        if (records.has(select) || select.tomselect) return;
        var label = select.labels && select.labels[0];
        // Some existing form labels wrap a field or sit beside it without a for attribute.
        var nearbyLabel = label || (select.parentElement && select.parentElement.querySelector('label'));
        var tom = new window.TomSelect(select, {
            plugins: ['itexam_native_options'],
            create: false,
            allowEmptyOption: true,
            copyClassesToDropdown: false,
            // Auth cards and responsive tables clip descendants with overflow:hidden/auto.
            dropdownParent: 'body',
            maxOptions: null,
            diacritics: true,
            // All options are local: filter before a fast Enter can confirm stale results.
            refreshThrottle: 0,
            placeholder: 'Gõ để tìm kiếm...',
            sortField: [{ field: '$order' }],
            render: {
                no_results: function () { return '<div class="no-results">Không tìm thấy kết quả</div>'; }
            }
        });
        tom.wrapper.classList.add('itexam-searchable-select');
        tom.wrapper.classList.remove('form-select', 'input-field', 'js-searchable-select');
        tom.dropdown.classList.add('itexam-searchable-dropdown');
        tom.on('dropdown_open', function () {
            tom.dropdown.style.font = window.getComputedStyle(tom.control).font;
        });
        tom.control_input.setAttribute('aria-label', select.getAttribute('aria-label') ||
            (nearbyLabel ? nearbyLabel.textContent.trim() : 'Chọn và tìm kiếm'));
        ['aria-describedby', 'aria-invalid'].forEach(function (name) {
            if (select.hasAttribute(name)) tom.control_input.setAttribute(name, select.getAttribute(name));
        });
        if (select.required) tom.control_input.setAttribute('aria-required', 'true');
        // Preserve inline sizing of the original control, including flex toolbars.
        tom.wrapper.style.minWidth = select.style.minWidth;
        tom.wrapper.style.maxWidth = select.style.maxWidth;
        if (select.classList.contains('input-field')) tom.wrapper.classList.add('auth-searchable-select');
        var observer = new MutationObserver(function () { refresh(select); });
        records.set(select, { observer: observer, busy: false, state: null });
        refresh(select);
    }

    function scan(root) {
        if (root.matches && root.matches(selector)) enhance(root);
        if (root.querySelectorAll) root.querySelectorAll(selector).forEach(enhance);
    }

    // jQuery .val(value) deliberately emits no change event. Keep edit/reset forms in sync
    // without firing their change handlers or changing behavior for other selects.
    if ($ && $.valHooks && $.valHooks.select) {
        var originalSet = $.valHooks.select.set;
        $.valHooks.select.set = function (select, value) {
            var result = originalSet.apply(this, arguments);
            refresh(select);
            return result;
        };
        // Editor reset buttons use .prop('selectedIndex', 0), which mutates no attribute.
        var indexHook = $.propHooks.selectedIndex || {};
        var originalIndexSet = indexHook.set;
        $.propHooks.selectedIndex = Object.assign({}, indexHook, {
            set: function (select, value, name) {
                var result = originalIndexSet && originalIndexSet.apply(this, arguments);
                if (result === undefined) result = (select[name] = value);
                refresh(select);
                return result;
            }
        });
        $(document).on('change.itexamSearchableSelect', selector, function () { refresh(this); });
    }
    document.addEventListener('change', function (event) {
        if (event.target.matches(selector)) refresh(event.target);
    });
    document.addEventListener('reset', function (event) {
        // The native reset runs after the event and restores defaultSelected options.
        window.setTimeout(function () {
            event.target.querySelectorAll(selector).forEach(refresh);
        }, 0);
    });
    // Tom Select follows window scrolling; capture nested modal/table scrolling as well.
    document.addEventListener('scroll', function () {
        records.forEach(function (record, select) {
            if (select.tomselect.isOpen) select.tomselect.positionDropdown();
        });
    }, true);

    function start() {
        scan(document);
        new MutationObserver(function (mutations) {
            mutations.forEach(function (mutation) {
                mutation.addedNodes.forEach(function (node) { if (node.nodeType === 1) scan(node); });
            });
            records.forEach(function (record, select) {
                if (!select.isConnected) {
                    record.observer.disconnect();
                    select.tomselect.destroy();
                    records.delete(select);
                }
            });
        }).observe(document.body, { childList: true, subtree: true });
    }
    window.ItExamSearchableSelects = { refresh: refresh, scan: scan };
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
    else start();
})(window, document, window.jQuery);
