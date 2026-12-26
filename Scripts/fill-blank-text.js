(function () {
    'use strict';

    // Replace only text nodes, never serialized HTML. An authored title/alt/href containing
    // {{1}} must not be reparsed into new attributes or executable markup.
    function replace(root, blankKeys, makeNode) {
        if (!root || !Array.isArray(blankKeys) || typeof makeNode !== 'function') return 0;
        const keys = new Set(blankKeys.filter(key => typeof key === 'string'));
        const doc = root.ownerDocument;
        const walker = doc.createTreeWalker(root, 4); // NodeFilter.SHOW_TEXT
        const nodes = [];
        while (walker.nextNode()) nodes.push(walker.currentNode);

        let replaced = 0;
        nodes.forEach(function (node) {
            const text = node.nodeValue;
            const pattern = /\{\{([^{}]{1,128})\}\}/g;
            let match, previous = 0, fragment = null;
            while ((match = pattern.exec(text)) !== null) {
                const key = match[1];
                if (!keys.has(key)) continue;
                if (!fragment) fragment = doc.createDocumentFragment();
                fragment.appendChild(doc.createTextNode(text.slice(previous, match.index)));
                fragment.appendChild(makeNode(key, doc));
                previous = match.index + match[0].length;
                replaced++;
            }
            if (fragment) {
                fragment.appendChild(doc.createTextNode(text.slice(previous)));
                node.parentNode.replaceChild(fragment, node);
            }
        });
        return replaced;
    }

    window.itexamBlankText = { replace: replace };
})();
