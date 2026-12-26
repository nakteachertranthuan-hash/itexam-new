# EXAM05 lesson quiz input follow-up

Separate scope from exam answer SQL and interactive/video lesson packages.
The previous lesson quiz authoring path deserialized arbitrary JSON into DTOs
before checking count (including coercions/duplicate fields/option IDs), and
the student submission grouped duplicate question IDs using the last value.

New authoring uses the same strict bounded JSON lexer/tree as exam input,
adding an array root reader without altering object behavior: max 512 Ki
characters total, depth 8, at most 50 questions and 6 option slots / key IDs
per question, 8192 characters per text and 128 per ID, bounded nodes. Only
known fields and literal scalar types; numeric enum 1/2, duplicate/case
ambiguous/forbidden fields and IDs, wrong or blank selected key references,
coercions, malformed Unicode and extended JSON syntax rejected. The normal
UI may leave blank unused option placeholders; these are discarded exactly
as before if at least two nonblank choices remain and no blank is a correct
key. IDs normalize to q1/A... as before. Literal code, Vietnamese, Unicode and
optional explanation preserved as plain text, not interpreted markup. Failure
returns actionable message rather than truncation or persisting partial data.

Stored legacy read/play is bounded 1 Mi characters, same depth/node/string
caps, preserves exact old IDs/text/key and score semantics when unambiguous.
Known legacy single-quoted/case/enum-name syntax and harmless extra fields are
read-only compatible. Invalid or ambiguous historical data cannot be graded
or silently represented as a new zero score; unavailable warning in catalog,
study and teacher list. Existing scores/attempts are kept. A teacher cannot
save over malformed old content (including an apparently empty editor), which
would otherwise clear old quiz and delete attempt history; separate audited
repair is required. No automatic rewrite, backfill, regrade or reset.

Student direct quiz POST restricts max question/choice count, bounded IDs,
unique IDs, current question/option membership and single-choice cardinality
before grade/SQL write. Empty/omitted selections remain valid unanswered
questions. Feedback selects matching DOM data attributes by exact comparison,
not interpolated CSS selector. Existing valid quiz grade and teacher edit
semantics unchanged; no changes to interactive/video sandbox, packages,
checkpoint scoring, ordinary content sanitizer, auth roles or migrations.

Private SQL synthetic tests demonstrate valid answer/unanswered, legacy read
and play, malformed authoring leaves prior quiz/title/HTML and grade records
unchanged, invalid direct answers add no attempt, malformed historic data
holds old bytes and score without edit/reset. Actual authenticated HTTP and
real legacy inventory remain release gates. No hosting/student data/Drive.

Remaining sink inventory: non-rich raw Razor use is escaped script data;
question issue reports, notes, import previews and dashboard names are text
or escaped, dynamic exported grade/activation cells explicitly text.
Admin reset-password dialog stored username uses titleText as separate small
defense-in-depth change; no demonstrated cross-user exploit from currently
validated username creation paths. Interactive HTML remains intentionally
sandboxed; no unauthorized external sources fetched.
