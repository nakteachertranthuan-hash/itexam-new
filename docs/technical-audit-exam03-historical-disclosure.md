# EXAM03: historical disclosure follow-up

Source audit on exact integrated 87baad5. A released wrong answer previously
authorized WrongQuestions and CheckWrongQuestionPractice against a mutable
live Question. A teacher editing/reusing that same question in a later hidden
exam therefore unintentionally made its new stem/options/key/explanation
available through the old released wrong attempt. Released legacy result
reviews with no pinned type also fell back to current live content.

Both wrong-practice entry points now use only eligible same-school, own,
official nonvoid/released wrong answers with immutable ordinary snapshot
type/rule and a valid snapshot key/options pair. They use the same latest
valid released snapshot (submission timestamp, then answer ID), keep
question-based aggregation/progress and active-question retirement policy,
and never load the current question's content/options/key/explanation.
Incomplete or malformed snapshots are not eligible. Old released correct
answers intentionally remain knowable; hiding a later exam cannot erase prior
learning. Existing progress is left unchanged. A subsequent explicit release
can make its newer pinned snapshot eligible; revocation removes it from the
eligible set, without touching official results.

Student review of a released legacy unpinned row uses no live content, type,
key, options or explanation. It retains its stored earned/total score,
correctness, own answer and receipt; displays generic historical content
unavailable and an HTML-encoded textual own answer within the existing
64 Ki-character bound. Staff review continues its preexisting authorized
legacy fallback. Fully pinned released student reviews continue their
unchanged snapshot behavior. No migration, key backfill, grade recalculation
or official record rewrite. No changes to ownership, staff scope, artifact
publication, timestamp or answer revision policies.

Other audited surfaces: Exam catalog max filters by disclosure, visible
submission ID is a receipt link only; StudentPortal average excludes hidden
results, recent/history scores nullable; hidden result and submission receipt
withhold score/key; WrongQuestions and its check always require released
ownership; practice artifact requires current school/owner and either Doing
own image or released result; teacher grade/detail/export/practical queue
require staff roles/scopes. Separate published lesson quiz content or formerly
released identical question knowledge is not revoked by hiding an exam.

Synthetic private SQL regression checks original release/reused hidden edit,
legacy review, eligible/revoked/released practice, direct other student
denial, catalog/history and teacher export/grade denial, raw official answer
and revision unchanged. Unit projection tests characterize student vs staff.
Razor build compiles changed views; actual authenticated HTTP/rendered HTML,
real multi-client behavior and production copy compatibility remain separate
release gates. No student data, hosting, external Drive or deployment.
