import { stagingOrigin } from './staging.mjs';

export const LOGIN_HOST='itexam-load.staging.example';
export const LOGIN_IP='127.0.0.1';
export const LOGIN_PORT=18443;
export const GENERIC_LOGIN_DENIAL='Đăng nhập chưa thành công. Hãy kiểm tra thông tin hoặc thử lại sau vài phút.';

const EXPECTED = Object.freeze({
    GITHUB_ACTIONS: 'true', RUNNER_ENVIRONMENT: 'github-hosted', LAB_RUNNER_ENV: 'github-hosted',
    RUNNER_OS: 'Windows', GITHUB_REPOSITORY: 'nakteachertranthuan-hash/itexam-new',
    GITHUB_REF: 'refs/heads/refactor/technical-audit-g3-current-login-lab', GITHUB_EVENT_NAME: 'push',
});

function exactPrivateLoginLab(env) {
    // Exact minimal options only. Prevent external proxies, debug/body logging,
    // cloud/metrics output, config or other K6_* environment overrides (any case).
    // The separately reviewed runner must also enforce exact CLI arguments and
    // positively prove the loopback/FW/local cert before passing these markers.
    const allowedK6={K6_NO_USAGE_REPORT:'true',K6_INSECURE_SKIP_TLS_VERIFY:'false'};
    for(const [key,value] of Object.entries(env)) {
        const folded=key.toUpperCase();
        if(['HTTP_PROXY','HTTPS_PROXY','ALL_PROXY'].includes(folded) && String(value).trim()!=='')
            throw new Error('Proxy environment refused for the private login lab.');
        if(folded.startsWith('K6_') && String(value).trim()!=='' &&
            (!Object.prototype.hasOwnProperty.call(allowedK6,key) || value!==allowedK6[key]))
            throw new Error('Unapproved k6 environment option refused.');
    }
    if(!Object.entries(allowedK6).every(([key,value])=>env[key]===value) ||
        env.ITEXAM_G3_HOST_PROOF!==LOGIN_IP || env.ITEXAM_G3_NETWORK_PROOF!=='loopback-only' ||
        !/^[0-9a-f]{64}$/.test(env.ITEXAM_G3_CERT_SHA256 || ''))
        throw new Error('Verified loopback, firewall and local certificate markers required.');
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
    return base;
}

export function loginFixtureConfig(env) {
    const base=exactPrivateLoginLab(env);
    const prefix = String(env.QA_PREFIX || '');
    const mode = String(env.LOGIN_MODE || '');
    const cohort = String(env.LOGIN_COHORT || '');
    const students = Number(env.STUDENTS);
    const barrier = Number(env.LOGIN_WINDOW_SECONDS || 30);
    const password = env.LOADTEST_PASSWORD;
    if (!/^lt_lg_[a-z0-9]{3,12}$/.test(prefix) || !['valid', 'mixed'].includes(mode) ||
        cohort!=='current10k' ||
        ![30, 100, 150].includes(students) || (mode === 'mixed' && students !== 30) ||
        !Number.isInteger(barrier) || barrier < 15 || barrier > 90 ||
        typeof password !== 'string' || password.length < 12 || password.length > 128) {
        throw new Error('Invalid dedicated synthetic login lab configuration.');
    }
    return Object.freeze({base, prefix, mode, cohort, students, barrier, password,
        host:LOGIN_HOST,remoteIp:LOGIN_IP,remotePort:LOGIN_PORT,
        vus: students + (mode === 'mixed' ? 24 : 0)});
}


// Pure strict validation-summary matching (no substring or extra messages).
function normalized(value) { return typeof value==='string'?value.replace(/\s+/g,' ').trim():''; }
export function exactGenericLoginDenial(summaryCount,itemTexts,totalText) {
    return summaryCount===1 && Array.isArray(itemTexts) && itemTexts.length===1 &&
        normalized(itemTexts[0])===GENERIC_LOGIN_DENIAL && normalized(totalText)===GENERIC_LOGIN_DENIAL;
}

export function provedLoopbackResponse(response) {
    return !!response && response.remote_ip===LOGIN_IP && response.remote_port===LOGIN_PORT;
}


export function exactSyntheticBrowserIdentity(count,text,username) {
    return count===1 && /^lt_lg_[a-z0-9]{3,12}_s[0-9]{3}$/.test(username || '') &&
        normalized(text)==='QA login '+username;
}


export function teacherSpotConfig(env) {
    const base=exactPrivateLoginLab(env);
    const prefix=String(env.QA_PREFIX||'');
    const password=env.LOADTEST_PASSWORD;
    if(!/^lt_lg_[a-z0-9]{3,12}$/.test(prefix) || env.LOGIN_MODE!=='teacher-spot' ||
        env.LOGIN_COHORT!=='current10k' || String(env.STUDENTS)!=='1' ||
        typeof password!=='string' || password.length<12 || password.length>128)
        throw new Error('Invalid separate synthetic teacher spot-check configuration.');
    return Object.freeze({base,prefix,password,username:prefix+'_t',
        expectedName:'QA teacher '+prefix+'_t',expectedClass:'QA-T-'+prefix,
        host:LOGIN_HOST,remoteIp:LOGIN_IP,remotePort:LOGIN_PORT});
}

export function exactTeacherDashboardIdentity(count,name,username,assignedClasses,expectedClass) {
    return count===1 && /^lt_lg_[a-z0-9]{3,12}_t$/.test(username||'') &&
        normalized(name)==='QA teacher '+username && Array.isArray(assignedClasses) &&
        assignedClasses.length===1 && assignedClasses[0]===expectedClass;
}
