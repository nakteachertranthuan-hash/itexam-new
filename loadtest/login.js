// Synthetic login-only workload, invoked solely by the pinned private IIS lab.
// Does not follow arbitrary redirects, produce credential/body logs, or logout
// before the private SQL reconciliation verifies all admitted sessions.
import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Counter, Rate, Trend } from 'k6/metrics';
import exec from 'k6/execution';
import { loginFixtureConfig, exactGenericLoginDenial, provedLoopbackResponse, exactSyntheticBrowserIdentity } from './login-staging.mjs';

const cfg = loginFixtureConfig(__ENV);
const failure = new Rate('login_fixture_failure');
const validSuccess = new Rate('valid_login_success');
const deniedSuccess = new Rate('denied_login_success');
const ready = new Counter('login_ready_count');
const validStarted = new Counter('valid_login_started');
const validPost = new Counter('valid_login_post_ok');
const validProtected = new Counter('valid_login_protected_ok');
const validIdentity = new Counter('valid_login_identity_ok');
const deniedStarted = new Counter('denied_login_started');
const deniedPost = new Counter('denied_login_post_ok');
const deniedProtected = new Counter('denied_login_protected_ok');
const validPostMs = new Trend('valid_login_post_ms', true);
const validPostHttpMs = new Trend('valid_login_post_http_ms', true);
const validFlowMs = new Trend('valid_login_flow_ms', true);
const deniedPostMs = new Trend('denied_login_post_ms', true);
const deniedFlowMs = new Trend('denied_login_flow_ms', true);
const protectedMs = new Trend('login_protected_get_ms', true);
const protectedReadyMs = new Trend('login_protected_ready_ms', true);

export const options = {
    scenarios: { logins: { executor: 'per-vu-iterations', vus: cfg.vus, iterations: 1,
        maxDuration: (cfg.barrier + 150) + 's' } },
    maxRedirects: 0,
    insecureSkipTLSVerify: false,
    hosts: { [cfg.host]: cfg.remoteIp },
    systemTags: ['status', 'method', 'name', 'scenario', 'expected_response'],
    thresholds: Object.assign({ login_fixture_failure: ['rate==0'], valid_login_success: ['rate==1'] },
        cfg.mode === 'mixed' ? { denied_login_success: ['rate==1'] } : {}),
};
export function setup() { return { at: Date.now() + cfg.barrier * 1000 }; }

function ok(value, stage) {
    failure.add(!value);
    if (!check(value, { [stage]: x => x === true })) fail('Synthetic login lab failed: ' + stage);
}
function get(path, name) {
    const response=http.get(cfg.base + path, { redirects: 0, tags: { name }, timeout: '60s' });
    ok(provedLoopbackResponse(response),'exact loopback TLS peer');
    return response;
}
function tokenFrom(response, selector) {
    if (response.status !== 200 || !response.body) return null;
    return response.html().find(selector + ' input[name="__RequestVerificationToken"]').first().attr('value');
}
function localExamRedirect(result) {
    const location = result.headers.Location || '';
    return result.status === 302 && (location === '/Exam' || location === cfg.base + '/Exam');
}
function localLoginRedirect(result) {
    const location = result.headers.Location || '';
    return result.status === 302 &&
        (location === '/Account/Login' || location.startsWith('/Account/Login?') ||
         location === cfg.base + '/Account/Login' || location.startsWith(cfg.base + '/Account/Login?'));
}
function renderedGenericDenial(response) {
    // Decode HTML text rather than logging username/form or response body.
    if (response.status !== 200 || !response.body || !tokenFrom(response, '#login')) return false;
    const summary=response.html().find('.validation-summary-errors');
    const items=summary.find('li');
    const messages=Array.from({length:items.size()},(_,i)=>items.eq(i).text());
    return exactGenericLoginDenial(summary.size(),messages,summary.text());
}

export default function(schedule) {
    const index = exec.vu.idInTest;
    const valid = index <= cfg.students;
    const knownWrong = !valid && index <= cfg.students + 12;
    const username = valid ? cfg.prefix + '_s' + String(index).padStart(3, '0') :
        cfg.prefix + (knownWrong ? '_bad' : '_unknown');
    const password = valid ? cfg.password : cfg.password + '-wrong';
    const form = get('/Account/Login', 'login-form');
    const token = tokenFrom(form, '#login');
    ok(!!token, 'login CSRF form');
    ok(Date.now() <= schedule.at, 'login form ready before shared barrier');
    ready.add(1);
    sleep(Math.max(0, schedule.at - Date.now()) / 1000);
    const started = Date.now();
    (valid ? validStarted : deniedStarted).add(1);
    const result = http.post(cfg.base + '/Account/Login', {
        __RequestVerificationToken: token, UsernameOrEmail: username, Password: password, ReturnUrl: '/Exam',
    }, { redirects: 0, timeout: '90s', tags: { name: valid ? 'valid-login-post' : 'denied-login-post' } });
    const postWallMs=Date.now()-started;
    ok(provedLoopbackResponse(result),'exact loopback TLS POST peer');
    if (valid) {
        validPostMs.add(postWallMs);
        validPostHttpMs.add(result.timings.duration);
        const posted = localExamRedirect(result);
        validPost.add(posted ? 1 : 0);
        validSuccess.add(posted);
        ok(posted, 'valid login returns local Exam redirect');
        const readyStarted=Date.now();
        const proof = get('/Exam', 'valid-protected-get');
        protectedMs.add(proof.timings.duration);
        const accepted = proof.status === 200 && !!tokenFrom(proof, '#global-logout-form');
        validProtected.add(accepted ? 1 : 0);
        validSuccess.add(accepted);
        ok(accepted, 'same Forms/SQL session accesses protected Exam page');
        // Existing protected layout displays current authenticated student's
        // FullName; seed a unique fake display marker per synthetic account.
        // Check the exact VU's marker without logging text/cookies/identity.
        const identity=proof.html().find('#nav-student-profile .workspace-user-name');
        const matched=exactSyntheticBrowserIdentity(identity.size(),identity.text(),username);
        validIdentity.add(matched?1:0);
        validSuccess.add(matched);
        ok(matched,'protected browser session matches expected synthetic student');
        protectedReadyMs.add(Date.now()-readyStarted);
        validFlowMs.add(Date.now() - started);
    } else {
        deniedPostMs.add(postWallMs);
        const posted = renderedGenericDenial(result);
        deniedPost.add(posted ? 1 : 0);
        deniedSuccess.add(posted);
        ok(posted, 'wrong/unknown/throttled login renders one generic denial');
        const proof = get('/Exam', 'denied-protected-get');
        const denied = localLoginRedirect(proof);
        deniedProtected.add(denied ? 1 : 0);
        deniedSuccess.add(denied);
        ok(denied, 'denied login has no protected Exam session');
        deniedFlowMs.add(Date.now() - started);
    }
}
