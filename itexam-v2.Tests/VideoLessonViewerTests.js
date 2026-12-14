const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const controlPlayback = require('../Scripts/lesson-video-viewer.js');

let time = 8;
let rate = 2;
const calls = [];
const player = {
    getCurrentTime: () => time,
    getDuration: () => 30,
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

function createEndScenario(duration) {
    const posts = [];
    const playback = [];
    const completionEvents = [];
    const state = { ENDED: 0, PLAYING: 1 };
    const endQuestions = [10, 40].map(seconds => ({
        TimeSeconds: seconds, Key: 'q' + seconds, Prompt: 'Question ' + seconds, Verified: false, Options: ['A', 'B']
    }));
    const node = () => ({
        append() {}, replaceChildren() {}, focus() {},
        querySelector() { return this; },
        addEventListener(event, fn) { this[event] = fn; }
    });
    const input = node();
    input.value = '0';
    const panel = node();
    const prompt = node();
    const choices = node();
    choices.querySelector = () => input;
    const form = node();
    const status = node();
    const frame = { dataset: { videoSrc: 'https://www.youtube-nocookie.com/embed/dQw4w9WgXcQ' } };
    const nodes = {
        '[data-video-questions]': { textContent: JSON.stringify(endQuestions) }, iframe: frame,
        '[data-video-status]': status, '[data-video-progress]': node(), '[data-video-question]': panel,
        '[data-video-prompt]': prompt, '[data-video-options]': choices,
        '[data-video-answer-form]': form, '[data-video-retry-end]': node()
    };
    let events;
    const root = {
        dataset: { lessonId: '3', version: '2', submitUrl: '/submit', endUrl: '/end' },
        querySelector: selector => nodes[selector]
    };
    const endPlayer = {
        getDuration: () => duration, getCurrentTime: () => duration, getPlaybackRate: () => 1,
        pauseVideo: () => playback.push(['pause']),
        seekTo: (seconds, allowSeekAhead) => playback.push(['seek', seconds, allowSeekAhead]),
        playVideo: () => playback.push(['play'])
    };
    const window = {
        location: { origin: 'https://example.test' },
        YT: { PlayerState: state, Player: function (_, config) { events = config.events; return endPlayer; } }
    };
    const document = {
        querySelectorAll: () => [root], querySelector: () => ({ value: 'token' }),
        createElement: node, createTextNode: node,
        dispatchEvent: event => completionEvents.push(event.type)
    };
    const fetch = async (url, request) => {
        posts.push([url, request.body.get('CheckpointId')]);
        return { json: async () => ({ IsSuccess: true, Data: { Verified: true } }) };
    };
    vm.runInNewContext(fs.readFileSync(require.resolve('../Scripts/lesson-video-viewer.js'), 'utf8'),
        { window, document, fetch, URL, URLSearchParams, Event });
    window.onYouTubeIframeAPIReady();
    return {
        posts, playback, panel, prompt, status, completionEvents,
        changeState: name => events.onStateChange({ data: state[name] }),
        answer: () => form.submit({ preventDefault() {} })
    };
}

async function testEndCheckpoints() {
    const { changeState, answer, posts, playback, panel, prompt, status, completionEvents } = createEndScenario(10);
    changeState('PLAYING');
    assert.equal(prompt.textContent, undefined);
    changeState('ENDED');
    assert.equal(prompt.textContent, 'Question 10');
    assert.deepEqual(posts, []);
    await answer();
    assert.equal(prompt.textContent, 'Question 40');
    assert.deepEqual(posts, [['/submit', 'q10']]);
    assert.deepEqual(completionEvents, []);
    await answer();
    assert.equal(panel.hidden, true);
    assert.equal(status.textContent, 'Đã hoàn thành bài học.');
    assert.deepEqual(posts, [['/submit', 'q10'], ['/submit', 'q40'], ['/end', null]]);
    assert.deepEqual(completionEvents, ['itexam:lesson-completed']);
    assert.deepEqual(playback, []);
}

async function testSeekToEndWithUnansweredCheckpoint() {
    const { changeState, answer, posts, playback, panel, prompt } = createEndScenario(30);
    changeState('ENDED');
    assert.equal(prompt.textContent, 'Question 10');
    assert.deepEqual(playback, [['seek', 10, true], ['pause']]);
    assert.deepEqual(posts, []);

    await answer();
    assert.equal(panel.hidden, true);
    assert.deepEqual(playback.splice(0), [['seek', 10, true], ['pause'], ['play']]);
    assert.deepEqual(posts, [['/submit', 'q10']]);

    changeState('ENDED');
    assert.equal(prompt.textContent, 'Question 40');
    await answer();
    assert.deepEqual(posts, [['/submit', 'q10'], ['/submit', 'q40'], ['/end', null]]);
    assert.deepEqual(playback, []);
}

testEndCheckpoints().then(() => {
    console.log('PASS video viewer: asks checkpoints at and past duration before reporting completion');
    console.log('PASS video viewer: signals the Study badge after the server confirms completion');
    return testSeekToEndWithUnansweredCheckpoint();
}).then(() => {
    console.log('PASS video viewer: seek to end rewinds to unanswered mid-video checkpoint and requires playback to resume');
}).catch(error => { console.error(error); process.exitCode = 1; });
