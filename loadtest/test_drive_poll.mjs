import assert from 'node:assert/strict';
import { examWorkspaceState, practiceFileState, waitForExamWorkspace, waitForPracticeWorkspace } from './drive-poll.mjs';

const ready = { IsSuccess: true, Data: { WorkspaceUrl: 'https://docs.google.com/document/d/qa/edit' } };
const pending = { IsSuccess: true, Data: { Preparing: true } };
const failed = { IsSuccess: false };
const fileReady = { IsSuccess: true, Data: true };
const filePending = { IsSuccess: true, Data: false };
function clock() {
    let t = 0;
    return { now: () => t, delay: ms => { assert(ms >= 0); t += ms; } };
}

assert.equal(examWorkspaceState(ready), 'ready');
assert.equal(examWorkspaceState(pending), 'pending');
assert.equal(examWorkspaceState(failed), 'error');
assert.equal(examWorkspaceState(null), 'error');
assert.equal(examWorkspaceState({ IsSuccess: true, Data: { WorkspaceUrl: 'https://evil.example/' } }), 'error');
assert.equal(practiceFileState(fileReady), 'ready');
assert.equal(practiceFileState(filePending), 'pending');
assert.equal(practiceFileState(failed), 'error');
assert.equal(practiceFileState({ IsSuccess: true, Data: null }), 'error');

let c = clock(), reads = 0;
assert.equal(waitForExamWorkspace({ ...c, deadline: 10000, read: () => [pending, pending, ready][reads++] }), 'ready');
assert.equal(reads, 3);
assert.equal(c.now(), 6000);

c = clock(); reads = 0;
assert.equal(waitForExamWorkspace({ ...c, deadline: 5000, read: () => { reads++; return pending; } }), 'timeout');
assert.equal(reads, 2);
assert.equal(c.now(), 5000);
c = clock(); reads = 0;
assert.equal(waitForExamWorkspace({ ...c, deadline: 10000, read: () => { reads++; return failed; } }), 'error');
assert.equal(reads, 1);
c = clock(); reads = 0;
assert.equal(waitForExamWorkspace({ ...c, deadline: 20000, maxChecks: 2, read: () => { reads++; return pending; } }), 'timeout');
assert.equal(reads, 2);
c = clock();
assert.equal(waitForExamWorkspace({ ...c, deadline: 5000, read: remaining => { c.delay(remaining); return ready; } }), 'timeout');

const preparing = { state: 'pending', practiceId: '42' };
const terminalReady = { state: 'ready' };
c = clock(); const events = []; let pageReads = 0, statusReads = 0;
assert.equal(waitForPracticeWorkspace({
    ...c, deadline: 20000,
    readWorkspace: () => { events.push('workspace'); return [preparing, preparing, terminalReady][pageReads++]; },
    readStatus: id => { assert.equal(id, '42'); events.push('status'); return [filePending, fileReady, fileReady][statusReads++]; },
}), 'ready');
assert.deepEqual(events, ['workspace', 'status', 'status', 'workspace', 'status', 'workspace']);
assert.equal(c.now(), 7000);

c = clock(); pageReads = 0; statusReads = 0;
assert.equal(waitForPracticeWorkspace({ ...c, deadline: 4000, readWorkspace: () => { pageReads++; return preparing; },
    readStatus: () => { statusReads++; return filePending; } }), 'timeout');
assert.equal(pageReads, 1); assert.equal(statusReads, 1);
c = clock(); pageReads = 0; statusReads = 0;
assert.equal(waitForPracticeWorkspace({ ...c, deadline: 10000, readWorkspace: () => { pageReads++; return preparing; },
    readStatus: () => { statusReads++; return failed; } }), 'error');
assert.equal(pageReads, 1); assert.equal(statusReads, 1);
c = clock();
assert.equal(waitForPracticeWorkspace({ ...c, deadline: 10000, readWorkspace: () => ({ state: 'pending', practiceId: 'https://evil.example/' }),
    readStatus: () => { throw Error('must not poll'); } }), 'error');
c = clock(); pageReads = 0;
assert.equal(waitForPracticeWorkspace({ ...c, deadline: 10000, readWorkspace: () => [preparing, { ...preparing, practiceId: '43' }][pageReads++],
    readStatus: () => fileReady }), 'error');
console.log('PASS: Drive queue readiness, bounded pending polling, failure and reload/reopen paths.');
