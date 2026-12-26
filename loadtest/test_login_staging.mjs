import assert from 'node:assert/strict';
import { loginFixtureConfig } from './login-staging.mjs';
const good = {TARGET_URL:'https://itexam-load.staging.example:18443', STAGING_HOSTS:'itexam-load.staging.example',
    QA_PREFIX:'lt_lg_test30', LOGIN_MODE:'valid', STUDENTS:'30', LOADTEST_PASSWORD:'synthetic-test-only'};
assert.equal(loginFixtureConfig(good).vus,30);
assert.equal(loginFixtureConfig({...good, LOGIN_MODE:'mixed'}).vus,54);
assert.equal(loginFixtureConfig({...good, STUDENTS:'150'}).vus,150);
for(const changes of [
    {TARGET_URL:'https://itexam.online',STAGING_HOSTS:'itexam.online'},
    {TARGET_URL:'https://other.example:18443',STAGING_HOSTS:'other.example'},
    {TARGET_URL:'https://127.0.0.1:18443',STAGING_HOSTS:'127.0.0.1'},
    {TARGET_URL:'https://itexam-load.staging.example:443'},
    {STAGING_HOSTS:'itexam-load.staging.example,itexam.online'},
    {QA_PREFIX:'live_accounts'},{LOGIN_MODE:'exam'},{LOGIN_MODE:'mixed',STUDENTS:'150'},
    {STUDENTS:'31'},{LOGIN_WINDOW_SECONDS:'1'},{LOADTEST_PASSWORD:''}
]) assert.throws(()=>loginFixtureConfig({...good,...changes}));
console.log('PASS exact reserved IIS target and synthetic login mode/size guards.');
