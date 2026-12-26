# Wrong-question practice snapshot identity (migration 47 candidate)

The released historical content patch prevented live-key disclosure but the
answer-check request only carried the question ID. A newly released or revoked
snapshot could replace what an already-rendered practice card described. A
stored mastery flag/timestamp could also follow a different snapshot with equal
or earlier submission time. Neither was an authorized change of the user's
answer/official grade.

Each wrong-practice card now carries its exact released snapshot answer ID;
the POST requires it and returns the same ID. A missing, foreign, hidden,
revoked, malformed, stale or otherwise ineligible identity receives a generic
reload message and no grade/progress change. The server reselects the latest
valid released snapshot with the identical timestamp/answer ID ordering used
by the list. A bounded per-student/question SQL application lock and
serializable transaction recheck student's active current school/role,
ownership, disclosure and progress through commit. No external call is held
in the transaction. Lock timeout/deadlock returns a generic retry, not a grade.
Disclosure may of course change after a successful authorized transaction;
existing rendered content cannot be recalled.

Migration `202612261545000_AddWrongPracticeSnapshotIdentity` adds one nullable
int column LastPracticedSnapshotAnswerId to dbo.StudentWrongQuestionProgresses.
No FK, cascade, default, backfill, history rewrite or inferred mastery. The
existing cumulative practice/correct counts are retained. Mastery is displayed
only for an exact previously practiced current snapshot with the existing
stored mastery flag; legacy NULL identity or different ID remains unproven.
The first new correct/incorrect check records exact ID and existing progress
semantics. Official answer bytes/revisions, scores, receipts, attempt state,
and previously stored progress are not changed by migration or stale attempts.

Metadata base verified exact 46 candidate 350cff48756e53f40714e1737d3731e60b8cd17e,
resx blob 31fa54c24645f2f7c511ab5caab14d1bd0dc9059 equal 44/45. Decompressed
XML SHA256 199e42d1d1c62af6495396d078359b367a318401dd14093efc925c01863359be.
Target XML SHA256 84a5cb46ec0b6e104d0679a82e87fde4773c489d4d305920d2383528c4fd5004;
exact delta inserts only corresponding nullable CLR property, store int and
scalar mapping. Private CI rehearsal imports only exact 45/46 migration
triplets/project entries in separate dependency commit; this does not claim
their runtime integration or production readiness. Primary must deduplicate
dependency import and recheck final 46 metadata.

Synthetic tests cover unknown legacy mastery, equal timestamp identity,
released reused revision, old/foreign/hidden/zero/revoked IDs with no progress
change, exact latest grading, concurrent policy update blocked until check
commits, official answer/grade unchanged, ordered 42→43→44→45→46→47 SQL model
compatibility and 47→46→47 rollback preserving prior progress. No Plesk,
production database, actual students or real Drive. Authenticated HTTP route
and end-to-end browser/release remain independent gates.
