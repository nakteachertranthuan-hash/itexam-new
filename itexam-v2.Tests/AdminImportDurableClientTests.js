/* Offline VM acceptance of exact production import script; no network, SQL, IIS or real workbook. */
'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../Scripts/admin-import-users.js'), 'utf8');
const modalSource = fs.readFileSync(path.join(__dirname, '../Views/AdminManage/_ImportUsersModal.cshtml'), 'utf8');
const indexSource = fs.readFileSync(path.join(__dirname, '../Views/AdminManage/Index.cshtml'), 'utf8');
assert.match(modalSource, /data-import-ui-version="3" data-import-mode="@mode"/);
assert.match(indexSource, /data-import-ui-version="3"/);
assert.match(indexSource, /admin-import-users\.js\?v=3/);
for (const name of ['ImportUsersCurrent','CancelImportUsers','ImportUsersActivationWorkbook'])
    assert.ok(modalSource.includes(name), 'Exact endpoint markup missing');
const A = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const B = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
const storageKey = 'itexam.adminImportJob';
const token = 'synthetic-csrf';
const previewTicket = 'opaque-synthetic-ticket';
const previewResponse = {IsSuccess:true,Message:'Preview ready',Data:{Protocol:'durable-v1',Ticket:previewTicket,
    TotalRows:2,ValidRows:1,ErrorRows:1,Rows:[{Status:'valid',RowNumber:2,Username:'synthetic-pupil',ActivationCode:'UNEXPECTED_CODE'},
        {Status:'error',RowNumber:3,Username:'synthetic-invalid',Message:'literal <script>'}]}};
const missing = {IsSuccess:false,Message:'Không có lượt nhập được xác minh trong phạm vi này.'};
function status(id, overrides) {
    return {IsSuccess:true,Data:Object.assign({Protocol:'durable-v1',Id:id,Total:53,Processed:50,Created:49,Errors:1,Stopped:0,
        IsTerminal:false,CanCancel:true,CanDownload:false,State:'running'},overrides)};
}
function complete(id, overrides) {
    return status(id,Object.assign({Processed:53,Created:51,Errors:2,IsTerminal:true,CanCancel:false,CanDownload:true,State:'completed'},overrides));
}
function element(id) {
    return {id,value:'',disabled:false,hidden:false,textContent:'',children:[],
        val(v){if(!arguments.length)return this.value;this.value=v;return this;},
        prop(k,v){this[k]=v;return this;},
        text(v){if(!arguments.length)return this.textContent;this.textContent=String(v);return this;},
        attr(){return this;},empty(){this.children=[];this.textContent='';return this;},
        append(x){this.children.push(x);return this;},
        addClass(c){if(c==='d-none')this.hidden=true;return this;},
        removeClass(c){if(c==='d-none')this.hidden=false;return this;},
        toggleClass(c,b){if(c==='d-none')this.hidden=!!b;return this;},
        data(){return null;}
    };
}
function environment({mode='durable-v1',version='3',pageVersion='3',restoreOnly=false,stored=null}={}) {
    const els = new Map(), handlers={}, nativeHandlers={}, windowHandlers={}, requests=[], posts=[], fetches=[], dialogs=[], timers=new Map(), storage=new Map();
    if (stored) storage.set(storageKey,stored);
    let now=0,nextTimer=0,visible=false,refreshes=0,clicks=0,revokes=0;
    const modal={dataset:{importUiVersion:version,importMode:mode,restoreOnly:String(restoreOnly)}};
    let file={name:'synthetic.xlsx',id:1};
    const input={get files(){return file?[file]:[];},set value(v){if(v==='')file=null;}};
    const bar={max:0,value:0,removeAttribute(){}};
    const doc={hidden:false,body:{appendChild(){}},getElementById(id){return id==='importUsersModal'?modal:id==='import-users-file'?input:bar;},
        addEventListener(k,f){nativeHandlers[k]=f;},createElement(){return {click(){clicks++;},remove(){}};}};
    function $(selector) {
        if(selector===doc)return {on(e,t,f){handlers[e+t]=f;return this;}};
        if(typeof selector==='string'&&selector.startsWith('<'))return element(selector);
        if(typeof selector==='string'&&selector.includes(','))return {prop(k,v){selector.split(',').forEach(s=>$(s.trim()).prop(k,v));return this;}};
        if(!els.has(selector))els.set(selector,element(selector));
        const x=els.get(selector);
        x.data=k=>{
            if(k==='import-storage-key')return storageKey;
            if(k==='import-ui-version')return pageVersion;
            if(selector==='#btn-import-execute')return {url:'/ExecuteImportUsers','progress-url':'/ImportUsersProgress','current-url':'/ImportUsersCurrent'}[k];
            if(selector==='#btn-import-preview'&&k==='url')return '/PreviewImportUsers';
            if(selector==='#btn-import-cancel'&&k==='cancel-url')return '/CancelImportUsers';
            if(selector==='#btn-import-download-codes'&&k==='download-url')return '/ImportUsersActivationWorkbook';
            if(selector==='#btn-import-download-template'&&k==='url')return '/DownloadImportUsersTemplate';
            return null;
        };
        return x;
    }
    $('#global-school-selector').val('12');$('#global-school-year').val('2026-2027');$('#admin-manage-token-form input[name="__RequestVerificationToken"]').val(token);
    const window={sessionStorage:{getItem:k=>storage.get(k)||null,setItem(k,v){
        assert.equal(k,storageKey);assert.match(v,/^[0-9a-f-]{36}$/i);storage.set(k,v);
    },removeItem:k=>storage.delete(k)},
        get localStorage(){throw new Error('localStorage forbidden');},location:{href:''},
        addEventListener(k,f){windowHandlers[k]=f;},AdminManageRefreshAfterImport(){refreshes++;},
        fetch(url,options){return new Promise((resolve,reject)=>fetches.push({url,options,resolve,reject}));}
    };
    class FD { constructor(){this.entries=[];} append(k,v){this.entries.push([k,v]);} get(k){return this.entries.find(x=>x[0]===k)?.[1];} }
    class FakeDate extends Date { static now(){return now;} }
    function schedule(fn,ms){let id=++nextTimer;timers.set(id,{at:now+Number(ms),fn});return id;}
    function advance(ms){
        now+=ms;let rounds=0;
        while(true){const due=[...timers].filter(([,x])=>x.at<=now).sort((a,b)=>a[1].at-b[1].at)[0];if(!due)break;
            timers.delete(due[0]);due[1].fn();if(++rounds>100)throw Error('unbounded timer loop');}
    }
    vm.runInNewContext(source,{window,document:doc,jQuery:$,FormData:FD,AbortController,Date:FakeDate,
        CustomFetch:function(){this.get=(url,options)=>requests.push({url,options});this.post=(url,body,options)=>posts.push({url,body,options});},
        bootstrap:{Modal:{getOrCreateInstance:()=>({show(){visible=true;},hide(){visible=false;handlers['hidden.bs.modal#importUsersModal']?.();}})}},
        Swal:{fire(opts){const d={opts};dialogs.push(d);return {then(fn){d.confirm=fn;}};}},
        setTimeout:schedule,clearTimeout:id=>timers.delete(id),URL:{createObjectURL(){return 'blob:synthetic';},revokeObjectURL(){revokes++;}}});
    function respond(q,res){q.options.success(res,'OK',{redirected:false,status:200});q.options.complete?.();}
    function error(q,status='NETWORK_ERROR'){q.options.error?.(null,status);q.options.complete?.();}
    function click(selector){handlers['click'+selector]?.();}
    function setFile(next){file=next;handlers['change#import-users-file']?.();}
    function changeScope(s,y='2026-2027'){$('#global-school-selector').val(s);$('#global-school-year').val(y);handlers['change#global-school-selector, #global-school-year']?.();}
    function hideTab(hidden){doc.hidden=hidden;nativeHandlers.visibilitychange?.();}
    function pagehide(){windowHandlers.pagehide?.();}
    function confirm(){const d=dialogs.at(-1);assert.equal(typeof d.confirm,'function');d.confirm({isConfirmed:true});}
    function validForm(entry,expected){
        assert.equal(entry.body.get('__RequestVerificationToken'),token);assert.equal(entry.body.get('protocol'),'durable-v1');
        assert.equal(entry.body.get('schoolId'),expected.school||'12');assert.equal(entry.body.get('schoolYear'),expected.year||'2026-2027');
        assert.equal(entry.body.get('file'),expected.file);assert.equal(entry.body.get('ticket'),expected.ticket);
        assert.equal(entry.body.get('id'),expected.id);assert.ok(!entry.url.includes('?'));
    }
    return {requests,posts,fetches,dialogs,storage,respond,error,click,setFile,changeScope,hideTab,pagehide,confirm,advance,validForm,
        get visible(){return visible;},get refreshes(){return refreshes;},get clicks(){return clicks;},get revokes(){return revokes;},
        get file(){return file;},el:$,open:()=>window.AdminImportUsersModal.open()};
}
const PRE='#btn-import-preview', EXEC='#btn-import-execute', RETRY='#btn-import-retry-progress',
    CANCEL='#btn-import-cancel', CHECK='#btn-import-check-unknown', DOWNLOAD='#btn-import-download-codes', CLOSE='#importUsersModal [data-import-close]';
function latest(a){return a[a.length-1];}
function initialize(e){assert.match(latest(e.requests).url,/^\/ImportUsersCurrent\?.*protocol=durable-v1/);e.respond(latest(e.requests),missing);}
function preview(e,file){e.setFile(file);e.click(PRE);const post=latest(e.posts);assert.equal(post.url,'/PreviewImportUsers');e.validForm(post,{file});e.respond(post,previewResponse);}
function start(e,file){preview(e,file);assert.equal(e.el(EXEC).disabled,false);e.click(EXEC);e.confirm();const p=latest(e.posts);assert.equal(p.url,'/ExecuteImportUsers');e.validForm(p,{file,ticket:previewTicket});return p;}

(async function(){
    for(const opts of [{version:'2'},{pageVersion:'2'},{mode:'blocked'}]){
        const e=environment(opts);assert.equal(e.requests.length,0);assert.equal(e.posts.length,0);assert.equal(e.el(EXEC).disabled,true);
    }
    const e=environment();initialize(e);
    const first={name:'A.xlsx'},second={name:'B.xlsx'};e.setFile(first);e.click(PRE);const stale=latest(e.posts);
    e.changeScope('13');e.respond(latest(e.requests),missing);e.respond(stale,previewResponse);
    assert.equal(e.el(EXEC).disabled,true,'Late old-scope preview must not enable execute');
    e.setFile(first);e.click(PRE);const staleFile=latest(e.posts);e.setFile(second);e.respond(staleFile,previewResponse);
    assert.equal(e.el(EXEC).disabled,true,'Late changed-file preview denied');
    e.changeScope('12');e.respond(latest(e.requests),missing);preview(e,first);
    const rendered=JSON.stringify(e.el('#import-users-rows').children);assert.ok(!rendered.includes('UNEXPECTED_CODE'));
    const dialogs=e.dialogs.length;e.click(EXEC);e.click(EXEC);assert.equal(e.dialogs.length,dialogs+1);
    e.setFile(second);const count=e.posts.length;e.confirm();assert.equal(e.posts.length,count,'File change during confirm cannot start');
    const pending=start(e,second);
    e.click(EXEC);assert.equal(latest(e.posts),pending,'No duplicate POST');
    e.click(CLOSE);const reads=e.requests.length;e.respond(pending,{IsSuccess:true,Data:A});
    assert.equal(e.requests.length,reads,'Closing during Start must not poll');assert.equal(e.storage.get(storageKey),A);
    e.open();e.respond(latest(e.requests),status(A));e.advance(1500);
    const activePoll=latest(e.requests);assert.match(activePoll.url,/ImportUsersProgress.*id=aaaaaaaa/);
    e.hideTab(true);assert.equal(activePoll.options.signal.aborted,true);
    const before=e.requests.length;e.respond(activePoll,complete(A));e.advance(150000);
    assert.equal(e.requests.length,before);assert.equal(e.refreshes,0,'Hidden stale result must not render/refresh');
    e.hideTab(false);e.respond(latest(e.requests),complete(A));assert.equal(e.refreshes,1);
    e.click(RETRY);e.respond(latest(e.requests),complete(A));assert.equal(e.refreshes,1);
    assert.deepEqual([...e.storage.entries()],[[storageKey,A]]);

    const u=environment();u.respond(latest(u.requests),complete(A));
    const original={name:'unknown.xlsx'},lost=start(u,original);u.error(lost);assert.equal(latest(u.requests).url.startsWith('/ImportUsersCurrent?'),true);
    u.respond(latest(u.requests),complete(A));assert.equal(u.el(PRE).disabled,true,'Old terminal Current is not proof of uncertain new Start');
    const sent=u.posts.length;u.click(EXEC);u.click(PRE);assert.equal(u.posts.length,sent);
    // Different terminal and running Current are also not nonce-correlated.
    u.click(RETRY);u.respond(latest(u.requests),complete(B));
    assert.equal(u.el(PRE).disabled,true,'Different terminal Current must not enable new nonce');
    assert.equal(u.el(DOWNLOAD).disabled,true,'Uncorrelated job should remain aggregate only');
    u.click(RETRY);u.respond(latest(u.requests),status(B));assert.equal(u.storage.get(storageKey),B);
    assert.equal(u.el(PRE).disabled,true);
    u.advance(1500);assert.match(latest(u.requests).url,/ImportUsersProgress.*id=bbbbbbbb/,'Monitor scoped running job without clearing uncertainty');
    u.respond(latest(u.requests),complete(B));assert.equal(u.el(PRE).disabled,true);
    assert.equal(u.posts.length,sent,'No automatic resubmit/new nonce');
    u.click(CHECK);u.click(CHECK);u.confirm();
    const exact=latest(u.posts);assert.equal(u.posts.length,sent+1);assert.equal(exact.url,'/ExecuteImportUsers');
    u.validForm(exact,{file:original,ticket:previewTicket});
    u.respond(exact,{IsSuccess:true,Data:A});assert.match(latest(u.requests).url,/ImportUsersProgress.*id=aaaaaaaa/);
    u.respond(latest(u.requests),complete(A));assert.equal(u.el(PRE).disabled,false,'Exact replay ACK alone resolves uncertainty');

    const rejected=environment();rejected.respond(latest(rejected.requests),complete(A));
    const oldFile={name:'expired.xlsx'};rejected.error(start(rejected,oldFile));rejected.respond(latest(rejected.requests),complete(B));
    rejected.click(CHECK);rejected.confirm();const denied=latest(rejected.posts);rejected.validForm(denied,{file:oldFile,ticket:previewTicket});
    rejected.respond(denied,{IsSuccess:false,Message:'Expired'});rejected.respond(latest(rejected.requests),complete(B));
    assert.equal(rejected.el(PRE).disabled,true);assert.equal(rejected.el(CHECK).disabled,true,'Denied exact replay cannot be repeated or produce new nonce');
    const rejectedCount=rejected.posts.length;rejected.click(CHECK);rejected.click(EXEC);assert.equal(rejected.posts.length,rejectedCount);

    const switched=environment();switched.respond(latest(switched.requests),complete(A));
    switched.error(start(switched,{name:'switch.xlsx'}));switched.respond(latest(switched.requests),complete(B));
    switched.click(CHECK);const switchCount=switched.posts.length;
    switched.changeScope('13');switched.respond(latest(switched.requests),missing);switched.confirm();assert.equal(switched.posts.length,switchCount);
    switched.changeScope('12');switched.respond(latest(switched.requests),complete(B));
    assert.equal(switched.el(PRE).disabled,true,'Uncertainty survives scope switches in memory');
    assert.equal(switched.el(CHECK).disabled,true,'Scope switch discards sensitive frozen recovery handle');

    const cached=environment();cached.respond(latest(cached.requests),complete(A));
    cached.error(start(cached,{name:'pagehide.xlsx'}));cached.respond(latest(cached.requests),complete(B));cached.pagehide();
    cached.open();cached.respond(latest(cached.requests),complete(B));
    assert.equal(cached.el(PRE).disabled,true);assert.equal(cached.el(CHECK).disabled,true,'Pagehide clears File/ticket and keeps non-sensitive unknown latch');

    const inconsistent=environment();initialize(inconsistent);inconsistent.setFile({name:'badcounts.xlsx'});inconsistent.click(PRE);
    inconsistent.respond(latest(inconsistent.posts),{IsSuccess:true,Data:Object.assign({},previewResponse.Data,
        {Rows:[{Status:'error',RowNumber:2},{Status:'error',RowNumber:3}]})});
    assert.equal(inconsistent.el(EXEC).disabled,true,'Mismatched actual row totals never authorize execute');

    const stalePermission=environment();stalePermission.respond(latest(stalePermission.requests),complete(A));stalePermission.click(CLOSE);
    stalePermission.open();assert.equal(stalePermission.el(DOWNLOAD).disabled,true);stalePermission.click(DOWNLOAD);
    assert.equal(stalePermission.fetches.length,0,'Reopen blocks stale receipt until fresh current status');
    stalePermission.error(latest(stalePermission.requests),401);stalePermission.click(DOWNLOAD);assert.equal(stalePermission.fetches.length,0);
    const staleCancel=environment();staleCancel.respond(latest(staleCancel.requests),status(A));staleCancel.advance(1500);
    staleCancel.error(latest(staleCancel.requests),401);assert.equal(staleCancel.el(CANCEL).disabled,true);
    const staleDialogs=staleCancel.dialogs.length;staleCancel.click(CANCEL);assert.equal(staleCancel.dialogs.length,staleDialogs);

    const paused=environment({mode:'durable-paused-v1'});paused.respond(latest(paused.requests),status(A));
    assert.equal(paused.el(PRE).disabled,true);paused.click(PRE);paused.click(EXEC);assert.equal(paused.posts.length,0);
    paused.click(CANCEL);paused.click(CANCEL);assert.equal(paused.dialogs.length,1);paused.confirm();
    const stop=latest(paused.posts);assert.equal(stop.url,'/CancelImportUsers');paused.validForm(stop,{id:A});
    paused.respond(stop,{IsSuccess:true});assert.match(latest(paused.requests).url,/ImportUsersProgress/);
    paused.respond(latest(paused.requests),status(A,{IsTerminal:true,Stopped:3,CanCancel:false,CanDownload:false,State:'cancelled'}));
    assert.match(paused.el('#import-users-summary').textContent,/50\/53.*Dừng 3/);
    paused.click(DOWNLOAD);assert.equal(paused.fetches.length,0,'Aggregate-only reauth cannot download');
    paused.click(CLOSE);assert.equal(paused.posts.length,1,'Close never sends cancel');

    const d=environment();d.respond(latest(d.requests),complete(A));d.click(DOWNLOAD);
    const dl=latest(d.fetches);assert.equal(dl.url,'/ImportUsersActivationWorkbook');assert.equal(dl.options.method,'POST');
    assert.equal(dl.options.redirect,'error');d.validForm({url:dl.url,body:dl.options.body},{id:A});
    const response={ok:true,redirected:false,headers:{get:k=>k==='Content-Type'?'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet':null},
        blob:async()=>({size:100})};
    dl.resolve(response);await new Promise(resolve=>setImmediate(resolve));
    d.advance(0);assert.equal(d.clicks,1);assert.equal(d.revokes,1);
    d.click(DOWNLOAD);const old=latest(d.fetches);d.changeScope('13');d.respond(latest(d.requests),missing);
    old.resolve(response);await new Promise(resolve=>setImmediate(resolve));
    assert.equal(d.clicks,1,'Old-scope workbook cannot trigger download');
    d.changeScope('12');d.respond(latest(d.requests),complete(A));d.click(DOWNLOAD);
    latest(d.fetches).resolve({ok:false,redirected:false,headers:{get:()=>null}});await new Promise(resolve=>setImmediate(resolve));
    assert.equal(d.clicks,1,'409 does not generate a Blob download');
    d.click(DOWNLOAD);const timed=latest(d.fetches);d.advance(30000);assert.equal(timed.options.signal.aborted,true);
    timed.resolve(response);await new Promise(resolve=>setImmediate(resolve));assert.equal(d.clicks,1,'Aborted timeout cannot download even if transport ignores signal');

    const limited=environment();limited.respond(latest(limited.requests),status(A));const n=limited.requests.length;
    limited.advance(121000);assert.equal(limited.requests.length,n,'Bounded visible polling stops without keepalive');
    assert.equal(limited.el(RETRY).hidden,false);
    const restored=environment({restoreOnly:true,stored:A});assert.equal(restored.visible,false);
    restored.respond(latest(restored.requests),status(A));assert.equal(restored.visible,true);assert.equal(restored.storage.get(storageKey),A);
    const malformed=environment();malformed.respond(latest(malformed.requests),status(A,{Created:100}));
    assert.equal(malformed.el(PRE).disabled,true,'Malformed aggregate cannot authorize Start');
    console.log('PASS durable import offline VM: version/mode, exact form scope, stale counts/File/preview, single Start, unknown Current stays blocked, explicit exact replay only, pagehide, fresh sensitive flags, hidden/bounded polling, paused cancel, receipt POST/Blob/timeout, aggregate and GUID-only storage.');
})().catch(err=>{console.error(err);process.exitCode=1;});
