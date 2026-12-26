// Only the isolated GitHub-hosted full IIS lab may produce this short-lived scope.
// PowerShell independently verifies the runtime manifest, live site binding, firewall,
// exact SQL server/catalog/source marker and fixture before writing the scope.
export const routeOrigin = 'https://itexam-load.staging.example:18443';
export const routeHosts = { 'itexam-load.staging.example': '127.0.0.1' };

export function requireRouteScope(scope, env, now = Date.now()) {
    const isSha = value => typeof value === 'string' && /^[0-9a-f]{40}$/.test(value);
    const isDigest = value => typeof value === 'string' && /^[0-9a-f]{64}$/.test(value);
    const positive = value => Number.isInteger(value) && value > 0 && value <= 2147483647;
    const expiry = Date.parse(scope?.expiresAtUtc);
    if (!scope || scope.version !== 1 || env.GITHUB_ACTIONS !== 'true' ||
        env.RUNNER_ENVIRONMENT !== 'github-hosted' || env.LAB_RUNNER_ENV !== 'github-hosted' ||
        scope.origin !== routeOrigin || env.TARGET_URL !== routeOrigin ||
        scope.webBinding !== '127.0.0.1:18443:itexam-load.staging.example' ||
        scope.sqlAddress !== '127.0.0.1' || scope.sqlCatalog !== 'ITExam_LoadTest_CI' ||
        scope.marker !== 'isolated-staging' || scope.networkIsolation !== true ||
        !isSha(scope.harnessSha) || scope.harnessSha !== env.GITHUB_SHA ||
        !isSha(scope.runtimeSourceSha) || scope.runtimeSourceSha !== env.ROUTE_PROBE_RUNTIME_SHA ||
        !isDigest(scope.manifestSha256) || scope.manifestSha256 !== env.ROUTE_PROBE_MANIFEST_SHA256 ||
        !isDigest(scope.dllSha256) || scope.dllSha256 !== env.ROUTE_PROBE_DLL_SHA256 ||
        !/^lt_[a-z0-9]{3,12}$/.test(scope.prefix || '') || scope.prefix !== env.QA_PREFIX ||
        !positive(scope.examId) || String(scope.examId) !== env.EXAM_ID ||
        !positive(scope.topicId) || String(scope.topicId) !== env.TOPIC_ID ||
        !(scope.lessonId === 0 || positive(scope.lessonId)) ||
        !Number.isFinite(expiry) || expiry <= now || expiry - now > 15 * 60 * 1000 ||
        !/^qa_route_[0-9a-f]{32}$/.test(env.LOADTEST_ROOM_CODE || '') ||
        !env.LOADTEST_PASSWORD || env.LOADTEST_PASSWORD.length < 12 ||
        env.STUDENTS !== '1') {
        throw new Error('Route probe refused: isolated runtime/SQL/fixture scope missing, expired or mismatched.');
    }
    return scope;
}
