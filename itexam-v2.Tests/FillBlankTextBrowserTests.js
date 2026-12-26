// Independent HTML5-browser verification using an already installed Chromium/Chrome/Edge.
// No npm dependency, external page, account, or network request from the synthetic fixture.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { pathToFileURL } = require('node:url');
const { spawnSync } = require('node:child_process');

function nativeBrowser() {
    if (process.env.CHROMIUM_EXECUTABLE_PATH) {
        assert.ok(fs.existsSync(process.env.CHROMIUM_EXECUTABLE_PATH), 'Explicit Chromium executable missing');
        return process.env.CHROMIUM_EXECUTABLE_PATH;
    }
    const roots = [process.env.ProgramFiles, process.env['ProgramFiles(x86)']].filter(Boolean);
    const candidates = roots.flatMap(root => [
        path.join(root, 'Google/Chrome/Application/chrome.exe'),
        path.join(root, 'Microsoft/Edge/Application/msedge.exe')
    ]);
    const found = candidates.find(filename => fs.existsSync(filename));
    assert.ok(found, 'Preinstalled isolated CI Chrome/Edge missing; no implicit download');
    return found;
}

assert.ok(process.argv[2], 'Pass synthetic C# corpus from the exact CI test run');
const corpus = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
assert.ok(Array.isArray(corpus.fragments) && corpus.fragments.length > 0);
const helper = fs.readFileSync(path.join(__dirname, '../Scripts/fill-blank-text.js'), 'utf8');
assert.doesNotMatch(helper, /<\/script/i);
const literal = JSON.stringify(corpus.literal).replace(/</g, '\\u003c');
const fragments = corpus.fragments.map((fragment, idx) => '<div id="fixture-' + idx + '">' + fragment + '</div>').join('');
assert.ok(Array.isArray(corpus.displayOptions) && corpus.displayOptions.length === 7);
const optionTags = corpus.displayOptions.map((item, idx) =>
    '<script type="application/json" id="display-options-' + idx + '">' + item.json + '</script>').join('');
const displayMarker = JSON.stringify(corpus.projectionMarker).replace(/</g, '\\u003c');


// Network is blocked by CSP and resolver; script inline deliberately allowed so the deliberate
// hostile inline script/event corpus could execute if sanitizer/DOM reconstruction were wrong.
const html = '<!doctype html><html><head><meta charset="utf-8">' +
    '<meta http-equiv="Content-Security-Policy" content="default-src \'none\'; script-src \'unsafe-inline\'; style-src \'unsafe-inline\'; img-src data:; connect-src \'none\'; frame-src \'none\'; base-uri \'none\'; form-action \'none\'"></head><body>' +
    '<script>window.__xss=0;window.alert=()=>{window.__xss++};</script>' +
    '<div id="stem"><p title="{{1}} onerror=window.__xss=1">Tiếng Việt &lt;img src=x onerror=window.__xss=1&gt; {{1}} <strong>{{từ-2}}</strong> {{không}}</p><img alt="{{1}} onerror=window.__xss=1"></div>' +
    '<div id="corpus">' + fragments + '</div>' +
    '<script type="application/json" id="data">' + corpus.json + '</script>' + optionTags +
    '<script>' + helper + '</script>' +
    '<script>' +
    `function verify(condition){if(!condition)throw Error('DOM check failed');}
    function makeZone(key, doc) {
        const zone = doc.createElement('span');zone.className='blank-dropzone';
        zone.setAttribute('data-key',key);zone.textContent='['+key+']';return zone;
    }
    try {
        const stem=document.getElementById('stem');
        const original=[...stem.childNodes].map(n=>n.cloneNode(true));
        const render=()=>window.itexamBlankText.replace(stem,['1','từ-2'],makeZone);
        verify(render()===2);
        verify([...stem.querySelectorAll('.blank-dropzone')].map(n=>n.getAttribute('data-key')).join('|')==='1|từ-2');
        verify(stem.querySelector('p').getAttribute('title')==='{{1}} onerror=window.__xss=1');
        verify(stem.querySelector('img').getAttribute('alt')==='{{1}} onerror=window.__xss=1');
        verify(stem.querySelector('p').textContent.includes('<img src=x onerror=window.__xss=1>'));
        verify(stem.textContent.includes('{{không}}'));
        while(stem.firstChild)stem.removeChild(stem.firstChild);
        original.forEach(n=>stem.appendChild(n.cloneNode(true)));
        verify(render()===2);
        for(let i=0;i<${corpus.fragments.length};i++){
            const node=document.getElementById('fixture-'+i);
            verify(!!node);
            window.itexamBlankText.replace(node,['1','2'],makeZone);
            verify(node.querySelectorAll('script,iframe,object,svg,math,form,embed,base,meta,link,style,template').length===0);
        }
        verify([...document.querySelectorAll('#stem *,#corpus *')].flatMap(n=>[...n.attributes])
            .filter(a=>/^on/i.test(a.name)||/^(?:srcdoc|srcset)$/i.test(a.name)||
              /^(?:javascript:|data:image\\/svg)/i.test(a.value.trim())).length===0);
        verify(document.querySelectorAll('script').length===4+${corpus.displayOptions.length});
        for(let i=0;i<${corpus.displayOptions.length};i++){
            const data=document.getElementById('display-options-'+i).textContent;
            verify(!data.includes(${displayMarker})&&!data.includes('"isCorrect"')&&!data.includes('"answerKey"')&&!data.includes('"templateFileId"')&&!data.includes('"teacherNote"'));
            const projected=JSON.parse(data);
            verify(Object.keys(projected).length>0);
            if('appType' in projected)verify(Object.keys(projected).length===1&&projected.appType===1);
            else verify(JSON.stringify(projected).includes(${literal}));
        }
        verify(JSON.parse(document.getElementById('data').textContent).text===${literal});
        setTimeout(()=>{
            document.documentElement.setAttribute('data-g1-dom-gate',window.__xss===0?'PASS':'FAIL');
        }, 100);
    }catch(e){document.documentElement.setAttribute('data-g1-dom-gate','FAIL');}` +
    '</script></body></html>';

const dir = fs.mkdtempSync(path.join(process.env.RUNNER_TEMP || os.tmpdir(), 'itexam-g1-dom-'));
try {
    const file = path.join(dir, 'fixture.html');
    fs.writeFileSync(file, html, 'utf8');
    const run = spawnSync(nativeBrowser(), [
        '--headless=new', '--disable-gpu', '--no-sandbox', '--disable-dev-shm-usage',
        '--disable-background-networking', '--disable-component-update', '--no-default-browser-check',
        '--no-first-run', '--disable-extensions', '--disable-sync',
        '--host-resolver-rules=MAP * ~NOTFOUND', '--virtual-time-budget=3000',
        '--user-data-dir=' + path.join(dir, 'profile'), '--dump-dom', pathToFileURL(file).href
    ], { encoding: 'utf8', timeout: 60000, maxBuffer: 4 * 1024 * 1024, windowsHide: true });
    assert.equal(run.error, undefined, 'Headless browser could not start/complete');
    assert.equal(run.status, 0, 'Headless browser exited unsuccessfully');
    // Do not match the source of the test script: only the root HTML start element.
    const root = (run.stdout || '').match(/<html\b[^>]*>/i)?.[0] || '';
    assert.match(root, /data-g1-dom-gate="PASS"/i, 'Actual HTML5 DOM corpus did not pass');
    console.log('PASS native HTML5 browser: ' + corpus.fragments.length +
        ' sanitized C# fragments, 7 projected option JSON payloads without metadata, script literal, Unicode markers, attributes, DOM reset.');
} finally {
    fs.rmSync(dir, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
}
