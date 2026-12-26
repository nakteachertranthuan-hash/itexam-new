'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('fs');
const path = require('path');
const grade = require('../Scripts/workspace-grade-intent.js');
const id = 71, nonce = '11111111-2222-3333-4444-555555555555', nonce2 = 'aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee';
const rev = '9007199254740993';
const context = (overrides = {}) => ({ IsSuccess: true, Data: Object.assign({
    Mode: 'Enabled', PracticeId: id, Score: 4.25, TeacherFeedback: 'current feedback',
    Revision: rev, ContextToken: 'opaque-token', RequestId: nonce, CanEdit: true, IsBlocked: false
}, overrides) });
const receipt = (status, other = {}) => ({ IsSuccess: status === 'Applied', Message: 'message', Data: Object.assign({
    Status: status, IsSuccess: status === 'Applied', PracticeId: id, RequestId: nonce,
    ExpectedGradeRevision: rev, AppliedGradeRevision: status === 'Applied' ? '9007199254740994' : null,
    Score: status === 'Applied' ? 9.5 : null, TeacherFeedback: status === 'Applied' ? 'old receipt' : null
}, other) });
const deferred = () => { let resolve, reject; const promise = new Promise((a,b)=>{resolve=a;reject=b;}); return {promise,resolve,reject}; };
function fixture(replies = []) {
    const calls = [], views = [], applied = [];
    let current = true;
    const adapter = {
        isCurrent:()=>current,
        send(kind, data){calls.push({kind,data:{...data}});const next=replies.shift(); return typeof next==='function'?next():next;},
        render(v){views.push(v);},
        applied(x){applied.push(x);}
    };
    const client = grade.create(id,adapter);
    return {client,calls,views,applied,adapter,hide:()=>{current=false;},show:()=>{current=true;},last:()=>views[views.length-1]};
}
test('legacy is enabled only after explicit server Legacy; no typed POST', async ()=>{
    const f=fixture([{IsSuccess:true,Data:{Mode:'Legacy'}}]);
    assert.equal(f.client.isLegacy(),false);await f.client.start();
    assert.equal(f.client.isLegacy(),true);assert.equal(f.last().canEdit,true);
    assert.equal(f.last().values,null);
    await f.client.save('8','draft');assert.equal(f.calls.length,1);
});
test('fresh exact current score/feedback displayed before editing; revision stays string',async()=>{
    const d=deferred(),f=fixture([()=>d.promise,receipt('Pending')]);
    const loading=f.client.start();assert.equal(f.last().canEdit,false);
    d.resolve(context());await loading;
    assert.deepEqual(f.last().values,{score:'4.25',feedback:'current feedback'});assert.equal(f.last().canEdit,true);
    await f.client.save('9,5','  chosen feedback  ');
    assert.equal(f.last().canEdit,false);assert.equal(f.last().frozen,true);
    assert.deepEqual(f.calls[1].data,{practiceId:id,requestId:nonce,contextToken:'opaque-token',score:'9,5',teacherFeedback:'  chosen feedback  '});
});
test('lost reply freezes exact nonce and raw values; duplicate click and changed fields cannot alter retry',async()=>{
    const d=deferred(),f=fixture([context(),()=>d.promise,receipt('Pending'),receipt('Hold'),receipt('Applied')]);
    await f.client.start();const first=f.client.save('8,255','fixed');
    await f.client.save('2','wrong');d.reject(new Error('lost reply'));await first;
    assert.equal(f.last().mode,'ambiguous');assert.equal(f.last().canEdit,false);assert.equal(f.applied.length,0);
    await f.client.save('10','changed');assert.deepEqual(f.calls[1].data,f.calls[2].data);
    await f.client.status();assert.deepEqual(f.calls[3].data,{practiceId:id,requestId:nonce,contextToken:'opaque-token'});
    assert.equal(f.last().mode,'hold');assert.match(f.last().message,/Chưa xác nhận lưu điểm/);
    await f.client.save('0','changed again');assert.deepEqual(f.calls[1].data,f.calls[4].data);
    assert.equal(f.applied.length,1);assert.equal(f.last().values,null);
    assert.equal(f.client.isUnresolved(),false);
});
test('only exact matching typed Applied ACK; old nonce, target, revision or false success never ACK',async()=>{
    const f=fixture([context(),receipt('Applied',{RequestId:nonce2}),receipt('Applied',{PracticeId:999}),
        receipt('Applied',{ExpectedGradeRevision:'1'}),receipt('Applied',{AppliedGradeRevision:'9007199254740995'}),
        {...receipt('Applied'),IsSuccess:false},receipt('Pending')]);
    await f.client.start();await f.client.save('8','fixed');
    for(let i=0;i<5;i++){assert.equal(f.applied.length,0);assert.equal(f.client.isUnresolved(),true);await f.client.status();}
    assert.equal(f.applied.length,0);assert.equal(f.last().mode,'pending');
});
test('ambiguous then expired/no receipt requires explicit reload; cannot silently mint new nonce',async()=>{
    const f=fixture([context(),()=>Promise.reject(Error('lost')),receipt('Rejected',{ReloadRequired:true}),context({RequestId:nonce2,Revision:'5',Score:6})]);
    await f.client.start();await f.client.save('8','fixed');await f.client.status();
    assert.equal(f.last().canReload,true);assert.equal(f.client.isUnresolved(),true);assert.equal(f.last().canSave,false);
    await f.client.save('5','different');assert.equal(f.calls.length,3);
    await f.client.reload();assert.equal(f.client.isUnresolved(),false);assert.deepEqual(f.last().values,{score:'6',feedback:'current feedback'});
    assert.equal(f.calls[3].kind,'context');
});
test('failed, malformed, paused or stale legacy reload preserves frozen request until valid owner recovery',async()=>{
    const p=receipt('Hold').Data;
    const f=fixture([context(),receipt('Rejected',{ReloadRequired:true}),()=>Promise.reject(Error('offline')),
        context({ContextToken:null}),context({Mode:'Paused',CanEdit:false,ContextToken:null}),
        {IsSuccess:true,Data:{Mode:'Legacy'}},context({CanEdit:false,Pending:p,RequestedScore:'8.26',RequestedFeedback:'canonical'})]);
    await f.client.start();await f.client.save('8,255','frozen raw');
    for(let i=0;i<4;i++){
        const loading=f.client.reload();assert.equal(f.client.isUnresolved(),true);assert.deepEqual(f.last().values,{score:'8,255',feedback:'frozen raw'});
        await loading;assert.equal(f.client.isUnresolved(),true);assert.equal(f.last().canReload,true);
        assert.equal(f.last().canEdit,false);assert.equal(f.client.isLegacy(),false);
        assert.deepEqual(f.last().values,{score:'8,255',feedback:'frozen raw'});
    }
    await f.client.reload();assert.equal(f.client.isUnresolved(),true);assert.equal(f.last().mode,'hold');
    assert.deepEqual(f.last().values,{score:'8.26',feedback:'canonical'});
});
test('exact bigint decimal carry and upper bound are not JS Number', async()=>{
    const f=fixture([context({Revision:'9223372036854775806'}),receipt('Applied',{ExpectedGradeRevision:'9223372036854775806',AppliedGradeRevision:'9223372036854775807'})]);
    await f.client.start();await f.client.save('8','fixed');assert.equal(f.applied.length,1);
    for(const invalid of ['9223372036854775807','9223372036854775808','0001']){
        const v=fixture([context({Revision:invalid})]);await v.client.start();
        assert.equal(v.last().canEdit,false);
    }
});
test('definitive rejection alone can permit explicit reload, not automatic new request',async()=>{
    const f=fixture([context(),receipt('Rejected',{DefinitiveNoIntent:true}),context({RequestId:nonce2})]);
    await f.client.start();await f.client.save('wrong','draft');
    assert.equal(f.last().canReload,true);assert.equal(f.calls.length,2);
    await f.client.reload();assert.equal(f.last().canEdit,true);
});
test('reload recovery freezes server canonical pending owner request, not current grade or stale draft',async()=>{
    const p=receipt('Hold').Data;
    const f=fixture([context({CanEdit:false,Pending:p,RequestedScore:'8.26',RequestedFeedback:'normalized'}),receipt('Pending')]);
    await f.client.start();assert.equal(f.last().mode,'hold');assert.equal(f.last().canEdit,false);
    assert.deepEqual(f.last().values,{score:'8.26',feedback:'normalized'});
    await f.client.save('9','new');assert.deepEqual(f.calls[1].data,{practiceId:id,requestId:nonce,contextToken:'opaque-token',score:'8.26',teacherFeedback:'normalized'});
});
test('paused or generic other actor fence cannot save, no legacy fallback',async()=>{
    for(const d of [context({Mode:'Paused',CanEdit:false,ContextToken:null,RequestId:null}), context({CanEdit:false,IsBlocked:true,ContextToken:null}),
        {IsSuccess:false,Message:'unavailable'},context({PracticeId:999})]){
        const f=fixture([d]);await f.client.start();assert.equal(f.last().canEdit,false);assert.equal(f.client.isLegacy(),false);
        await f.client.save('8','draft');assert.equal(f.calls.length,1);
    }
    const f=fixture([context(),receipt('Applied'),{IsSuccess:true,Data:{Mode:'Legacy'}}]);
    await f.client.start();await f.client.save('8','x');await f.client.reload();assert.equal(f.client.isLegacy(),false);
});
test('modal target switch suppresses stale completion; same exact pending client reattach restores immutable state',async()=>{
    const d=deferred(),f=fixture([context(),()=>d.promise,receipt('Applied')]);
    await f.client.start();const first=f.client.save('8','frozen');f.hide();const before=f.views.length;
    d.resolve(receipt('Pending'));await first;assert.equal(f.views.length,before);assert.equal(f.applied.length,0);
    assert.equal(f.client.needsRetention(),true);
    f.show();f.client.attach(f.adapter);assert.equal(f.last().mode,'pending');assert.deepEqual(f.last().values,{score:'8',feedback:'frozen'});
    await f.client.status();assert.equal(f.applied.length,1);assert.equal(f.client.needsRetention(),false);
});
test('applied historical receipt never populates score and next explicit fresh context displays current newer grade',async()=>{
    const f=fixture([context(),receipt('Applied'),context({RequestId:nonce2,Revision:'9007199254740995',Score:7,TeacherFeedback:'newer current'})]);
    await f.client.start();await f.client.save('9.5','old receipt');
    assert.equal(f.applied.length,1);assert.equal(f.last().values,null);
    await f.client.reload();assert.deepEqual(f.last().values,{score:'7',feedback:'newer current'});
});
test('actual Review and Dashboard views wire typed routes, freeze core, no typed expired-form storage; Exam path stays distinct',()=>{
    const read=p=>fs.readFileSync(path.join(__dirname,'..',p),'utf8').replace(/\r\n/g,'\n');
    const review=read('Views/Practice/Review.cshtml'),dash=read('Views/TeacherDashboard/Index.cshtml');
    for(const v of [review,dash]){
        assert.match(v,/workspace-grade-intent\.js"\)\?v=20261226-grade-1/);assert.match(v,/GradeContext", "Practice"/);
        assert.match(v,/GradePracticeIntent", "Practice"/);assert.match(v,/GradeReceipt", "Practice"/);
        assert.match(v,/GradePractice", "Practice"/);assert.match(v,/isLegacy\(\)/);
        assert.match(v,/__RequestVerificationToken/);
    }
    assert.match(review,/applied\(receipt\)[\s\S]*gradeClient\.reload\(\)/);
    assert.match(dash,/!isExam && !target\.workspaceGrade\?\.isLegacy\(\)\) return null/);
    assert.match(dash,/workspaceGradeClients = new Map\(\)/);
    assert.match(dash,/if \(target\.isExam\) \{\s*saveExamPracticeGrades\(target, \$btn, false\);\s*return;/);
    assert.match(dash,/GradePracticeAnswer", "Exam"/);
    const module=read('Scripts/workspace-grade-intent.js');
    assert.doesNotMatch(module,/\b(localStorage|sessionStorage|document\.cookie)\b/);
});
