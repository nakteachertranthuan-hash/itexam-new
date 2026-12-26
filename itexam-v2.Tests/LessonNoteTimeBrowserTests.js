// Actual MVC UTC wire corpus from private synthetic LocalDB, executed in Node and
// native Chromium with independent timezone overrides. No external URL/network,
// account, production content, npm install or operating-system timezone change.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, spawnSync } = require('node:child_process');
const { setTimeout: delay } = require('node:timers/promises');

const helperPath = path.join(__dirname, '../Scripts/lesson-note-time.js');
const helper = fs.readFileSync(helperPath, 'utf8');
const synthetic = {
    createdIso: '2026-12-25T20:15:30.1234567Z', updatedIso: '2026-12-25T20:17:30.1234578Z',
    createdMvc: '/Date(' + Date.parse('2026-12-25T20:15:30.123Z') + ')/',
    updatedMvc: '/Date(' + Date.parse('2026-12-25T20:17:30.123Z') + ')/'
};
const supplied = process.argv[2];
const corpus = supplied && supplied !== '--unit' ? JSON.parse(fs.readFileSync(supplied, 'utf8')) : synthetic;
assert.deepEqual(corpus, synthetic, 'Exact private SQL/MVC timestamp-only synthetic corpus expected');
const zones = ['UTC', 'America/Los_Angeles', 'Asia/Ho_Chi_Minh'];
// Optional independent exam display corpus exercises the exact already-correct login
// alert formatter (no login runtime change) and literal server-produced view strings.
const examArgument=process.argv.indexOf('--exam-corpus');
const examCorpus=examArgument>=0?JSON.parse(fs.readFileSync(process.argv[examArgument+1],'utf8')):null;
const loginSource=fs.readFileSync(path.join(__dirname,'../Scripts/login-owner-alerts.js'),'utf8');
const loginClock=loginSource.match(/const clock = new Intl\.DateTimeFormat\([^;]+\);/);
assert.ok(loginClock&&loginSource.includes('clock.format(new Date(notice.createdAt))'),'Exact login alert clock and call site required');
const loginController=fs.readFileSync(path.join(__dirname,'../Controllers/LoginAlertsController.cs'),'utf8');
assert.equal((loginController.match(/createdAt = n\.CreatedAt\.ToString\("yyyy-MM-dd'T'HH:mm:ss'Z'"\)/g)||[]).length,2);
const loginFunction='(function(value){'+loginClock[0]+'return clock.format(new Date(value));})';
if(examCorpus){
    assert.deepEqual(examCorpus,{drive:'03:15:30 26/12/2026',focusVietnam:'26/12/2026 03:15:30',
        focusUtc:'25/12/2026 20:15:30',loginIso:'2026-12-25T20:15:30Z'});
    const resultView=fs.readFileSync(path.join(__dirname,'../Views/Exam/Result.cshtml'),'utf8');
    assert.ok(resultView.includes('@artifact.DriveVerifiedAtVietnamText')&&
        resultView.includes('entry.OccurredAtVietnamText')&&resultView.includes('entry.OccurredAtUtcText'));
    assert.doesNotMatch(resultView,/DriveVerifiedAtUtc[^\n]+\.ToLocalTime\(/);
}


function run(format, values, exam, loginFormat) {
    const resolved = Intl.DateTimeFormat().resolvedOptions().timeZone;
    const result = {
        zone: resolved,
        created: format(values.createdIso),
        updated: format(values.updatedIso),
        legacyCreated: format(values.createdMvc),
        legacyUpdated: format(values.updatedMvc),
        equivalentOffset: format('2026-12-26T03:15:30+07:00'),
        rejected: [null, '', '2026-12-25T20:15:30', '2026-12-25 20:15', '/Date(hello)/',
            '/Date(99999999999999999999)/', '2026-13-65T20:15:30Z'].map(format)
    };
    if(exam) {
        // Razor displays these server-produced strings verbatim. No legacy/date
        // conversion in browser. Existing login alert clock formats explicit ISO Z.
        result.exam={drive:exam.drive,focusVietnam:exam.focusVietnam,focusUtc:exam.focusUtc,login:loginFormat(exam.loginIso)};
    }
    return result;
}
function canonicalZone(zone) {
    return new Intl.DateTimeFormat('en', { timeZone: zone }).resolvedOptions().timeZone;
}
function verify(result, zone) {
    assert.equal(canonicalZone(result.zone), canonicalZone(zone), 'Actual process/page timezone override must be observed');
    assert.match(result.created, /03:15/);
    assert.match(result.created, /26\/12\/2026/);
    assert.match(result.updated, /03:17/);
    assert.equal(result.legacyCreated, result.created);
    assert.equal(result.legacyUpdated, result.updated);
    assert.equal(result.equivalentOffset, result.created);
    assert.ok(result.rejected.every(x => x === ''), 'Ambiguous local or invalid timestamp must not be guessed');
    if(examCorpus) {
        assert.equal(result.exam.drive,examCorpus.drive);
        assert.equal(result.exam.focusVietnam,examCorpus.focusVietnam);
        assert.equal(result.exam.focusUtc,examCorpus.focusUtc);
        assert.match(result.exam.login,/03:15/);
    }
}
let expected;
for (const zone of zones) {
    const expression = 'const run=' + run.toString() + '; const helper=require(' + JSON.stringify(helperPath) +
        '); process.stdout.write(JSON.stringify(run(helper.format,' + JSON.stringify(corpus)+','+
        JSON.stringify(examCorpus)+','+loginFunction+')));';
    const proc = spawnSync(process.execPath, ['-e', expression], { env: { ...process.env, TZ: zone }, encoding: 'utf8', timeout: 20000 });
    assert.equal(proc.status, 0, 'Node timezone fixture failed');
    const result = JSON.parse(proc.stdout);
    verify(result, zone);
    if (expected === undefined) expected = result.created;
    else assert.equal(result.created, expected);
}
console.log('ARCH03 Node UTC note display: 3 actual process timezone overrides PASS');
if(examCorpus)console.log('ARCH03 Node Drive/focus literal UTC display and existing login alert: 3 actual process timezone overrides PASS');

function nativeBrowser() {
    if (process.env.CHROMIUM_EXECUTABLE_PATH) {
        assert.ok(fs.existsSync(process.env.CHROMIUM_EXECUTABLE_PATH), 'Explicit Chromium executable missing');
        return process.env.CHROMIUM_EXECUTABLE_PATH;
    }
    const roots = [process.env.ProgramFiles, process.env['ProgramFiles(x86)']].filter(Boolean);
    const result = roots.flatMap(root => [
        path.join(root, 'Google/Chrome/Application/chrome.exe'),
        path.join(root, 'Microsoft/Edge/Application/msedge.exe')
    ]).find(filename => fs.existsSync(filename));
    assert.ok(result, 'Preinstalled private Chromium missing; no implicit download');
    return result;
}
async function native() {
    assert.ok(supplied && supplied !== '--unit', 'Native gate requires actual MVC SQL corpus');
    assert.equal(typeof WebSocket, 'function', 'Node built-in WebSocket required');
    const dir = fs.mkdtempSync(path.join(process.env.RUNNER_TEMP || os.tmpdir(), 'itexam-arch03-note-'));
    const profile = path.join(dir, 'profile');
    const child = spawn(nativeBrowser(), [
        '--headless=new', '--disable-gpu', '--no-sandbox', '--disable-dev-shm-usage',
        '--disable-background-networking', '--disable-component-update', '--no-first-run',
        '--disable-extensions', '--disable-sync', '--host-resolver-rules=MAP * ~NOTFOUND',
        '--remote-debugging-port=0', '--remote-debugging-address=127.0.0.1',
        '--user-data-dir=' + profile, 'about:blank'
    ], { stdio: ['ignore','ignore','ignore'], windowsHide: true });
    let ws;
    const pending = new Map();
    try {
        const portFile = path.join(profile, 'DevToolsActivePort');
        const deadline = Date.now()+25000;
        while (!fs.existsSync(portFile) && Date.now()<deadline && child.exitCode===null) await delay(100);
        assert.ok(fs.existsSync(portFile), 'Isolated Chrome DevTools endpoint missing');
        const [port, target] = fs.readFileSync(portFile,'utf8').trim().split(/\r?\n/);
        assert.match(port,/^\d+$/);
        assert.match(target,/^\/devtools\/browser\/[0-9a-f-]+$/i);
        ws = new WebSocket('ws://127.0.0.1:'+port+target);
        await new Promise((resolve,reject)=>{
            const timeout=setTimeout(()=>reject(Error('Local CDP connection timed out')),7000);
            ws.addEventListener('open',()=>{clearTimeout(timeout);resolve();},{once:true});
            ws.addEventListener('error',()=>{clearTimeout(timeout);reject(Error('Local CDP connection failed'));},{once:true});
        });
        ws.addEventListener('message',event=>{
            const message=JSON.parse(event.data);
            const callback=pending.get(message.id);
            if(!callback)return;
            pending.delete(message.id);clearTimeout(callback.timeout);
            if(message.error)callback.reject(Error(message.error.message));
            else callback.resolve(message.result);
        });
        let nextId=0;
        function send(method,params={},sessionId) {
            return new Promise((resolve,reject)=>{
                const id=++nextId;
                const timeout=setTimeout(()=>{pending.delete(id);reject(Error('Local CDP timeout: '+method));},8000);
                pending.set(id,{resolve,reject,timeout});
                ws.send(JSON.stringify({id,method,params,...(sessionId?{sessionId}:{})}));
            });
        }
        const fixture='data:text/html,'+encodeURIComponent('<!doctype html><meta http-equiv="Content-Security-Policy" content="default-src \'none\';connect-src \'none\';form-action \'none\'">');
        const {targetId}=await send('Target.createTarget',{url:fixture});
        const {sessionId}=await send('Target.attachToTarget',{targetId,flatten:true});
        let browserExpected;
        for(const timezoneId of zones) {
            await send('Emulation.setTimezoneOverride',{timezoneId},sessionId);
            const expression=helper+'\n;('+run.toString()+')(window.itexamLessonNoteTime.format,'+
                JSON.stringify(corpus)+','+JSON.stringify(examCorpus)+','+loginFunction+')';
            const result=await send('Runtime.evaluate',{expression,returnByValue:true},sessionId);
            assert.ok(!result.exceptionDetails,'Native browser helper failed');
            verify(result.result.value,timezoneId);
            if(browserExpected===undefined)browserExpected=result.result.value.created;
            else assert.equal(result.result.value.created,browserExpected);
        }
        await send('Target.closeTarget',{targetId});
        console.log('ARCH03 Chromium UTC note wire: 3 actual DevTools page timezone overrides PASS');
        if(examCorpus)console.log('ARCH03 Chromium Drive/focus literal UTC display and existing login alert: 3 actual page timezone overrides PASS');
        ws.send(JSON.stringify({id:++nextId,method:'Browser.close'}));
    } finally {
        for(const entry of pending.values())clearTimeout(entry.timeout);
        if(ws)ws.close();
        for(let i=0;i<50&&child.exitCode===null;i++)await delay(100);
        if(child.exitCode===null)child.kill();
        for(let i=0;i<20&&child.exitCode===null;i++)await delay(100);
        fs.rmSync(dir,{recursive:true,force:true,maxRetries:5,retryDelay:200});
    }
}
if(process.argv.includes('--browser')) native().catch(error=>{console.error(error.message);process.exitCode=1;});
