import assert from 'node:assert/strict';
import { loginFixtureConfig, exactGenericLoginDenial, provedLoopbackResponse, GENERIC_LOGIN_DENIAL, exactSyntheticBrowserIdentity, teacherSpotConfig, exactTeacherDashboardIdentity } from './login-staging.mjs';
const good = {GITHUB_ACTIONS:'true',RUNNER_ENVIRONMENT:'github-hosted',LAB_RUNNER_ENV:'github-hosted',
    RUNNER_OS:'Windows',GITHUB_REPOSITORY:'nakteachertranthuan-hash/itexam-new',
    GITHUB_REF:'refs/heads/refactor/technical-audit-g3-current-login-lab',GITHUB_EVENT_NAME:'push',
    ITEXAM_G3_RUNTIME_SHA:'a'.repeat(40),ITEXAM_G3_IDS_SHA256:'b'.repeat(64),
    K6_NO_USAGE_REPORT:'true',K6_INSECURE_SKIP_TLS_VERIFY:'false',ITEXAM_G3_HOST_PROOF:'127.0.0.1',
    ITEXAM_G3_NETWORK_PROOF:'loopback-only',ITEXAM_G3_CERT_SHA256:'c'.repeat(64),TARGET_URL:'https://itexam-load.staging.example:18443', STAGING_HOSTS:'itexam-load.staging.example',
    QA_PREFIX:'lt_lg_test30', LOGIN_MODE:'valid', LOGIN_COHORT:'current10k', STUDENTS:'30', LOADTEST_PASSWORD:'synthetic-test-only'};
assert.equal(loginFixtureConfig(good).vus,30);
assert.equal(loginFixtureConfig({...good, LOGIN_MODE:'mixed'}).vus,54);
assert.equal(loginFixtureConfig({...good, STUDENTS:'150'}).vus,150);
assert.equal(loginFixtureConfig(good).cohort,'current10k');
for(const changes of [
    {GITHUB_REF:'refs/heads/master'},{GITHUB_EVENT_NAME:'workflow_dispatch'},
    {HTTP_PROXY:'http://proxy.example'},{http_proxy:'http://proxy.example'},
    {HTTPS_PROXY:'http://proxy.example'},{https_proxy:'http://proxy.example'},
    {ALL_PROXY:'http://proxy.example'},{all_proxy:'http://proxy.example'},
    {K6_HTTP_DEBUG:'full'},{k6_http_debug:'full'},{K6_OUT:'cloud'},{K6_LOG_OUTPUT:'file=private.log'},
    {K6_SUMMARY_EXPORT:'other.json'},{K6_CONFIG:'other.json'},{K6_CLOUD_TOKEN:'synthetic'},
    {K6_INSECURE_SKIP_TLS_VERIFY:'true'},{K6_INSECURE_SKIP_TLS_VERIFY:''},{K6_NO_USAGE_REPORT:'false'},
    {ITEXAM_G3_HOST_PROOF:'192.0.2.1'},{ITEXAM_G3_NETWORK_PROOF:'unverified'},{ITEXAM_G3_CERT_SHA256:'bad'},
    {RUNNER_ENVIRONMENT:'self-hosted'},{ITEXAM_G3_RUNTIME_SHA:'bad'},{ITEXAM_G3_IDS_SHA256:'bad'},
    {TARGET_URL:'https://itexam.online',STAGING_HOSTS:'itexam.online'},
    {TARGET_URL:'https://other.example:18443',STAGING_HOSTS:'other.example'},
    {TARGET_URL:'https://127.0.0.1:18443',STAGING_HOSTS:'127.0.0.1'},
    {TARGET_URL:'https://itexam-load.staging.example:443'},
    {STAGING_HOSTS:'itexam-load.staging.example,itexam.online'},
    {QA_PREFIX:'live_accounts'},{LOGIN_MODE:'exam'},{LOGIN_MODE:'mixed',STUDENTS:'150'},{LOGIN_COHORT:'bad'},
    {LOGIN_MODE:'mixed',LOGIN_COHORT:'legacy'},{LOGIN_COHORT:'alternating'},{LOGIN_COHORT:'current'},
    {STUDENTS:'31'},{LOGIN_WINDOW_SECONDS:'1'},{LOADTEST_PASSWORD:''}
]) assert.throws(()=>loginFixtureConfig({...good,...changes}));
const generic=GENERIC_LOGIN_DENIAL;
assert.equal(exactGenericLoginDenial(1,[generic],generic),true);
assert.equal(exactGenericLoginDenial(1,['  '+generic+'  '],'\n'+generic+'\t'),true);
assert.equal(exactGenericLoginDenial(1,[generic+' account exists'],generic+' account exists'),false);
assert.equal(exactGenericLoginDenial(1,[generic,'extra account-specific message'],generic+' extra account-specific message'),false);
assert.equal(exactGenericLoginDenial(1,[generic],generic+' appended'),false);
assert.equal(exactGenericLoginDenial(2,[generic],generic),false);
assert.equal(exactGenericLoginDenial(1,[],generic),false);
assert.equal(provedLoopbackResponse({remote_ip:'127.0.0.1',remote_port:18443}),true);
assert.equal(provedLoopbackResponse({remote_ip:'192.0.2.1',remote_port:18443}),false);
assert.equal(provedLoopbackResponse({remote_ip:'127.0.0.1',remote_port:443}),false);
assert.equal(exactSyntheticBrowserIdentity(1,'QA login lt_lg_test30_s001','lt_lg_test30_s001'),true);
assert.equal(exactSyntheticBrowserIdentity(1,'QA login lt_lg_test30_s002','lt_lg_test30_s001'),false);
assert.equal(exactSyntheticBrowserIdentity(2,'QA login lt_lg_test30_s001','lt_lg_test30_s001'),false);
assert.equal(exactSyntheticBrowserIdentity(1,'QA login real_user','real_user'),false);
const teacher={...good,LOGIN_MODE:'teacher-spot',LOGIN_COHORT:'current10k',STUDENTS:'1'};
assert.equal(teacherSpotConfig(teacher).username,'lt_lg_test30_t');
assert.throws(()=>teacherSpotConfig({...teacher,STUDENTS:'30'}));
assert.throws(()=>teacherSpotConfig({...teacher,LOGIN_MODE:'valid'}));
assert.throws(()=>teacherSpotConfig({...teacher,HTTPS_PROXY:'http://proxy.example'}));
assert.equal(exactTeacherDashboardIdentity(1,'QA teacher lt_lg_test30_t','lt_lg_test30_t',['QA-T-lt_lg_test30'],'QA-T-lt_lg_test30'),true);
assert.equal(exactTeacherDashboardIdentity(1,'QA teacher lt_lg_test30_t','lt_lg_test30_t',['QA-T-lt_lg_test30','QA-X-lt_lg_test30'],'QA-T-lt_lg_test30'),false);
assert.equal(exactTeacherDashboardIdentity(1,'QA teacher lt_lg_other_t','lt_lg_test30_t',['QA-T-lt_lg_test30'],'QA-T-lt_lg_test30'),false);
console.log('PASS exact private target/environment/TLS peer, cohort, strict generic denial and student/teacher identity/scope guards.');
