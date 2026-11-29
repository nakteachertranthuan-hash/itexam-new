# Private Google Drive practice work

New Docs and Sheets live in the private My Drive root of a dedicated Google
Workspace account. ITExam grants writer access only to the student's verified
linked Google account. The writer cannot change sharing; on pause, submission,
grading, or class lock, ITExam changes that same grant to reader. Staff do not receive persistent Drive grants: for Docs, Sheets and Slides, the
school-, subject- and class-authorized teacher with a verified linked Google
account receives a scoped, temporary view-only (`reader`) grant on a single
submitted, confirmed-locked, on-time artifact, which is revoked on expiry,
sign-out, deactivation, deletion, transfer or reassignment. Automatic PDF
capture is disabled by default (`GoogleDrive:AutoCapturePracticePdf = false`),
while its implementation and access to historical PDF snapshots are retained.
Students can review their own submissions in ITExam as well. To edit, sign in to ITExam with the linked Google
account, then open a new Google tab if the embedded editor is blocked. With
multiple linked accounts, new files use the current Google sign-in. To resume
an existing file, use the account it was shared with; contact an operator if
that account is no longer available. ITExam refreshes the verified email against the stable Google identity at each Google sign-in.
For teacher grading, Drive `Permissions.Create` grants access by email address (Drive v3 does not accept OIDC `sub` and ITExam does not request Workspace Admin Directory scopes), so `PracticeGradingGrantService` fails closed unless the current session—whether signed in via Google or via local password—has verified its Google `(sub, email)` in this session (via Google sign-in or `/Account/LinkGoogleAccount`, which refreshes `UserLogin.ProviderEmail` and binds `VerifiedGoogleSubject`/`VerifiedGoogleEmail` on the session). Historical `UserLogin.ProviderEmail` rows alone are never trusted for new teacher reader grants, preventing a reassigned Workspace email from receiving private student submissions.

The template field accepts an ID of a native Docs/Sheets file of the right type,
owned by the dedicated Drive account with no other permissions and with writer
sharing disabled. There is no practice template upload endpoint. An operator
must approve and provision each template for its topic and school. Copies go to
the private root, override domain default visibility and are checked before a
student grant. Links in teacher instructions and other externally hosted
resources are not templates; ITExam neither fetches them for copying nor manages
their ACLs. A third-party Drive file that happens to be accessible to the service
account is not thereby school-owned.

## Required approvals before rollout

1. The Workspace administrator must approve the service account, the full
   `https://www.googleapis.com/auth/drive` domain-wide delegation scope required
   to create, export and change ACLs, and the dedicated, quota-bearing Workspace
   user in `GoogleDrive:PrivatePracticeOwner`. Use a dedicated service account
   or explicitly approve the existing application service account's increased
   privilege. Restrict service-account key access. Confirm organization sharing
   policies permit explicit grants to participating students, prohibit public
   link sharing, and do not make the owner's My Drive root shared. Verify
   linked Google identities (and a procedure for account changes/offboarding).
   Do not roll out to a school that cannot provide supported student accounts.
2. The authorized school/data operator approves the inventory per school:
   topic and student ownership evidence, exact file IDs, intended student
   identities and reader/writer states, template files, and inherited ACLs or
   other uses that would be affected. A creator's or student's current school
   is not proof of historical ownership. Keep ambiguous, missing, or disputed
   records intact and quarantined for operator review; do not assign them or
   change their ACLs by inference. Exclude external files from remediation.
3. Approve a cutover window outside active classwork, communications to staff
   and students (Google sign-in, any file-link changes, and support contact),
   the pilot tests, and the rollback plan. Identify who can approve exceptions;
   publishing a school-owned file is not an exception or a rollback mechanism.

## Read-only inventory (run only after authorization)

Run [the SQL report](../practice-school-attribution.sql) with a read-only role
or on a read-only replica. Export only its final result set to a CSV with
headers. Use an approved short-lived credential with Drive metadata read-only
scope (`drive.metadata.readonly`) and sufficient visibility into the legacy
files and their parents. Do not use the app's write credential for inventory.
Run locally in an approved environment, then unset the token:

```sh
python3 docs/practice-drive-inventory.py practice-map.csv > practice-acls.csv
```

The script reads the credential from `GOOGLE_DRIVE_READONLY_TOKEN` and uses GET
only. It lists each observed `type=anyone` grant on the file or reachable
ancestors, including link-only permissions with discovery disabled. It also
reports inaccessible or invalid references. `no_anyone_observed` is not proof
of privacy if replication, effective access, or credential visibility is in
doubt. Investigate incomplete rows, inherited permissions, shared-drive
membership, duplicate IDs and external ownership before changing anything.
Keep the inventory and ACL snapshot restricted: these file IDs may still work
as links.

## Remediation and rollback

1. Pilot with nonproduction files and accounts from two schools: copy both a
   Docs and Sheets template, grant the linked student edit access, pause,
   resume and submit, verify named read-only access at submission, and verify
   staff PDF review and grading. Confirm another school's account cannot open
   the direct link or use the ITExam review endpoint. Validate PDF export for
   large Docs/Sheets (the Drive export API has size limits).
2. Snapshot the approved DB-to-file mapping and ACLs. During the approved
   window, stage private copies or transfers into the dedicated owner's
   private root. Sanity-check retained content and versions, named grants,
   reader/writer intent and school boundaries. If the original has an inherited
   public ACL, coordinate with the ancestor owner; never remove an ancestor ACL
   blindly or assume repointing the database revokes the old link.
3. After verifying the new links, an authorized operator revokes the original
   public grant (or quarantines the original under a restricted parent) and
   updates approved submission/template references and URLs using an audited
   change. For submissions, store the actual named student's permission ID
   prefixed with `u:` only after privacy and ownership are verified. Keep the
   original submission IDs, dates, grades and feedback. Verify both the old
   link's denial and new authorized access as positive and negative test users.
   The app does not rewrite old ACLs. Legacy in-progress work cannot be
   reopened or locked through ITExam until remediated; review is available
   through ITExam when the legacy Drive credential can export the file.
4. If a pilot or production batch fails, stop further changes. Use the saved
   mapping and verified private copies to restore the affected references or
   reapply only approved named grants. Retain originals and audit records.
   Never restore an `anyone` grant, re-enable the old app's public-share write
   paths, or reconnect the app to an unremediated public original as a rollback.

## Storage version 2 (optional)

`GoogleDrive:PracticeStorageVersion` in `AppSettings.config` selects how **new** practice and exam work is stored. It is absent or `1` by default, which keeps the original behaviour. Each record stores the version it was created with (`StorageVersion`), so switching the setting back to `1` leaves v2 work readable and gradable; v1 records are never moved.

```xml
<add key="GoogleDrive:PracticeStorageVersion" value="2" />
```

With version 2:

- Docs/Sheets/Slides files are created in the private storage owner's My Drive under `root/[school code]/[practice or exam title]/[class]/[existing file name]`. Missing folders are created on first use and recorded in `PracticeDriveFolders`, keyed by school, topic or exam, and class IDs, so renamed titles reuse the same folder and identical titles never share one.
- draw.io drafts and submissions are private PNG files (owner-only, never shared with students) in the same folder. SQL keeps only the file ID (`DrawingFileId`), not the image bytes. The server reports a save as successful only after Drive has accepted the full upload; quota and server errors are retried with backoff, and a failed save is shown as not saved.
- Exam PDF snapshots of Docs/Sheets/Slides are still captured into SQL as in version 1.

Apply migration `202611280010000_AddPracticeStorageV2` before enabling version 2. The storage owner's delegated Drive access is the same as for version 1.
