const assert = require('node:assert/strict');
const controlPlayback = require('../Scripts/lesson-video-viewer.js');

let time = 8;
let rate = 2;
const calls = [];
const player = {
    getCurrentTime: () => time,
    getPlaybackRate: () => rate,
    setPlaybackRate: value => { rate = value; calls.push(['rate', value]); },
    pauseVideo: () => calls.push(['pause']),
    seekTo: (seconds, allowSeekAhead) => calls.push(['seek', seconds, allowSeekAhead])
};
const first = { TimeSeconds: 10, Verified: false };
const second = { TimeSeconds: 20, Verified: false };
const questions = [first, second];
assert.equal(controlPlayback(player, questions, null), null);
assert.deepEqual(calls.splice(0), [['rate', 1]]);
time = 10;
assert.equal(controlPlayback(player, questions, null), first);
assert.deepEqual(calls.splice(0), [['pause']]);
time = 27;
assert.equal(controlPlayback(player, questions, first), first);
assert.deepEqual(calls.splice(0), [['pause'], ['seek', 10, true]]);
time = 9;
assert.equal(controlPlayback(player, questions, first), first);
assert.deepEqual(calls.splice(0), [['pause']]);
first.Verified = true;
time = 27;
assert.equal(controlPlayback(player, questions, null), second);
assert.deepEqual(calls.splice(0), [['pause'], ['seek', 20, true]]);
second.Verified = true;
assert.equal(controlPlayback(player, questions, null), null);
assert.deepEqual(calls, []);
console.log('PASS video viewer: pauses at checkpoints, rewinds past the earliest unanswered checkpoint, and caps playback rate');
