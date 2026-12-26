const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const helper = fs.readFileSync(path.join(__dirname, '../Scripts/fill-blank-text.js'), 'utf8');
const window = {};
vm.runInNewContext(helper, { window });

function makeDocument() {
    const doc = {};
    function node(type, value) {
        return {
            type, nodeValue: type === 'text' ? value : null, tagName: type === 'element' ? value : null,
            ownerDocument: doc, parentNode: null, children: [], attributes: {},
            appendChild(child) { child.parentNode = this; this.children.push(child); return child; },
            setAttribute(name, value) { this.attributes[name] = value; },
            replaceChild(fragment, old) {
                const index = this.children.indexOf(old);
                assert.ok(index >= 0);
                const next = fragment.type === 'fragment' ? fragment.children : [fragment];
                next.forEach(child => child.parentNode = this);
                this.children.splice(index, 1, ...next);
                old.parentNode = null;
            }
        };
    }
    doc.createTextNode = text => node('text', text);
    doc.createElement = tag => node('element', tag);
    doc.createDocumentFragment = () => node('fragment');
    doc.createTreeWalker = (root, mask) => {
        assert.equal(mask, 4);
        const nodes = [];
        function visit(n) { if (n.type === 'text') nodes.push(n); else n.children.forEach(visit); }
        visit(root);
        let index = -1;
        return { nextNode() { index++; return nodes[index] || null; }, get currentNode() { return nodes[index]; } };
    };
    return doc;
}

function makeZone(key, doc) {
    const zone = doc.createElement('span');
    zone.setAttribute('data-key', key);
    zone.appendChild(doc.createTextNode('[' + key + ']'));
    return zone;
}

test('replace only declared placeholder text; hostile attribute and literal markup remain unchanged', () => {
    const doc = makeDocument(), root = doc.createElement('div'), element = doc.createElement('p');
    const attr = '{{1}} onerror=window.__xss=1';
    element.setAttribute('title', attr);
    element.appendChild(doc.createTextNode('Tiếng Việt <x> {{1}} và {{không}} {{1}}'));
    root.appendChild(element);
    assert.equal(window.itexamBlankText.replace(root, ['1'], makeZone), 2);
    assert.equal(element.attributes.title, attr);
    assert.equal(element.children[0].nodeValue, 'Tiếng Việt <x> ');
    assert.equal(element.children[1].attributes['data-key'], '1');
    assert.equal(element.children[2].nodeValue, ' và {{không}} ');
    assert.equal(element.children[3].attributes['data-key'], '1');
    assert.equal(window.itexamBlankText.replace(root, ['1'], makeZone), 0);
});

test('supports Unicode and hyphen identifiers, no parser needed, preserves surrounding rich children', () => {
    const doc = makeDocument(), root = doc.createElement('div'), bold = doc.createElement('strong');
    bold.appendChild(doc.createTextNode('x² {{từ-2}} < 10'));
    root.appendChild(bold);
    assert.equal(window.itexamBlankText.replace(root, ['từ-2'], makeZone), 1);
    assert.equal(root.children[0], bold);
    assert.equal(bold.children[1].attributes['data-key'], 'từ-2');
    assert.equal(bold.children[2].nodeValue, ' < 10');
});

test('all exam renderers use text-node helper and teacher local preview avoids raw insertion', () => {
    const views = ['TakeExam', 'WrongQuestions', 'Result'].map(name =>
        fs.readFileSync(path.join(__dirname, '../Views/Exam/' + name + '.cshtml'), 'utf8'));
    for (const view of views) {
        assert.match(view, /Scripts\/fill-blank-text\.js/);
        assert.match(view, /itexamBlankText\.replace/);
        assert.doesNotMatch(view, /\$stem\.html\(\)\.replace|stemHtml\s*=\s*stemHtml\.replace/);
    }
    assert.match(views[1], /original-nodes/);
    assert.doesNotMatch(views[1], /original-html/);
    const teacher = fs.readFileSync(path.join(__dirname, '../Views/TeacherExam/Index.cshtml'), 'utf8');
    assert.match(teacher, /\$content\.append\(renderQuestionStem\(item\.contentHtml\)\.contents\(\)\)/);
});
