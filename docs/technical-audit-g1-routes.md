# G1 route safety (SEC-02 / SEC-03)

Scope: separate feature branch based on Phase 1, shared migration `202612260815000_AddLocalLoginThrottle` (identical operational table migration to G1 security/auth). This is not an approved production rollout.

## State-changing navigation

- `GET Exam/TakeExam/{id}` reads a scoped existing attempt or finalized receipt only. It does not create or grade. Explicit form POST `Exam/StartExam` requires student role, database-backed session and anti-forgery, then redirects without a room code. Expired attempts require an explicit POST to finalize or the existing worker. Catalog and portal resume, result retake confirmation and load harness are updated. Existing active attempts resume without re-entering the code.
- `GET Practice/Workspace?topicId=...` reads a scoped existing practice and job readiness state, never creates/reopens/renews it or mutates the queue. Explicit POST `Practice/OpenWorkspace` covers open/reopen/retry and redirects to read-only page. Preparing page polls FileStatus and reloads GET. Draw.io reload after a failed image read explicitly POSTs; a normal reload after its pagehide lock can require manual reopen rather than implicitly expanding editing rights.
- `Exam/OpenOriginalPractice` grants a temporary reader and revokes expired grants. Changed GET to explicit teacher POST + anti-forgery and dashboard buttons submit forms to new tab. Other existing read-only file/preview URLs remain GET.
- `Lesson/Study` reads progress only. `Lesson/StudyStart` is an explicit authenticated POST; list, review/notes search and student previous/next buttons preserve visit tracking and validated in-page section anchors. A direct GET bookmark does not record a visit and offers a Start button; completion/checkpoint/quiz POST behavior is unchanged. Teacher preview remains GET.
- `TeacherExam/FilterExams` uses a strict form-only POST (rejects all query filters, duplicates and malformed fields) so access-code search terms do not appear in URLs; both search and edit detail responses are no-store, and auth redirects for the search return the clean teacher Index.

Authenticated GET/HEAD requests on the command routes explicitly receive 405 with Allow: POST, while AJAX unauthenticated/forbidden responses keep 401/403 rather than Forms Authentication/IIS remapping them. Non-AJAX login navigation remains unchanged. Wrong-verb aliases only return status, perform no domain operation, and retain role checks.

## Room code

The code field is read from POST form only (not MVC's query-capable parameter binding), compared without returning or logging it, and never included in redirect. Legacy GET links that contain a code are redirected to a clean URL; an auth redirect drops the legacy raw URL, expired-form recovery never replays a sensitive room-code referrer, and no-referrer/no-store covers exam navigation. Previously logged URLs and upstream request/body logging cannot be retroactively sanitized by app code; operational history and IIS/proxy logging configuration require independent review. Authorized teachers can still see and update codes.

The shared SQL operational bucket uses a purpose-separated hash of authenticated student ID + scoped exam ID, SQL UTC and an exclusive transaction application lock. Eight failed guesses per five-minute fixed window; correct code clears the bucket when not throttled. No IP budget that blocks an entire school's NAT. Existing active attempts bypass the new-attempt gate. SQL or missing-migration errors fail closed with a generic retry message; no fallback to per-process state. A protected-exam rollout requires the matching 43rd migration; unprotected exams need no room-code bucket. The login throttle and every 32 room-code checks perform bounded indexed cleanup (at most 32 rows older than one hour, outside the reservation transaction), and a later attempt resets its own expired bucket.

## Route inventory boundaries

Review also found TeacherDashboard.Index scheduling expiry work; G2 owns the independent worker/scheduling refactor. Authentication/profile redirect housekeeping, ephemeral progress reporting and runtime frame tokens are not learner-domain start/grade/Drive mutations. Review remaining GET services independently on integration rather than infer blanket coverage from action attributes. The branch's SQL fixtures and MVC action-selector tests do not establish live shared-hosting behavior; run actual isolated IIS HTTP tests (GET/HEAD, invalid token, successful POST, refresh and SQL/Drive reconciliation) before release. No deployment or merge is authorized.

