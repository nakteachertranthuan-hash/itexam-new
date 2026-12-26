import { stagingOrigin } from './staging.mjs';

const EXPECTED = Object.freeze({
    GITHUB_ACTIONS: 'true', RUNNER_ENVIRONMENT: 'github-hosted', LAB_RUNNER_ENV: 'github-hosted',
    RUNNER_OS: 'Windows', GITHUB_REPOSITORY: 'nakteachertranthuan-hash/itexam-new',
    GITHUB_REF: 'refs/heads/refactor/technical-audit-g3-login-lab', GITHUB_EVENT_NAME: 'push',
});

export function loginFixtureConfig(env) {
    if (!Object.entries(EXPECTED).every(([key,value]) => env[key] === value) ||
        !/^[0-9a-f]{40}$/.test(env.ITEXAM_G3_RUNTIME_SHA || '') ||
        !/^[0-9a-f]{64}$/.test(env.ITEXAM_G3_IDS_SHA256 || '')) {
        throw new Error('Login workload requires the exact GitHub-hosted approved lab ref and runtime/migration pins.');
    }
    const base = stagingOrigin(env.TARGET_URL, env.STAGING_HOSTS);
    if (base !== 'https://itexam-load.staging.example:18443' ||
        String(env.STAGING_HOSTS || '').trim().toLowerCase() !== 'itexam-load.staging.example') {
        throw new Error('Login lab requires the exact reserved loopback IIS alias.');
    }
    const prefix = String(env.QA_PREFIX || '');
    const mode = String(env.LOGIN_MODE || '');
    const cohort = String(env.LOGIN_COHORT || '');
    const students = Number(env.STUDENTS);
    const barrier = Number(env.LOGIN_WINDOW_SECONDS || 30);
    const password = env.LOADTEST_PASSWORD;
    if (!/^lt_lg_[a-z0-9]{3,12}$/.test(prefix) || !['valid', 'mixed'].includes(mode) ||
        !['alternating','current','legacy'].includes(cohort) ||
        ![30, 100, 150].includes(students) || (mode === 'mixed' && (students !== 30 || cohort !== 'alternating')) ||
        !Number.isInteger(barrier) || barrier < 15 || barrier > 90 ||
        typeof password !== 'string' || password.length < 12 || password.length > 128) {
        throw new Error('Invalid dedicated synthetic login lab configuration.');
    }
    return Object.freeze({base, prefix, mode, cohort, students, barrier, password,
        vus: students + (mode === 'mixed' ? 24 : 0)});
}
