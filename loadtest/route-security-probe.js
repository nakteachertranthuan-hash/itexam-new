// Mutation-denial phase only. The wrapper reconciles an exact SQL domain digest
// before and after this process, then runs the valid one-student exam workflow.
import http from 'k6/http';
import { check, fail } from 'k6';
import { Rate } from 'k6/metrics';
import { requireRouteScope, routeOrigin, routeHosts } from './route-security-scope.mjs';

const scope = requireRouteScope(JSON.parse(open(__ENV.ROUTE_PROBE_SCOPE_FILE)), __ENV);
const room = __ENV.LOADTEST_ROOM_CODE; // synthetic, never interpolated into URL/log.
const dummy = 'legacy_route_probe_dummy'; // intentionally nonsecret legacy query marker.
const failure = new Rate('route_probe_failure');
export const options = {
    scenarios: { route_probe: { executor: 'shared-iterations', vus: 1, iterations: 1, maxDuration: '3m' } },
    hosts: routeHosts, maxRedirects: 0, insecureSkipTLSVerify: false,
    systemTags: ['status', 'method', 'name', 'expected_response'],
    thresholds: { route_probe_failure: ['rate==0'] }
};
const ajax = { 'X-Requested-With': 'XMLHttpRequest', Accept: 'application/json' };
const crossSite = { ...ajax, Origin: 'https://cross-site.invalid', Referer: 'https://cross-site.invalid/' };
function request(method, path, label, body = null, headers = {}, expected = [200, 302]) {
    return http.request(method, routeOrigin + path, body, {
        headers, tags: { name: label }, redirects: 0, timeout: '15s',
        responseCallback: http.expectedStatuses(...expected)
    });
}
function ok(condition, label) {
    failure.add(!condition);
    if (!check(condition, { [label]: value => value === true })) fail('route probe failed: ' + label);
}
function clean(response) {
    return !String(response.body || '').includes(room) && !JSON.stringify(response.headers || {}).includes(room);
}
function redirectTo(response, ...paths) {
    return response.status === 302 && paths.some(path =>
        response.headers.Location === path || response.headers.Location === routeOrigin + path);
}
function token(response, selector) {
    ok(response.status === 200 && !!response.body, 'token page returned');
    const value = response.html().find(selector + ' input[name="__RequestVerificationToken"]').first().attr('value');
    ok(!!value, 'token form found');
    return value;
}
function header(response, name) {
    const key = Object.keys(response.headers || {}).find(k => k.toLowerCase() === name.toLowerCase());
    return key ? response.headers[key] : '';
}
function noReferrer(response) {
    return String(header(response, 'Referrer-Policy')).toLowerCase().includes('no-referrer');
}
function wrongVerb(path, label) {
    for (const method of ['GET', 'HEAD']) {
        const response = request(method, path, label + '-' + method, null, ajax, [405]);
        ok(response.status === 405 && header(response, 'Allow') === 'POST' && clean(response), label + ' ' + method + ' -> 405');
    }
}
function invalidForm(path, label, fields) {
    for (const verification of [null, 'intentionally-invalid-token']) {
        const body = verification === null ? fields : { ...fields, __RequestVerificationToken: verification };
        const response = request('POST', path, label, body, crossSite, [400]);
        ok(response.status === 400 && header(response, 'X-ITexam-Expired-Form') === '1' && clean(response),
            label + ' invalid/no token -> 400');
    }
}
export default function () {
    const start = '/Exam/StartExam';
    const read = '/Exam/TakeExam/' + scope.examId;
    const legacyTeacher = request('GET', '/TeacherExam/FilterExams?Keyword=' + dummy, 'unauth-teacher-query');
    ok(legacyTeacher.status === 302 && String(legacyTeacher.headers.Location || '').includes('/Account/Login') &&
        !String(legacyTeacher.headers.Location || '').includes(dummy) && noReferrer(legacyTeacher), 'unauth teacher search drops legacy query');
    const denied = request('POST', start, 'unauth-command', { id: scope.examId, accessCode: room }, ajax, [401]);
    ok(denied.status === 401 && clean(denied), 'unauthenticated AJAX command -> true 401');

    const signIn = token(request('GET', '/Account/Login', 'login-page'), '#login');
    const signed = request('POST', '/Account/Login', 'login', {
        UsernameOrEmail: scope.prefix + '_s001', Password: __ENV.LOADTEST_PASSWORD,
        ReturnUrl: '/Exam', __RequestVerificationToken: signIn
    });
    ok(redirectTo(signed, '/Exam'), 'synthetic student login');
    const session = token(request('GET', '/Exam', 'catalog'), '#global-logout-form');

    try {
        wrongVerb(start + '?id=' + scope.examId, 'exam-start');
        const fresh = request('GET', read, 'exam-read-no-attempt');
        ok(redirectTo(fresh, '/Exam', '/Exam/Index') && noReferrer(fresh) && clean(fresh), 'GET paper does not start attempt');
        const legacy = request('GET', read + '?accessCode=' + dummy, 'legacy-code-redirect');
        ok(redirectTo(legacy, read) && noReferrer(legacy) && clean(legacy) &&
            !String(legacy.headers.Location || '').includes(dummy), 'legacy GET query redirected cleanly without referrer');

        invalidForm(start, 'exam-start-csrf', { id: scope.examId, accessCode: room });
        const queryRejected = request('POST', start + '?accessCode=' + dummy, 'room-query-rejected',
            { id: scope.examId, accessCode: room, __RequestVerificationToken: session });
        ok(redirectTo(queryRejected, '/Exam', '/Exam/Index') && noReferrer(queryRejected) && clean(queryRejected),
            'valid token cannot authorize a query code');
        const after = request('GET', read, 'exam-read-after-denials');
        ok(redirectTo(after, '/Exam', '/Exam/Index') && clean(after), 'denied routes did not open paper');

        const practice = '/Practice/OpenWorkspace';
        const workspace = '/Practice/Workspace?topicId=' + scope.topicId;
        wrongVerb(practice + '?topicId=' + scope.topicId, 'workspace-open');
        ok(redirectTo(request('GET', workspace, 'workspace-read'), '/Practice', '/Practice/Index'),
            'GET workspace does not start a practice');
        invalidForm(practice, 'workspace-open-csrf', { topicId: scope.topicId });
        ok(redirectTo(request('GET', workspace, 'workspace-read-after'), '/Practice', '/Practice/Index'),
            'denied routes did not open workspace');

        // A student is never eligible for teacher-only Drive viewer grants or code searches.
        for (const path of ['/Exam/OpenOriginalPractice', '/TeacherExam/FilterExams']) {
            const response = request('POST', path, 'teacher-role-denial',
                { attemptId: 0, questionId: 0, __RequestVerificationToken: session }, ajax, [403]);
            ok(response.status === 403 && clean(response), 'student denied teacher command');
        }

        if (scope.lessonId > 0) {
            const lessonStart = '/Lesson/StudyStart';
            wrongVerb(lessonStart + '?id=' + scope.lessonId, 'lesson-start');
            const study = request('GET', '/Lesson/Study/' + scope.lessonId, 'lesson-read');
            ok(study.status === 200 && clean(study), 'lesson GET read');
            invalidForm(lessonStart, 'lesson-start-csrf', { id: scope.lessonId });
        }
    } finally {
        const loggedOut = request('POST', '/Account/Logout', 'logout', { __RequestVerificationToken: session });
        ok(loggedOut.status === 302 && clean(loggedOut), 'synthetic session logout');
    }

    // Separate synthetic teacher's safe read/search and wrong-verb/CSRF defenses.
    // The authorized search response intentionally contains the synthetic room code;
    // it is inspected only in memory, never written to console/log evidence.
    const teacherLogin = token(request('GET', '/Account/Login', 'teacher-login-page'), '#login');
    const teacherSigned = request('POST', '/Account/Login', 'teacher-login', {
        UsernameOrEmail: scope.prefix + '_creator', Password: __ENV.LOADTEST_PASSWORD,
        ReturnUrl: '/TeacherExam', __RequestVerificationToken: teacherLogin
    });
    ok(redirectTo(teacherSigned, '/TeacherExam'), 'synthetic teacher login');
    const teacherToken = token(request('GET', '/TeacherExam', 'teacher-catalog'), '#teacher-antiforgery-form');
    try {
        wrongVerb('/TeacherExam/FilterExams?Keyword=' + dummy, 'teacher-search');
        wrongVerb('/Exam/OpenOriginalPractice?attemptId=0&questionId=0', 'teacher-grant');
        invalidForm('/TeacherExam/FilterExams', 'teacher-search-csrf', { Keyword: room });
        invalidForm('/Exam/OpenOriginalPractice', 'teacher-grant-csrf', { attemptId: 0, questionId: 0 });
        const deniedQuery = request('POST', '/TeacherExam/FilterExams?Keyword=' + dummy, 'teacher-query-rejected',
            { Keyword: room, __RequestVerificationToken: teacherToken }, ajax, [400]);
        ok(deniedQuery.status === 400 && clean(deniedQuery) && noReferrer(deniedQuery), 'teacher query filter rejected');
        const search = request('POST', '/TeacherExam/FilterExams', 'teacher-form-search',
            { Keyword: room, Grade: '6', IsPublished: 'true', __RequestVerificationToken: teacherToken }, ajax);
        let data = null;
        try { data = search.json(); } catch (_) {}
        ok(search.status === 200 && !!data && data.IsSuccess === true && Array.isArray(data.Data) &&
            data.Data.some(row => row.Id === scope.examId && row.AccessCode === room) &&
            !JSON.stringify(search.headers || {}).includes(room) && noReferrer(search),
            'teacher form-only code search authorized and no query/referrer disclosure');
    } finally {
        ok(request('POST', '/Account/Logout', 'teacher-logout', { __RequestVerificationToken: teacherToken }).status === 302,
            'synthetic teacher logout');
    }
}
