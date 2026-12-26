// One separately scoped synthetic teacher. Server-rendered dashboard spot
// check; does not execute client JS/spinners or access cloud/external endpoints.
import http from 'k6/http';
import { check, fail } from 'k6';
import { Counter, Rate, Trend } from 'k6/metrics';
import { teacherSpotConfig,provedLoopbackResponse,exactTeacherDashboardIdentity } from './login-staging.mjs';

const cfg=teacherSpotConfig(__ENV);
const failures=new Rate('teacher_spot_failure');
const success=new Counter('teacher_spot_ready_count');
const postWall=new Trend('teacher_login_post_wall_ms',true);
const postHttp=new Trend('teacher_login_post_http_ms',true);
const dashHttp=new Trend('teacher_dashboard_get_http_ms',true);
const dashReady=new Trend('teacher_dashboard_ready_wall_ms',true);
const flow=new Trend('teacher_login_flow_wall_ms',true);
export const options={scenarios:{teacher:{executor:'per-vu-iterations',vus:1,iterations:1,maxDuration:'180s'}},
    maxRedirects:0,insecureSkipTLSVerify:false,hosts:{[cfg.host]:cfg.remoteIp},
    systemTags:['status','method','name','scenario','expected_response'],
    thresholds:{teacher_spot_failure:['rate==0'],teacher_spot_ready_count:['count==1']}};
function ok(value,stage) {
    failures.add(!value);
    if(!check(value,{[stage]:x=>x===true})) fail('Synthetic teacher spot failed: '+stage);
}
function get(path,name) {
    const r=http.get(cfg.base+path,{redirects:0,timeout:'90s',tags:{name}});
    ok(provedLoopbackResponse(r),'verified loopback teacher GET peer');
    return r;
}
function token(r,selector) {
    return r.status===200 && r.body ? r.html().find(selector+' input[name="__RequestVerificationToken"]').first().attr('value') : null;
}
export default function() {
    const form=get('/Account/Login','teacher-login-form');
    const csrf=token(form,'#login');
    ok(!!csrf,'teacher login CSRF form');
    const started=Date.now();
    const r=http.post(cfg.base+'/Account/Login',
        {__RequestVerificationToken:csrf,UsernameOrEmail:cfg.username,Password:cfg.password,ReturnUrl:'/TeacherDashboard'},
        {redirects:0,timeout:'90s',tags:{name:'teacher-login-post'}});
    postWall.add(Date.now()-started);postHttp.add(r.timings.duration);
    ok(provedLoopbackResponse(r),'verified loopback teacher POST peer');
    const loc=r.headers.Location||'';
    ok(r.status===302 && ['/TeacherDashboard','/TeacherDashboard/Index',cfg.base+'/TeacherDashboard',cfg.base+'/TeacherDashboard/Index'].includes(loc),
        'teacher redirect local dashboard only');
    const readyStart=Date.now();
    const page=get('/TeacherDashboard','teacher-dashboard');
    dashHttp.add(page.timings.duration);
    ok(page.status===200 && !!token(page,'#global-logout-form') && !!token(page,'#teacher-dash-token-form'),
        'teacher dashboard authenticated forms');
    const doc=page.html();
    ok(doc.find('main.teacher-dashboard-page').size()===1,'teacher page server markup');
    const identity=doc.find('#nav-teacher-profile .workspace-user-name');
    const classes=doc.find('#exam-filter-class option[data-class-name]');
    const names=Array.from({length:classes.size()},(_,i)=>classes.eq(i).attr('data-class-name'));
    ok(exactTeacherDashboardIdentity(identity.size(),identity.text(),cfg.username,names,cfg.expectedClass),
        'exact synthetic teacher and assigned class only');
    dashReady.add(Date.now()-readyStart);flow.add(Date.now()-started);success.add(1);
}
