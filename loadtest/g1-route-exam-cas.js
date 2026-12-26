// One synthetic student, four isolated HTTP phases; SQL digest checkpoints owned by PowerShell.
// No network beyond pinned loopback origin. Never print room code, password, tokens, or response bodies.
import http from 'k6/http';
import { check, fail } from 'k6';
import { Rate } from 'k6/metrics';
import { requireRouteScope, routeOrigin, routeHosts } from './route-security-scope.mjs';
const scope=requireRouteScope(JSON.parse(open(__ENV.ROUTE_PROBE_SCOPE_FILE)),__ENV);
const phase=__ENV.ROUTE_PROBE_EXAM_PHASE;
if(!['prepare','stale','confirm','receipt'].includes(phase))throw new Error('Unapproved exam phase.');
const failures=new Rate('route_exam_cas_failure');
export const options={scenarios:{route_exam_cas:{executor:'shared-iterations',vus:1,iterations:1,maxDuration:'2m'}},
 hosts:routeHosts,maxRedirects:0,insecureSkipTLSVerify:false,
 systemTags:['method','status','name','expected_response'],thresholds:{route_exam_cas_failure:['rate==0']}};
// Fixed allowlisted status/check markers, separate from ACK receipt payload records.
// Never serialize a path, body, response header, room code, token or credential.
const safeSteps=new Set(["login-page","login","exam-index","protected-exam-start","exam-read","save","submit-stale","submit-confirm","submit-receipt","logout"]);
const safeChecks=new Set(["token page","antiforgery token","JSON transport","JSON envelope","scoped exam attempt and questions","same attempt receipt","verified SQL checkpoint IDs","synthetic student login","private synthetic room","protected POST clean redirect","new zero revisions","A server committed with ACK","B server committed A at newer rev","same exam and three question IDs","server revisions before final submit","stale different-byte batch rejected","synthetic student logout"]);
function ok(v,label){
 if(!safeChecks.has(label))fail('unapproved CAS check label');
 const passed=v===true;
 console.log('ITEXAM_CAS_CHECK '+JSON.stringify({phase,check:label,passed}));
 failures.add(!passed);if(!check(passed,{[label]:x=>x===true}))fail('route exam CAS failed: '+label);
}
function req(method,path,name,body=null,ajax=false){
 if(!safeSteps.has(name))fail('unapproved CAS transport label');
 const r=http.request(method,routeOrigin+path,body,{redirects:0,timeout:'15s',
 tags:{name},headers:ajax?{'X-Requested-With':'XMLHttpRequest',Accept:'application/json'}:{}});
 if(!Number.isInteger(r.status)||r.status<0||r.status>599)fail('unapproved CAS transport status');
 console.log('ITEXAM_CAS_STEP '+JSON.stringify({phase,step:name,status:r.status}));
 return r;
}
function token(r,selector){ok(r.status===200&&!!r.body,'token page');
 const t=r.html().find(selector+' input[name="__RequestVerificationToken"]').first().attr('value');ok(!!t,'antiforgery token');return t;}
function redir(r,path){return r.status===302&&(r.headers.Location===path||r.headers.Location===routeOrigin+path);}
function result(r){ok(r.status===200,'JSON transport');let value=null;try{value=r.json();}catch(_){}
 ok(value!==null&&typeof value.IsSuccess==='boolean','JSON envelope');return value;}
const username=scope.prefix+'_s001';
const payload=x=>JSON.stringify({selectedId:x});
function evidence(attempt,id,revision,selectedId){console.log('ITEXAM_ACK '+JSON.stringify({prefix:scope.prefix,username,
 examId:scope.examId,attemptId:attempt,questionId:id,revision:String(revision),selectedId}));}
function page(){const r=req('GET','/Exam/TakeExam/'+scope.examId,'exam-read');
 const csrf=token(r,'#exam-antiforgery-form'),h=r.html();
 const attempt=h.find('#questions-container').attr('data-session-exam-attempt');
 const cards=h.find('.question-card[data-question-type="1"]');
 const ids=Array.from({length:cards.size()},(_,i)=>cards.eq(i).attr('data-question-id')).sort((a,b)=>Number(a)-Number(b));
 const revisions=new Map(Array.from({length:cards.size()},(_,i)=>[cards.eq(i).attr('data-question-id'),cards.eq(i).attr('data-answer-version')]));
 ok(/^[1-9]\d*$/.test(attempt)&&ids.length===30&&new Set(ids).size===30&&ids.every(id=>/^[1-9]\d*$/.test(id)),'scoped exam attempt and questions');
 return {attempt,ids,revisions,csrf};}
function saved(p,id,rev,selected){return result(req('POST','/Exam/SaveAnswer','save',{__RequestVerificationToken:p.csrf,
 AttemptId:p.attempt,QuestionId:id,ExpectedAnswerRevision:String(rev),StudentAnswerJson:payload(selected)},true));}
function submit(attempt,csrf,answers){
 const fields={__RequestVerificationToken:csrf,AttemptId:attempt,IsTimeoutAutoSubmit:'false'};
 answers.forEach(([id,rev,selected],i)=>{const prefix='FinalAnswers['+i+']';
  fields[prefix+'.AttemptId']=attempt;fields[prefix+'.QuestionId']=id;
  fields[prefix+'.ExpectedAnswerRevision']=String(rev);fields[prefix+'.StudentAnswerJson']=payload(selected);
 });
 return result(req('POST','/Exam/SubmitExam','submit-'+phase,fields,true));
}
function receipt(attempt,r){ok(r.IsSuccess===true&&String(r.Data?.attemptId)===attempt&&
 (r.Data.redirectUrl==='/Exam/Result/'+attempt||r.Data.redirectUrl===routeOrigin+'/Exam/Result/'+attempt),'same attempt receipt');}
function scopedIds(){
 const values=[__ENV.ROUTE_PROBE_ATTEMPT_ID,__ENV.ROUTE_PROBE_QA,__ENV.ROUTE_PROBE_QB,__ENV.ROUTE_PROBE_QC];
 ok(values.every(x=>typeof x==='string'&&/^[1-9]\d*$/.test(x))&&new Set(values.slice(1)).size===3,'verified SQL checkpoint IDs');
 return values;
}
export default function(){
 const login=token(req('GET','/Account/Login','login-page'),'#login');
 ok(redir(req('POST','/Account/Login','login',{UsernameOrEmail:username,Password:__ENV.LOADTEST_PASSWORD,
  ReturnUrl:'/Exam',__RequestVerificationToken:login}),'/Exam'),'synthetic student login');
 const logout=token(req('GET','/Exam','exam-index'),'#global-logout-form');
 try{
  if(phase==='prepare'){
   const code=__ENV.LOADTEST_ROOM_CODE;
   ok(typeof code==='string'&&/^qa_route_[0-9a-f]{32}$/.test(code),'private synthetic room');
   const start=req('POST','/Exam/StartExam','protected-exam-start',{id:scope.examId,accessCode:code,__RequestVerificationToken:logout});
   ok(redir(start,'/Exam/TakeExam/'+scope.examId)&&!String(start.headers.Location).includes(code),'protected POST clean redirect');
   const p=page(),[a,b,c]=p.ids;
   ok(p.ids.every(id=>p.revisions.get(id)==='0'),'new zero revisions');
   const first=saved(p,a,0,'A');ok(first.IsSuccess&&first.Data==='1','A server committed with ACK');
   // Evidence observes ACK, but the simulated client intentionally retains old base 0 + exact A payload.
   evidence(p.attempt,a,1,'A');
   const second=saved(p,b,0,'A');ok(second.IsSuccess&&second.Data==='1','B server committed A at newer rev');
   evidence(p.attempt,b,1,'A');
   return;
  }
  const [attempt,a,b,c]=scopedIds();
  const finalAnswers=[[a,0,'A'],[b,1,'B'],[c,0,'A']];
  if(phase==='receipt'){receipt(attempt,submit(attempt,logout,finalAnswers));return;}
  const p=page();ok(p.attempt===attempt&&p.ids[0]===a&&p.ids[1]===b&&p.ids[2]===c,'same exam and three question IDs');
  ok(p.revisions.get(a)==='1'&&p.revisions.get(b)==='1'&&p.revisions.get(c)==='0','server revisions before final submit');
  if(phase==='stale'){
   // Fresh sibling first: any partial update before the stale different-byte answer must roll back.
   const denied=submit(attempt,p.csrf,[[c,0,'A'],[b,0,'B'],[a,0,'A']]);
   ok(denied.IsSuccess===false,'stale different-byte batch rejected');return;
  }
  const accepted=submit(attempt,p.csrf,finalAnswers);receipt(attempt,accepted);
  // SQL reconciliation proves A exact replay remains r1, B new B becomes r2, C fresh A becomes r1.
  evidence(attempt,b,2,'B');evidence(attempt,c,1,'A');
  console.log('ITEXAM_RECEIPT '+JSON.stringify({prefix:scope.prefix,username,examId:scope.examId,attemptId:attempt}));
 }finally{ok(req('POST','/Account/Logout','logout',{__RequestVerificationToken:logout}).status===302,'synthetic student logout');}
}
