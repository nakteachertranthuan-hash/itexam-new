import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Rate } from 'k6/metrics';
import exec from 'k6/execution';
import { stagingOrigin } from './staging.mjs';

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
const prefix = __ENV.QA_PREFIX;
const password = __ENV.LOADTEST_PASSWORD;
if (!['exam', 'exam-drive', 'practice'].includes(mode) ||
    !/^lt_[a-z0-9]{3,12}$/.test(prefix || '') || !password || password.length < 12) {
    throw new Error('Set a valid MODE, QA_PREFIX and dedicated staging LOADTEST_PASSWORD.');
}

const failures = new Rate('fixture_failure');
export const options = {
    scenarios: { pupils: { executor: 'per-vu-iterations', vus, iterations: 1, maxDuration: (warmup + duration + 120) + 's' } },
    maxRedirects: 0,
    systemTags: ['status', 'method', 'name', 'scenario', 'expected_response'],
    thresholds: Object.assign({ fixture_failure: ['rate==0'] }, mode === 'practice' ? {} : {
        'http_req_duration{name:save}': ['p(95)<1000'],
    }, mode === 'exam' ? { 'http_req_duration{name:submit}': ['p(95)<3000'] } : {}),
};

export function setup() {
    return { startAt: Date.now() + warmup * 1000 };
}

function get(path, name) {
    return http.get(base + path, { tags: { name }, redirects: 0, timeout: '30s' });
}
function post(path, name, token, fields, ajax = true) {
    return http.post(base + path, Object.assign({ __RequestVerificationToken: token }, fields), {
        headers: ajax ? { 'X-Requested-With': 'XMLHttpRequest' } : {},
        tags: { name },
        redirects: 0,
        timeout: name === 'save' ? '8s' : '30s',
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

export default function (schedule) {
    const login = tokenFrom(get('/Account/Login', 'login-form'), '#login');
    const result = post('/Account/Login', 'login', login, {
        UsernameOrEmail: prefix + '_s' + String(exec.vu.idInTest).padStart(3, '0'),
        Password: password,
        ReturnUrl: '/Exam',
    }, false);
    ok(result.status === 302 && (result.headers.Location === '/Exam' || result.headers.Location === base + '/Exam'), 'login redirect');
    const logout = tokenFrom(get('/Exam', 'exam-index'), '#global-logout-form');
    try {
        ok(Date.now() <= schedule.startAt, 'login ready before barrier');
        sleepUntil(schedule.startAt);
        if (mode === 'practice') {
            const practice = get('/Practice/Workspace?topicId=' + topicId, 'practice-open');
            ok(practice.status === 200 && /^https:\/\/docs\.google\.com\//.test(
                practice.html().find('#cloud-editor-iframe').attr('src') || ''),
                'practice workspace returned');
            return;
        }
        const page = get('/Exam/TakeExam/' + examId, 'exam-start');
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
            const workspace = jsonFrom(post('/Exam/OpenPractice', 'exam-practice-open', token, { attemptId: attempt, questionId }));
            ok(workspace?.IsSuccess === true && !!workspace.Data?.WorkspaceUrl, 'practice file ready');
        }

        const finishAt = schedule.startAt + duration * 1000;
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
                const save = jsonFrom(post('/Exam/SaveAnswer', 'save', token, {
                    AttemptId: attempt,
                    QuestionId: qid,
                    ExpectedAnswerRevision: revisions[qid],
                    StudentAnswerJson: JSON.stringify({ selectedId: Math.floor(i / questions.length) % 2 === 0 ? 'A' : 'B' }),
                }));
                ok(save?.IsSuccess === true && typeof save.Data === 'string' && /^\d+$/.test(save.Data), 'autosave accepted');
                revisions[qid] = save.Data;
                i++;
                nextSave += period * 1000;
                if (nextSave <= Date.now()) nextSave = Date.now() + period * 1000;
            }
            sleepUntil(Math.min(nextPing, nextSave, finishAt));
        }
        const submitted = jsonFrom(post('/Exam/SubmitExam', 'submit', token, { AttemptId: attempt, IsTimeoutAutoSubmit: 'false' }));
        ok(submitted?.IsSuccess === true && !!submitted.Data?.redirectUrl, 'submit receipt');
    } finally {
        const loggedOut = post('/Account/Logout', 'logout', logout, {}, false);
        ok(loggedOut.status === 302, 'logout redirect');
    }
}
