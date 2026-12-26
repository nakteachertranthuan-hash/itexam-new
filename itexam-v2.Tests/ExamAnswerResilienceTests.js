// Extract exact executable functions from the Razor client, substituting ONLY fixed
// synthetic Razor values and rendering/transport fixtures. No network, login or real data.
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { pathToFileURL } = require('node:url');
const { spawnSync } = require('node:child_process');
const assert = require('node:assert/strict');
const view = fs.readFileSync(path.join(__dirname, '../Views/Exam/TakeExam.cshtml'), 'utf8');
function section(start, end) {
    const from = view.indexOf(start), to = view.indexOf(end, from + start.length);
    assert.ok(from >= 0 && to > from, 'Expected exact source boundaries');
    return view.slice(from, to);
}
const extracted = [
    section('        function parseJsonSafe(', '        // Loại 1:'),
    section('        function nextRevision(', '        function hasAnswer('),
    section('        function startCountdown(', '        function gradePreviewNow(')
].join('\n').replaceAll('@Model.RemainingSeconds', '1')
    .replace(/@Url\.Action\("([^"]+)", "Exam"\)/g, '/Exam/$1');
assert.ok(!extracted.includes('@Model.') && !extracted.includes('@Url.'));
function run(extracted) {
    function eq(actual, expected, message) {
        if (JSON.stringify(actual) !== JSON.stringify(expected))
            throw Error(message + ': ' + JSON.stringify(actual) + ' != ' + JSON.stringify(expected));
    }
    const A = '{"selectedId":"A"}', B = '{"selectedId":"B"}', C = '{"selectedId":"C"}';
    function db(raw = null, version = '0') {
        return { raw, version, receipt: false };
    }
    // Model ONLY server CAS semantics from ExamAnswerService and TryApplyFinalAnswer.
    // Existing mandatory SQL regression independently verifies this contract.
    function cas(state, data) {
        if (state.version === String(BigInt(data.ExpectedAnswerRevision) + 1n) &&
            state.raw === data.StudentAnswerJson) return true;
        if (state.version !== data.ExpectedAnswerRevision) return false;
        state.version = String(BigInt(state.version) + 1n);
        state.raw = data.StudentAnswerJson; return true;
    }
    function client(state, storage = new Map(), online = true) {
        const requests = [], timers = new Map(), intervals = [], events = {};
        let now = 0, seq = 0, displayed = null, errors = [];
        const $card = {data(k) {return k==='question-id'||k==='question-type'?1:undefined;},
            attr(k) {return state.version;}};
        const inert = { prop(){return this;}, attr(){return this;}, removeAttr(){return this;},
            text(){return this;}, remove(){return this;}, val(){return 'fixture-token';}};
        function $(q) {
            if(q==='.question-card') return {each(fn){fn.call($card);}};
            if(q===$card) return $card;
            if(q==='#options-json-1') return {text(){return '{"options":[]}';}};
            if(q==='#saved-ans-1') return {text(){return state.raw||'';}};
            if(q==='#questions-container') return {...inert,attr(k){return k==='data-expiry-jitter-ms'?'500':this;}};
            return inert;
        }
        $.ajax = request => requests.push({ request, data: JSON.parse(JSON.stringify(request.data || {})) });
        $.param = () => {throw Error('pagehide keepalive not part of mocked transport');};
        const navigator = {onLine:online}, localStorage = {getItem:k=>storage.get(k)||null,
            setItem:(k,v)=>storage.set(k,v), removeItem:k=>storage.delete(k)};
        const window = {addEventListener:(k,f)=>(events[k]||=[]).push(f), location:{}};
        const document = {addEventListener:(k,f)=>(events[k]||=[]).push(f)};
        const performance = {now:()=>now};
        const math = Object.create(Math); math.random=()=>0.5;
        const setTimeout = (fn,delay)=>(timers.set(++seq,{fn,at:now+delay}),seq);
        const clearTimeout = id=>timers.delete(id);
        const setInterval = fn=>intervals.push(fn);
        const Swal = {fire:x=>{if(x.icon==='error')errors.push(x.text);},close(){},showLoading(){}};
        const build = new Function('$','navigator','localStorage','window','document','performance','Math','setTimeout','clearTimeout','setInterval','Swal','render',
            `const attemptId=42,isPreviewMode=false,draftKey='fixture';
            let isSubmitting=false, expirySubmission=null, closeExamFocusCover=null,takeHiddenInterval=null;
            const submissionDepartures=[];let lastSavedAt=null,storageAvailable=true,practiceCountdownText='';
            const studentAnswersMap={}, savedVersions=new Map(),pendingAnswers=new Map(),unconfirmedAnswers=new Map(),
            savingQuestions=new Set(),retryTimers=new Map(),retryDelays=[1000,3000],QuestionType={SingleChoice:1};
            function updatePaletteProgress(){} function closePracticeFullscreen(){} function getAntiForgeryToken(){return 'fixture-token';}
            function renderSingleChoice(q,o,a){render(a);}
            ${extracted}
            return {initAllQuestions,recordAndAutoSave,retryPendingAnswers,startCountdown,submitExamNow,
                getPending:()=>pendingAnswers.get(1),getExpiry:()=>expirySubmission,
                getVersion:()=>savedVersions.get(1),getAnswer:()=>studentAnswersMap[1]};`);
        const api = build($,navigator,localStorage,window,document,performance,math,setTimeout,clearTimeout,setInterval,Swal,a=>displayed=a);
        api.initAllQuestions();
        return {api,requests,errors,window,storage,navigator,displayed:()=>displayed,
            select:raw=>api.recordAndAutoSave(1,JSON.parse(raw)),
            pop:()=>{const queued=requests.shift(); if(!queued)throw Error('expected queued request'); return queued;},
            tick:ms=>{now+=ms;intervals.forEach(fn=>fn(false)); for(const [id,t] of [...timers])if(t.at<=now){timers.delete(id);t.fn();}},
            event:k=>(events[k]||[]).forEach(fn=>fn({}))};
    }
    function save(state, queued, lost=false) {
        const {request,data}=queued;eq(request.url,'/Exam/SaveAnswer','save route');
        const accepted=!state.receipt&&cas(state,data);
        if(lost) request.error({status:0});
        else request.success(accepted?{IsSuccess:true,Data:state.version}:{IsSuccess:false,Data:'conflict',Message:'conflict'});
        request.complete();
    }
    function submit(state, queued, expired, lost=false) {
        const {request,data}=queued;eq(request.url,'/Exam/SubmitExam','submit route');
        if(!state.receipt){
            const working={...state};let conflicted=false;
            for(const answer of data.FinalAnswers)if(!cas(working,answer))conflicted=true;
            if(conflicted&&!expired){request.success({IsSuccess:false,Message:'conflict'});return;}
            Object.assign(state,working,{receipt:true});
        }
        if(lost)request.error({status:0});
        else request.success({IsSuccess:true,Data:{redirectUrl:'/fixture-receipt'}});
    }
    // Lost ACK, newer local edit buffered: identical immutable retry, then B uses ACK.
    {
        const s=db(),c=client(s);c.select(A);const first=c.pop();c.select(B);save(s,first,true);
        c.tick(1000);const replay=c.pop();eq(replay.data,first.data,'exact lost ACK replay');
        save(s,replay);const next=c.pop();eq(next.data.ExpectedAnswerRevision,'1','new edit rebase');
        eq(next.data.StudentAnswerJson,B,'new edit bytes');save(s,next);eq([s.raw,s.version],[B,'2'],'ACK integrity');
    }
    // Reload with committed A and unconfirmed ACK; recover B only from exact durable A.
    {
        const s=db(),storage=new Map(),c=client(s,storage);c.select(A);const first=c.pop();c.select(B);
        save(s,first,true);const reload=client(s,storage);eq(reload.displayed(),JSON.parse(B),'recover buffered newer B');
        reload.api.retryPendingAnswers();const next=reload.pop();eq(next.data.ExpectedAnswerRevision,'1','recover verified revision');
        save(s,next);eq([s.raw,s.version],[B,'2'],'reload recovery');
    }
    // Other tab committed different content: reload shows server, does not retry stale draft.
    {
        const s=db(),storage=new Map(),c=client(s,storage,false);c.select(A);
        const other=client(s,new Map());other.select(C);save(s,other.pop());
        const reload=client(s,storage);eq(reload.displayed(),JSON.parse(C),'show server after conflict');
        reload.api.retryPendingAnswers();eq(reload.requests.length,0,'no stale auto retry');
        reload.select(B);save(s,reload.pop());eq([s.raw,s.version],[B,'2'],'explicit selection after reload');
    }
    // Two tabs with distinct pending edits on same revision; server CAS refuses stale write.
    {
        const s=db(),storage=new Map(),a=client(s,storage),b=client(s,storage);
        a.select(A);b.select(B);save(s,b.pop());save(s,a.pop());
        eq([s.raw,s.version],[B,'1'],'two-tab latest ACK preserved');
        a.api.retryPendingAnswers();eq(a.requests.length,0,'conflict not silently retried');
        a.api.submitExamNow(false,false,false,[1]);const final=a.pop();
        eq(final.data.FinalAnswers,[],'explicit accept server excludes conflict');submit(s,final,false);
        eq([s.raw,s.version,s.receipt],[B,'1',true],'receipt preserves ACK');
    }
    // Manual final stale unconfirmed local A with remote B ACK; server rejects atomic final.
    {
        const s=db(),a=client(s,new Map(),false),b=client(s);
        a.select(A);b.select(B);save(s,b.pop());
        a.api.submitExamNow(false,false,true,[]);const final=a.pop();submit(s,final,false);
        eq([s.raw,s.version,s.receipt],[B,'1',false],'stale manual final not committed');
    }
    // ACK during timeout jitter for exact frozen answer: never increment revision twice.
    {
        const s=db(),c=client(s);c.api.startCountdown();c.select(A);const pending=c.pop();
        c.tick(1000);eq(c.api.getExpiry().answers.length,1,'frozen pending');
        save(s,pending);eq(c.api.getExpiry().answers.length,0,'same ACK removed');
        c.select(B);eq(c.requests.length,0,'no edit after expiry');
        c.tick(500);const final=c.pop();eq(final.data.FinalAnswers,[],'no duplicate final write');
        submit(s,final,true);eq([s.raw,s.version,s.receipt],[A,'1',true],'exact ACK revision');
    }
    // ACK during timeout jitter for older A; frozen B can be safely rebased.
    {
        const s=db(),c=client(s);c.api.startCountdown();c.select(A);const pending=c.pop();c.select(B);
        c.tick(1000);save(s,pending);c.tick(500);const final=c.pop();
        eq(final.data.FinalAnswers.map(x=>[x.StudentAnswerJson,x.ExpectedAnswerRevision]),[[B,'1']],'rebase newer frozen edit');
        submit(s,final,true);eq([s.raw,s.version,s.receipt],[B,'2',true],'newer frozen choice');
    }
    // Late ACK after final dispatch: serialized original base stays fixed; exact replay safe.
    {
        const s=db(),c=client(s);c.api.startCountdown();c.select(A);const pending=c.pop();
        c.tick(1000);c.tick(500);const final=c.pop();save(s,pending);
        eq(final.data.FinalAnswers.map(x=>[x.StudentAnswerJson,x.ExpectedAnswerRevision]),[[A,'0']],'wire serialization unchanged');
        submit(s,final,true);eq([s.raw,s.version,s.receipt],[A,'1',true],'idempotent delayed ACK');
    }
    // Timeout with stale final A after other tab ACK B: grade last committed B.
    {
        const s=db(),a=client(s,new Map(),false),b=client(s);
        a.api.startCountdown();a.select(A);b.select(B);save(s,b.pop());
        a.tick(1000);a.tick(500);const final=a.pop();submit(s,final,true);
        eq([s.raw,s.version,s.receipt],[B,'1',true],'timeout preserves newer ACK');
    }
    // Bigint string revision exact above JS safe integer.
    {
        const s=db(A,'9007199254740993'),c=client(s);c.select(B);save(s,c.pop());
        eq(c.api.getVersion(),'9007199254740994','no Number truncation');
    }
    // One timeout reconnect retry within existing 30s grace, no auto retry after grace.
    {
        const s=db(),c=client(s);c.api.startCountdown();c.select(A);save(s,c.pop());c.tick(1000);c.tick(500);
        const final=c.pop();submit(s,final,true,true);c.event('online');const retry=c.pop();
        submit(s,retry,true);c.event('online');eq(c.requests.length,0,'only one retry');
        eq([s.raw,s.version,s.receipt],[A,'1',true],'lost receipt replay');
        const s2=db(),d=client(s2);d.api.startCountdown();d.tick(1000);d.tick(500);
        submit(s2,d.pop(),true,true);d.tick(30001);d.event('online');
        eq(d.requests.length,0,'no automatic resubmit beyond grace');
    }
    return 11;
}
const count = run(extracted);
console.log('EXAM02 exact client mock scenarios passed: '+count);
if(process.argv.includes('--browser')) {
    const roots=[process.env.ProgramFiles,process.env['ProgramFiles(x86)']].filter(Boolean);
    const exe=process.env.CHROMIUM_EXECUTABLE_PATH||roots.flatMap(r=>['Google/Chrome/Application/chrome.exe',
        'Microsoft/Edge/Application/msedge.exe'].map(x=>path.join(r,x))).find(p=>fs.existsSync(p));
    assert.ok(exe&&fs.existsSync(exe),'Native preinstalled Chrome/Edge required');
    const dir=fs.mkdtempSync(path.join(process.env.RUNNER_TEMP||os.tmpdir(),'itexam-exam02-'));
    try{
        const file=path.join(dir,'fixture.html');
        fs.writeFileSync(file,'<!doctype html><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src \'none\';script-src \'unsafe-inline\' \'unsafe-eval\';connect-src \'none\';form-action \'none\'"><script>try{const run='+run.toString()+
            ';document.documentElement.setAttribute("data-exam02",String(run('+JSON.stringify(extracted).replace(/</g,'\\u003c')+')))}catch(e){document.documentElement.setAttribute("data-exam02","FAIL");document.documentElement.setAttribute("data-failure",e.message)}</script>');
        const result=spawnSync(exe,['--headless=new','--disable-gpu','--no-sandbox','--disable-background-networking',
            '--disable-component-update','--no-first-run','--disable-extensions','--host-resolver-rules=MAP * ~NOTFOUND',
            '--user-data-dir='+path.join(dir,'profile'),'--dump-dom',pathToFileURL(file).href],{encoding:'utf8',timeout:60000});
        assert.equal(result.status,0,'Native browser failed');
        assert.match(result.stdout,new RegExp('data-exam02="'+count+'"'), 'Browser mock failed');
        console.log('EXAM02 native browser controlled transport passed: '+count);
    }finally{fs.rmSync(dir,{recursive:true,force:true});}
}
