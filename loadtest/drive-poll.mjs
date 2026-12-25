// All Drive readiness polling is bounded by the same absolute deadline.
// Only an explicit pending response permits another request; transport/application errors fail.
export function isGoogleWorkspace(url) {
    return typeof url === 'string' && /^https:\/\/docs\.google\.com\//.test(url);
}

export function examWorkspaceState(response) {
    if (!response || response.IsSuccess !== true || !response.Data) return 'error';
    if (response.Data.Preparing === true) return 'pending';
    return isGoogleWorkspace(response.Data.WorkspaceUrl) ? 'ready' : 'error';
}

export function practiceFileState(response) {
    if (!response || response.IsSuccess !== true) return 'error';
    return response.Data === true ? 'ready' : response.Data === false ? 'pending' : 'error';
}

export function waitForExamWorkspace({ read, now, delay, deadline, maxChecks = 101 }) {
    for (let i = 0; i < maxChecks; i++) {
        const remaining = deadline - now();
        if (remaining <= 0) return 'timeout';
        const state = examWorkspaceState(read(remaining));
        if (now() >= deadline) return 'timeout';
        if (state !== 'pending') return state;
        if (i + 1 < maxChecks) {
            const remainingAfterRead = deadline - now();
            if (remainingAfterRead <= 0) return 'timeout';
            delay(Math.min(3000, remainingAfterRead));
        }
    }
    return 'timeout';
}

// WorkspacePreparing's browser polls FileStatus, then reloads Workspace; the reload
// may show another preparing phase (e.g. a reopen job). Never re-request Workspace
// while FileStatus is still pending, and keep one deadline across all phases.
export function waitForPracticeWorkspace({ readWorkspace, readStatus, now, delay, deadline, maxChecks = 200 }) {
    let remaining = deadline - now();
    if (remaining <= 0) return 'timeout';
    let page = readWorkspace(remaining);
    let checks = 0;
    let practiceId = null;
    while (now() < deadline) {
        if (page.state === 'ready') return 'ready';
        if (page.state !== 'pending' || !/^[1-9]\d*$/.test(page.practiceId || '')) return 'error';
        if (practiceId !== null && practiceId !== page.practiceId) return 'error';
        practiceId = page.practiceId;
        let waitMs = 2000;
        for (;;) {
            remaining = deadline - now();
            if (checks >= maxChecks || remaining <= 0) return 'timeout';
            delay(Math.min(waitMs, remaining));
            remaining = deadline - now();
            if (remaining <= 0) return 'timeout';
            checks++;
            const state = practiceFileState(readStatus(practiceId, remaining));
            if (now() >= deadline) return 'timeout';
            if (state === 'error') return 'error';
            if (state === 'ready') break;
            waitMs = 3000;
        }
        remaining = deadline - now();
        if (remaining <= 0) return 'timeout';
        page = readWorkspace(remaining);
    }
    return 'timeout';
}
