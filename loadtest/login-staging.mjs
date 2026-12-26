import { stagingOrigin } from './staging.mjs';

export function loginFixtureConfig(env) {
    const base = stagingOrigin(env.TARGET_URL, env.STAGING_HOSTS);
    if (base !== 'https://itexam-load.staging.example:18443' ||
        String(env.STAGING_HOSTS || '').trim().toLowerCase() !== 'itexam-load.staging.example') {
        throw new Error('Login lab requires the exact reserved loopback IIS alias.');
    }
    const prefix = String(env.QA_PREFIX || '');
    const mode = String(env.LOGIN_MODE || '');
    const students = Number(env.STUDENTS);
    const barrier = Number(env.LOGIN_WINDOW_SECONDS || 30);
    const password = env.LOADTEST_PASSWORD;
    if (!/^lt_lg_[a-z0-9]{3,12}$/.test(prefix) || !['valid', 'mixed'].includes(mode) ||
        ![30, 100, 150].includes(students) || (mode === 'mixed' && students !== 30) ||
        !Number.isInteger(barrier) || barrier < 15 || barrier > 90 ||
        typeof password !== 'string' || password.length < 12 || password.length > 128) {
        throw new Error('Invalid dedicated synthetic login lab configuration.');
    }
    return Object.freeze({base, prefix, mode, students, barrier, password,
        vus: students + (mode === 'mixed' ? 24 : 0)});
}
