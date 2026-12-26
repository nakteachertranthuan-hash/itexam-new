import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Rate, Trend } from 'k6/metrics';
import exec from 'k6/execution';
import { stagingOrigin } from './staging.mjs';
import { requireRouteScope, routeHosts } from './route-security-scope.mjs';
import { isGoogleWorkspace, waitForExamWorkspace, waitForPracticeWorkspace } from './drive-poll.mjs';

const base = stagingOrigin(__ENV.TARGET_URL, __ENV.STAGING_HOSTS);
const mode = __ENV.MODE || 'exam';
function integer(name, fallback, min, max) {
    const value = Number(__ENV[name] || fallback);
    if (!Number.isInteger(value) || value < min || value > max) throw new Error('Invalid ' + name);
    return value;
}
const vus = integer('STUDENTS', 30, 1, 150);
const examId = integer('EXAM_ID', 0, mode === 'practice' ? 0 : 1, 2147483647);
const topicId = integer('TOPIC_ID', 0, mode === 'practice' ? 1 : 0, 2147483647);
const warmup = integer('LOGIN_WINDOW_SECONDS', 60, 10, 300);
const period = integer('SAVE_EVERY_SECONDS', 5, 1, 120);
const duration = integer('WORK_SECONDS', 120, 5, 540);
if (mode === 'exam-drive' && duration <= Math.min(5, period)) {
    throw new Error('WORK_SECONDS must exceed the exam-drive autosave reserve.');
}
const prefix = __ENV.QA_PREFIX;
const password = __ENV.LOADTEST_PASSWORD;
const roomCode = __ENV.LOADTEST_ROOM_CODE || '';
// Protected positive route testing is only available inside the guarded one-student
// loopback lab. General load runs must never accept real room codes.
if (roomCode) {
    requireRouteScope(JSON.parse(open(__ENV.ROUTE_PROBE_SCOPE_FILE)), __ENV);
    if (mode !== 'exam' || vus !== 1) throw new Error('Protected route test requires one ordinary exam student.');
}
if (!['exam', 'exam-drive', 'practice'].includes(mode) ||
    !/^lt_[a-z0-9]{3,12}$/.test(prefix || '') || !password || password.length < 12) {
    throw new Error('Set a valid MODE, QA_PREFIX and dedicated staging LOADTEST_PASSWORD.');
}

const failures = new Rate('fixture_failure');
const driveReady = new Trend('drive_workspace_ready_ms', true);
export const options = {
    scenarios: { pupils: { executor: 'per-vu-iterations', vus, iterations: 1, maxDuration: (warmup + duration + 120) + 's' } },
    maxRedirects: 0,
    ...(roomCode ? { hosts: routeHosts, insecureSkipTLSVerify: false } : {}),
    systemTags: ['status', 'method', 'name', 'scenario', 'expected_response'],
    thresholds: Object.assign({ fixture_failure: ['rate==0'] }, mode === 'practice' ? {} : {
        'http_req_duration{name:save}': ['p(95)<1000'],
    }, mode === 'exam' ? { 'http_req_duration{name:submit}': ['p(95)<3000'] } : {}),
};

export function setup() {
    return { startAt: Date.now() + warmup * 1000 };
}

function readinessTimeout(remaining) {
    return Math.max(1, Math.min(30000, Math.floor(remaining))) + 'ms';
}
function get(path, name, timeout = '30s') {
    return http.get(base + path, { tags: { name }, redirects: 0, timeout });
}
function post(path, name, token, fields, ajax = true, timeout = name === 'save' ? '8s' : '30s') {
    return http.post(base + path, Object.assign({ __RequestVerificationToken: token }, fields), {
        headers: ajax ? { 'X-Requested-With': 'XMLHttpRequest' } : {},
        tags: { name },
        redirects: 0,
        timeout,
    });
}
function ok(condition, step) {
    failures.add(!condition);
    if (!check(condition, { [step]: value => value === true })) fail(step + ' failed');
}
function tokenFrom(response, selector) {
    if (response.status !== 200 || !response.body) {
        ok(false, 'antiforgery form');
    }
    const token = response.html().find(selector + ' input[name="__RequestVerificationToken"]').first().attr('value');
    ok(!!token, 'antiforgery form');
    return token;
}
function jsonFrom(response) {
    if (response.status !== 200) return null;
    try { return response.json(); } catch (_) { return null; }
}
function sleepUntil(timestamp) {
    if (Date.now() < timestamp) sleep((timestamp - Date.now()) / 1000);
}

function readPracticeWorkspace(remaining) {
    const response = get('/Practice/Workspace?topicId=' + topicId, 'practice-open', readinessTimeout(remaining));
    if (response.status !== 200 || !response.body) return { state: 'error' };
    const html = response.html();
    if (isGoogleWorkspace(html.find('#cloud-editor-iframe').attr('src'))) return { state: 'ready' };
    const practiceId = html.find('#practice-file-preparing').attr('data-practice-id');
    return { state: 'pending', practiceId };
}
function readPracticeStatus(practiceId, remaining) {
    // Only a numeric fixture ID from our own staging page; never follow external links.
    return jsonFrom(get('/Practice/FileStatus?practiceId=' + practiceId, 'practice-status', readinessTimeout(remaining)));
}
const pollClock = { now: () => Date.now(), delay: ms => sleep(ms / 1000) };

export default function (schedule) {
    const username = prefix + '_s' + String(exec.vu.idInTest).padStart(3, '0');
    const login = tokenFrom(get('/Account/Login', 'login-form'), '#login');
    const result = post('/Account/Login', 'login', login, {
        UsernameOrEmail: username,
        Password: password,
        ReturnUrl: '/Exam',
    }, false);
    ok(result.status === 302 && (result.headers.Location === '/Exam' || result.headers.Location === base + '/Exam'), 'login redirect');
    const logout = tokenFrom(get('/Exam', 'exam-index'), '#global-logout-form');
    try {
        ok(Date.now() <= schedule.startAt, 'login ready before barrier');
        sleepUntil(schedule.startAt);
        const finishAt = schedule.startAt + duration * 1000;
        if (mode === 'practice') {
            const started = Date.now();
            const opened = post('/Practice/OpenWorkspace', 'practice-start', logout, { topicId }, false, readinessTimeout(finishAt - Date.now()));
            ok(opened.status === 302 && (opened.headers.Location === '/Practice/Workspace?topicId=' + topicId ||
                opened.headers.Location === base + '/Practice/Workspace?topicId=' + topicId), 'practice start redirect');
            const state = waitForPracticeWorkspace({
                ...pollClock, deadline: finishAt, readWorkspace: readPracticeWorkspace, readStatus: readPracticeStatus,
            });
            ok(state === 'ready', 'practice workspace returned (' + state + ')');
            driveReady.add(Date.now() - started, { mode });
            return;
        }
        const startFields = roomCode ? { id: examId, accessCode: roomCode } : { id: examId };
        const opened = post('/Exam/StartExam', 'exam-start', logout, startFields, false);
        if (roomCode) {
            ok(!String(opened.body || '').includes(roomCode) && !JSON.stringify(opened.headers || {}).includes(roomCode) &&
                String(opened.headers['Referrer-Policy'] || '').toLowerCase().includes('no-referrer'), 'room code absent from start response');
        }
        ok(opened.status === 302 && (opened.headers.Location === '/Exam/TakeExam/' + examId ||
            opened.headers.Location === base + '/Exam/TakeExam/' + examId), 'exam start redirect');
        const page = get('/Exam/TakeExam/' + examId, 'exam-read');
        if (roomCode) {
            ok(!String(page.body || '').includes(roomCode) && !JSON.stringify(page.headers || {}).includes(roomCode) &&
                String(page.headers['Referrer-Policy'] || '').toLowerCase().includes('no-referrer'), 'room code absent from paper response');
        }
        const token = tokenFrom(page, '#exam-antiforgery-form');
        const attempt = page.html().find('#questions-container').attr('data-session-exam-attempt');
        ok(typeof attempt === 'string' && /^\d+$/.test(attempt), 'attempt id');
        const cards = page.html().find('.question-card[data-question-type="1"]');
        const questions = Array.from({ length: cards.size() }, (_, i) => cards.eq(i).attr('data-question-id'));
        const revisions = Object.fromEntries(questions.map((id, i) => [id, cards.eq(i).attr('data-answer-version')]));
        ok(questions.length > 0 && questions.every(id => /^\d+$/.test(revisions[id] || '')), 'single-choice fixtures and revisions');
        if (mode === 'exam-drive') {
            const questionId = page.html().find('.question-card[data-question-type="7"]').first().attr('data-question-id');
            ok(!!questionId, 'practice question in exam');
            const started = Date.now();
            let calls = 0;
            // Preserve the common submit barrier and reserve time for an acknowledged answer.
            const state = waitForExamWorkspace({
                ...pollClock,
                deadline: finishAt - Math.min(5, period) * 1000,
                read: remaining => jsonFrom(post('/Exam/OpenPractice',
                    calls++ === 0 ? 'exam-practice-open' : 'exam-practice-poll',
                    token, { attemptId: attempt, questionId }, true, readinessTimeout(remaining))),
            });
            ok(state === 'ready', 'exam practice file ready (' + state + ')');
            driveReady.add(Date.now() - started, { mode });
        }

        let nextPing = 0;
        let nextSave = Date.now();
        let i = 0;
        ok(nextSave < finishAt, 'workspace ready before submit barrier');
        while (Date.now() < finishAt) {
            if (Date.now() >= nextPing) {
                const ping = jsonFrom(post('/LoginAlerts/SessionPing', 'heartbeat', token, { examAttemptId: attempt }));
                ok(ping?.active === true, 'session active');
                nextPing = Date.now() + 60000;
            }
            if (Date.now() >= nextSave && Date.now() < finishAt) {
                const qid = questions[i % questions.length];
                const selectedId = Math.floor(i / questions.length) % 2 === 0 ? 'A' : 'B';
                const save = jsonFrom(post('/Exam/SaveAnswer', 'save', token, {
                    AttemptId: attempt,
                    QuestionId: qid,
                    ExpectedAnswerRevision: revisions[qid],
                    StudentAnswerJson: JSON.stringify({ selectedId }),
                }));
                ok(save?.IsSuccess === true && typeof save.Data === 'string' && /^\d+$/.test(save.Data)
                    && Number.isSafeInteger(Number(save.Data)) && Number(save.Data) === Number(revisions[qid]) + 1,
                    'autosave accepted');
                revisions[qid] = save.Data;
                // Fixture-only evidence for the read-only post-run SQL reconciliation.
                console.log('ITEXAM_ACK ' + JSON.stringify({ prefix, username, examId, attemptId: attempt,
                    questionId: qid, revision: save.Data, selectedId }));
                i++;
                nextSave += period * 1000;
                if (nextSave <= Date.now()) nextSave = Date.now() + period * 1000;
            }
            sleepUntil(Math.min(nextPing, nextSave, finishAt));
        }
        ok(i > 0, 'at least one autosave acknowledged');
        const submitted = jsonFrom(post('/Exam/SubmitExam', 'submit', token, { AttemptId: attempt, IsTimeoutAutoSubmit: 'false' }));
        ok(submitted?.IsSuccess === true && !!submitted.Data?.redirectUrl
            && String(submitted.Data.attemptId) === attempt, 'submit receipt');
        console.log('ITEXAM_RECEIPT ' + JSON.stringify({ prefix, username, examId, attemptId: attempt }));
    } finally {
        const loggedOut = post('/Account/Logout', 'logout', logout, {}, false);
        ok(loggedOut.status === 302, 'logout redirect');
    }
}
