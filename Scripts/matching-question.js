(function () {
    'use strict';

    const svgNamespace = 'http://www.w3.org/2000/svg';
    const colors = ['#175a9c', '#943e18', '#18654c', '#743d91', '#a42c54', '#425d13', '#52609e', '#8a5300'];
    const instances = new Map();
    const removalObserver = new MutationObserver(function () {
        instances.forEach(function (instance) {
            if (!instance.root.isConnected) instance.destroy();
        });
    });

    function element(tag, className, text) {
        const node = document.createElement(tag);
        if (className) node.className = className;
        if (text !== undefined) node.textContent = text;
        return node;
    }

    function svgElement(tag, className) {
        const node = document.createElementNS(svgNamespace, tag);
        node.setAttribute('class', className);
        return node;
    }

    function rightLabel(index) {
        let label = '';
        for (let n = index + 1; n > 0; n = Math.floor((n - 1) / 26)) {
            label = String.fromCharCode(97 + (n - 1) % 26) + label;
        }
        return label;
    }

    function mount(container, options, savedPairs, onChange) {
        const previous = instances.get(container);
        if (previous) previous.destroy();

        const pairs = Object.assign(Object.create(null), savedPairs);
        const leftItems = new Map();
        const rightItems = new Map();
        const connections = new Map();
        const root = element('div', 'matching-question');
        const hint = element('p', 'matching-hint', 'Chọn một mục ở Cột A hoặc Cột B để bắt đầu ghép.');
        hint.setAttribute('role', 'status');
        const board = element('div', 'matching-board');
        const svg = svgElement('svg', 'matching-lines');
        const left = element('div', 'matching-column matching-left');
        const right = element('div', 'matching-column matching-right');
        left.append(element('div', 'matching-heading', 'Cột A'));
        right.append(element('div', 'matching-heading', 'Cột B'));
        board.append(svg, left, right);
        root.append(hint, board);
        container.append(root);

        let selection = null;
        let hovered = null;
        let focused = null;
        let frame = null;

        function scheduleLayout() {
            if (frame === null) {
                frame = window.requestAnimationFrame(function () {
                    frame = null;
                    const bounds = svg.getBoundingClientRect();
                    if (!bounds.width || !bounds.height) return;
                    connections.forEach(function (connection) {
                        const start = connection.left.anchor.getBoundingClientRect();
                        const end = connection.right.anchor.getBoundingClientRect();
                        const x1 = start.left + start.width / 2 - bounds.left;
                        const y1 = start.top + start.height / 2 - bounds.top;
                        const x2 = end.left + end.width / 2 - bounds.left;
                        const y2 = end.top + end.height / 2 - bounds.top;
                        const bend = (x2 - x1) * 0.6;
                        const path = 'M ' + x1 + ' ' + y1 + ' C ' + (x1 + bend) + ' ' + y1 +
                            ' ' + (x2 - bend) + ' ' + y2 + ' ' + x2 + ' ' + y2;
                        connection.stroke.setAttribute('d', path);
                        connection.hit.setAttribute('d', path);
                    });
                });
            }
        }

        function updateHighlights() {
            function matches(connection, item) {
                return item && (connection.left === item || connection.right === item || connection === item);
            }

            const active = Array.from(connections.values()).filter(function (connection) {
                return matches(connection, hovered) || matches(connection, focused);
            });
            connections.forEach(function (connection) {
                const highlighted = active.includes(connection);
                connection.group.classList.toggle('matching-line-active', highlighted);
                connection.group.classList.toggle('matching-line-muted', active.length > 0 && !highlighted);
            });
        }

        function trackHighlight(hoverTarget, focusTarget, item) {
            hoverTarget.addEventListener('mouseenter', function () {
                hovered = item;
                updateHighlights();
            });
            hoverTarget.addEventListener('mouseleave', function () {
                if (hovered === item) hovered = null;
                updateHighlights();
            });
            focusTarget.addEventListener('focusin', function () {
                focused = item;
                updateHighlights();
            });
            focusTarget.addEventListener('focusout', function (event) {
                if (focused === item && !focusTarget.contains(event.relatedTarget)) focused = null;
                updateHighlights();
            });
        }

        function setSelection(item, message) {
            if (selection) selection.button.setAttribute('aria-pressed', 'false');
            selection = item;
            if (selection) selection.button.setAttribute('aria-pressed', 'true');
            hint.textContent = message || (item
                ? 'Chọn một mục ở Cột ' + (item.isLeft ? 'B' : 'A') + ' để ghép.'
                : 'Chọn một mục ở Cột A hoặc Cột B để bắt đầu ghép.');
        }

        function commitPair(leftItem, rightItem, restoreFocus) {
            const oldRight = rightItems.get(pairs[leftItem.id]);
            if (rightItem && rightItem !== oldRight) {
                pairs[leftItem.id] = rightItem.id;
                setSelection(null, 'Đã ghép ' + leftItem.label + ' với ' + rightItem.label + '.');
            } else {
                delete pairs[leftItem.id];
                setSelection(null, 'Đã bỏ ghép mục ' + leftItem.label + '.');
            }
            if (restoreFocus) leftItem.button.focus();
            renderPairs();
            onChange(Object.assign(Object.create(null), pairs));
        }

        function selectItem(item) {
            if (selection === item) {
                setSelection(null);
            } else if (!selection || selection.isLeft === item.isLeft) {
                setSelection(item);
            } else if (item.isLeft && pairs[item.id] === selection.id) {
                setSelection(null);
            } else {
                commitPair(item.isLeft ? item : selection, item.isLeft ? selection : item, false);
            }
        }

        function addItem(column, data, index, isLeft) {
            const label = isLeft ? String(index + 1) : rightLabel(index);
            const content = data.content || '';
            const card = element('div', 'matching-item');
            const button = element('button', 'matching-choice');
            button.type = 'button';
            button.setAttribute('aria-pressed', 'false');
            const marker = element('span', 'matching-label', label);
            const body = element('span', 'matching-body');
            const badges = element('span', 'matching-badges');
            body.append(element('span', 'matching-text', content), badges);
            button.append(marker, body);
            const anchor = element('span', 'matching-anchor');
            anchor.setAttribute('aria-hidden', 'true');
            card.append(button, anchor);
            const item = { id: data.id, label: label, isLeft: isLeft, button: button, card: card, anchor: anchor, badges: badges };

            if (isLeft) {
                const clear = element('button', 'matching-clear', '×');
                clear.type = 'button';
                clear.title = 'Bỏ ghép';
                clear.setAttribute('aria-label', 'Bỏ ghép mục ' + label);
                clear.hidden = true;
                clear.addEventListener('click', function () { commitPair(item, null, true); });
                item.clear = clear;
                item.color = colors[index % colors.length];
                card.append(clear);
            }

            button.addEventListener('click', function () { selectItem(item); });
            trackHighlight(card, card, item);
            column.append(card);
            (isLeft ? leftItems : rightItems).set(item.id, item);
        }

        function addBadge(item, partner, color) {
            const badge = element('span', 'matching-badge');
            badge.style.setProperty('--matching-color', color);
            badge.append(element('span', 'visually-hidden', item.isLeft ? 'Ghép với mục B ' : 'Ghép với mục A '));
            badge.append(document.createTextNode(partner.label));
            item.badges.append(badge);
        }

        function addConnection(leftItem, rightItem) {
            const group = svgElement('g', 'matching-connection');
            const stroke = svgElement('path', 'matching-line');
            stroke.setAttribute('aria-hidden', 'true');
            const hit = svgElement('path', 'matching-line-hit');
            hit.setAttribute('tabindex', '0');
            hit.setAttribute('role', 'button');
            hit.setAttribute('aria-label', 'Bỏ ghép ' + leftItem.label + ' với ' + rightItem.label);
            group.style.setProperty('--matching-color', leftItem.color);
            group.append(stroke, hit);
            const connection = { left: leftItem, right: rightItem, group: group, stroke: stroke, hit: hit };
            hit.addEventListener('click', function () { commitPair(leftItem, null, true); });
            hit.addEventListener('keydown', function (event) {
                if (event.key !== 'Enter' && event.key !== ' ') return;
                event.preventDefault();
                commitPair(leftItem, null, true);
            });
            trackHighlight(hit, hit, connection);
            connections.set(leftItem.id, connection);
            svg.append(group);
        }

        function renderPairs() {
            rightItems.forEach(function (item) { item.badges.replaceChildren(); });
            leftItems.forEach(function (item) {
                const partner = rightItems.get(pairs[item.id]);
                const existing = connections.get(item.id);
                if (existing && existing.right !== partner) {
                    if (hovered === existing) hovered = null;
                    if (focused === existing) focused = null;
                    existing.group.remove();
                    connections.delete(item.id);
                }
                item.clear.hidden = !partner;
                item.badges.replaceChildren();
                if (!partner) return;
                if (!connections.has(item.id)) addConnection(item, partner);
                addBadge(item, partner, item.color);
                addBadge(partner, item, item.color);
            });
            updateHighlights();
            scheduleLayout();
        }

        (options.leftColumn || []).forEach(function (data, index) { addItem(left, data, index, true); });
        (options.rightColumn || []).forEach(function (data, index) { addItem(right, data, index, false); });

        const resizeObserver = window.ResizeObserver ? new ResizeObserver(scheduleLayout) : null;
        if (resizeObserver) {
            resizeObserver.observe(board);
            [leftItems, rightItems].forEach(function (items) {
                items.forEach(function (item) { resizeObserver.observe(item.card); });
            });
        }
        window.addEventListener('resize', scheduleLayout);
        root.addEventListener('load', scheduleLayout, true);

        function destroy() {
            if (frame !== null) window.cancelAnimationFrame(frame);
            if (resizeObserver) resizeObserver.disconnect();
            window.removeEventListener('resize', scheduleLayout);
            root.removeEventListener('load', scheduleLayout, true);
            root.remove();
            instances.delete(container);
            if (!instances.size) removalObserver.disconnect();
        }

        if (!instances.size) removalObserver.observe(document.documentElement, { childList: true, subtree: true });
        instances.set(container, { root: root, destroy: destroy });
        renderPairs();
    }

    window.MatchingQuestion = { mount: mount };
})();
