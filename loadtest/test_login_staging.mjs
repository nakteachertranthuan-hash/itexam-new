import assert from 'node:assert/strict';
import { loginFixtureConfig } from './login-staging.mjs';
const good = {GITHUB_ACTIONS:'true',RUNNER_ENVIRONMENT:'github-hosted',LAB_RUNNER_ENV:'github-hosted',
    RUNNER_OS:'Windows',GITHUB_REPOSITORY:'nakteachertranthuan-hash/itexam-new',
    GITHUB_REF:'refs/heads/refactor/technical-audit-g3-login-lab',GITHUB_EVENT_NAME:'push',
    ITEXAM_G3_RUNTIME_SHA:'a'.repeat(40),ITEXAM_G3_IDS_SHA256:'b'.repeat(64),TARGET_URL:'https://itexam-load.staging.example:18443', STAGING_HOSTS:'itexam-load.staging.example',
    QA_PREFIX:'lt_lg_test30', LOGIN_MODE:'valid', LOGIN_COHORT:'alternating', STUDENTS:'30', LOADTEST_PASSWORD:'synthetic-test-only'};
assert.equal(loginFixtureConfig(good).vus,30);
assert.equal(loginFixtureConfig({...good, LOGIN_MODE:'mixed'}).vus,54);
assert.equal(loginFixtureConfig({...good, STUDENTS:'150', LOGIN_COHORT:'legacy'}).vus,150);
assert.equal(loginFixtureConfig({...good, LOGIN_COHORT:'current'}).cohort,'current');
for(const changes of [
    {GITHUB_REF:'refs/heads/master'},{GITHUB_EVENT_NAME:'workflow_dispatch'},
    {RUNNER_ENVIRONMENT:'self-hosted'},{ITEXAM_G3_RUNTIME_SHA:'bad'},{ITEXAM_G3_IDS_SHA256:'bad'},
    {TARGET_URL:'https://itexam.online',STAGING_HOSTS:'itexam.online'},
    {TARGET_URL:'https://other.example:18443',STAGING_HOSTS:'other.example'},
    {TARGET_URL:'https://127.0.0.1:18443',STAGING_HOSTS:'127.0.0.1'},
    {TARGET_URL:'https://itexam-load.staging.example:443'},
    {STAGING_HOSTS:'itexam-load.staging.example,itexam.online'},
    {QA_PREFIX:'live_accounts'},{LOGIN_MODE:'exam'},{LOGIN_MODE:'mixed',STUDENTS:'150'},{LOGIN_COHORT:'bad'},
    {LOGIN_MODE:'mixed',LOGIN_COHORT:'legacy'},
    {STUDENTS:'31'},{LOGIN_WINDOW_SECONDS:'1'},{LOADTEST_PASSWORD:''}
]) assert.throws(()=>loginFixtureConfig({...good,...changes}));
console.log('PASS exact reserved IIS target and synthetic login mode/size guards.');
