// Explicit POST practice and lesson happy paths on the one approved synthetic fixture.
// HTTP only: k6 does not load the draw.io iframe or contact an external editor.
import http from 'k6/http';
import { check, fail } from 'k6';
import { Rate } from 'k6/metrics';
import { requireRouteScope, routeOrigin, routeHosts } from './route-security-scope.mjs';
const scope = requireRouteScope(JSON.parse(open(__ENV.ROUTE_PROBE_SCOPE_FILE)), __ENV);
const failure = new Rate('route_extra_failure');
export const options = {
    scenarios:{ route_extra:{ executor:'shared-iterations', vus:1, iterations:1, maxDuration:'2m' } },
    hosts:routeHosts, maxRedirects:0, insecureSkipTLSVerify:false,
    systemTags:['method','status','name','expected_response'], thresholds:{route_extra_failure:['rate==0']}
};
function req(method,path,name,body=null,ajax=false){
    return http.request(method,routeOrigin+path,body,{redirects:0,timeout:'15s',tags:{name},
        headers:ajax?{'X-Requested-With':'XMLHttpRequest',Accept:'application/json'}:{}});
}
function ok(value,label){failure.add(!value);if(!check(value,{[label]:v=>v===true}))fail('route extra failed: '+label);}
function token(response,selector){ok(response.status===200&&!!response.body,'token page');
    const t=response.html().find(selector+' input[name="__RequestVerificationToken"]').first().attr('value');
    ok(!!t,'antiforgery token');return t;}
function redirect(response,...paths){return response.status===302&&paths.some(p=>response.headers.Location===p||response.headers.Location===routeOrigin+p);}
function identity(response){
    const id=/\bconst practiceId = ([1-9]\d*);/.exec(response.body||'');
    const opened=/formData\.append\('openedToken', '([a-f0-9-]{36})'\)/i.exec(response.body||'');
    ok(response.status===200&&!!id&&!!opened,'existing draw.io workspace identity');
    return {id:id[1],opened:opened[1]};
}
export default function(){
    const login=token(req('GET','/Account/Login','login-page'),'#login');
    ok(redirect(req('POST','/Account/Login','login',{UsernameOrEmail:scope.prefix+'_s001',Password:__ENV.LOADTEST_PASSWORD,
        ReturnUrl:'/Exam',__RequestVerificationToken:login}),'/Exam'),'synthetic student login');
    const session=token(req('GET','/Exam','catalog'),'#global-logout-form');
    try{
        const workspace='/Practice/Workspace?topicId='+scope.topicId;
        ok(redirect(req('POST','/Practice/OpenWorkspace','practice-open',{topicId:scope.topicId,__RequestVerificationToken:session}),workspace),
            'explicit draw.io POST open');
        const first=req('GET',workspace,'workspace-read');
        const a=identity(first);
        const second=req('GET',workspace,'workspace-refresh');
        const b=identity(second);
        ok(a.id===b.id&&a.opened===b.opened,'GET preserves drawing open token');
        const csrf=token(second,'#workspace-antiforgery-form');
        const closed=req('POST','/Practice/CloseSession','workspace-close',{practiceId:a.id,markAsSubmitted:'false',
            openedToken:a.opened,__RequestVerificationToken:csrf},true);
        let result=null;try{result=closed.json();}catch(_){}
        ok(closed.status===200&&!!result&&result.IsSuccess===true,'explicit temporary drawing close');
        ok(redirect(req('GET',workspace,'workspace-read-locked'),'/Practice','/Practice/Index'),'GET does not reopen closed workspace');
        if(scope.lessonId>0){
            const lesson='/Lesson/Study/'+scope.lessonId;
            ok(redirect(req('POST','/Lesson/StudyStart','study-start',{id:scope.lessonId,step:'#step-theory',__RequestVerificationToken:session}),
                lesson+'#step-theory'),'explicit lesson visit POST');
            ok(req('GET',lesson,'lesson-read').status===200&&req('GET',lesson,'lesson-refresh').status===200,'lesson read/refresh');
        }
    }finally{ok(req('POST','/Account/Logout','logout',{__RequestVerificationToken:session}).status===302,'synthetic student logout');}
}
