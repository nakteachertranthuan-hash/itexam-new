# Legacy exam ownership rollout

The operator is a **system administrator**. Do not infer ownership from a creator's or student's current school.

1. On a fresh restored backup, run the active-unresolved-attempt count in `Scripts/legacy-exam-ownership-report.sql`. The count includes unfinished attempts within the 30-second answer grace period. Use a database server with the same local time zone as the application, which stores attempt deadlines in local time.
2. **Stop if the count is greater than zero.** Let affected students finish and submit under the current rules or resolve the interruption with the schools before proceeding. Never auto-submit the attempts as part of rollout. Recheck with a fresh backup just before enabling, after pausing new attempts and allowing existing active attempts to finish, so new attempts cannot invalidate the check.
3. Run the paged inventory on the backup and export the results as CSV. Verify each mapping against independent historical evidence, such as a dated school assessment register. Leave unverified rows unresolved. Record a reference to the supporting evidence; do not paste sensitive source documents or student details.
4. Apply the assignment-audit migration through the normal approved deployment process. Paste only the verified mapping rows into the system-admin review screen. Preview without writes, compare each target and evidence reference to the historical record, and confirm only when the OK rows are correct. If the preview changes or a conflict occurs, stop and review again.
5. Verify the applied rows in `dbo.ExamSchoolAssignments` by batch ID. Each row records the actor, UTC time, old and new school, and the evidence reference. Retain the audit table and the supporting evidence under the school's approved retention policy.

An unowned question is not evidence of a system-wide question. There is no explicit shared-bank marker in the current schema, so schoolless questions cannot be selected for an exam. This rollout does not infer their ownership or change existing question records.
An exam with unowned or other-school questions in its pool or historical answers stays unresolved; the review shows the incompatible question IDs.
