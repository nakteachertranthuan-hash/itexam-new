import assert from 'node:assert/strict';
import { requireRouteScope, routeOrigin, routeHosts } from './route-security-scope.mjs';
const now = Date.parse('2026-12-26T08:00:00Z');
const scope = {
    version:1, origin:routeOrigin, webBinding:'127.0.0.1:18443:itexam-load.staging.example',
    sqlAddress:'127.0.0.1', sqlCatalog:'ITExam_LoadTest_CI', marker:'isolated-staging', networkIsolation:true,
    harnessSha:'a'.repeat(40), runtimeSourceSha:'b'.repeat(40), manifestSha256:'c'.repeat(64), dllSha256:'d'.repeat(64),
    prefix:'lt_qa123', examId:10, topicId:20, lessonId:0, expiresAtUtc:new Date(now+300000).toISOString()
};
const env = {
    GITHUB_ACTIONS:'true', RUNNER_ENVIRONMENT:'github-hosted', LAB_RUNNER_ENV:'github-hosted',
    TARGET_URL:routeOrigin, GITHUB_SHA:scope.harnessSha, ROUTE_PROBE_RUNTIME_SHA:scope.runtimeSourceSha,
    ROUTE_PROBE_MANIFEST_SHA256:scope.manifestSha256, ROUTE_PROBE_DLL_SHA256:scope.dllSha256,
    QA_PREFIX:scope.prefix, EXAM_ID:'10', TOPIC_ID:'20', STUDENTS:'1',
    LOADTEST_ROOM_CODE:'qa_route_'+'1'.repeat(32), LOADTEST_PASSWORD:'test-only-fixture-password'
};
assert.deepEqual(requireRouteScope(scope,env,now),scope);
assert.deepEqual(routeHosts,{ 'itexam-load.staging.example':'127.0.0.1' });
for (const [key,value] of Object.entries({ origin:'https://itexam.online', marker:'prod', sqlCatalog:'other',
    sqlAddress:'10.0.0.1', networkIsolation:false, runtimeSourceSha:'d'.repeat(40), manifestSha256:'a'.repeat(64),
    expiresAtUtc:new Date(now).toISOString(), examId:0, prefix:'real', lessonId:-1 })) {
    assert.throws(()=>requireRouteScope({...scope,[key]:value},env,now),/refused/,key);
}
for (const [key,value] of Object.entries({ GITHUB_ACTIONS:'false', RUNNER_ENVIRONMENT:'self-hosted',
    TARGET_URL:'https://apps.itexam.online', ROUTE_PROBE_RUNTIME_SHA:'e'.repeat(40), EXAM_ID:'11',
    STUDENTS:'30', LOADTEST_ROOM_CODE:'real-code', QA_PREFIX:'lt_other' })) {
    assert.throws(()=>requireRouteScope(scope,{...env,[key]:value},now),/refused/,key);
}
console.log('PASS isolated route scope guard');
