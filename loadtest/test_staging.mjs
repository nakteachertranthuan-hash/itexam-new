import assert from 'node:assert/strict';
import { stagingOrigin } from './staging.mjs';

assert.equal(stagingOrigin('https://ITExam.staging.example:8443/', 'other.example, itexam.staging.example'),
    'https://itexam.staging.example:8443');
for (const target of [
    'https://apps.itexam.online', 'https://APPS.ITEXAM.ONLINE:443', 'https://apps.itexam.online.',
    'https://itexam.online', 'https://www.itexam.online', 'https://www.apps.itexam.online',
    'https://103.28.36.192', 'https://external.example', 'http://staging.example',
    'https://staging.example@external.example', 'https://staging.example:65536',
    'https://staging.example/path', 'https://staging.example?query', 'https://staging.example#fragment',
]) assert.throws(() => stagingOrigin(target, 'staging.example, apps.itexam.online, apps.itexam.online., itexam.online, www.itexam.online, www.apps.itexam.online, 103.28.36.192'));
assert.throws(() => stagingOrigin('https://staging.example', ''));
assert.equal(stagingOrigin('https://qa.itexam.online', 'qa.itexam.online'), 'https://qa.itexam.online');
console.log('PASS: only explicit HTTPS staging DNS origins are allowed; production stays blocked.');
