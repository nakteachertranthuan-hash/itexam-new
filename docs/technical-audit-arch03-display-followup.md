# ARCH03 verified exam display follow-up

Three independent slices following the UTC note pilot:

1. Drive verification: the old teacher/admin result view used
   DriveVerifiedAtUtc.SpecifyKind(Utc).ToLocalTime(), which displayed the
   IIS server's wall time rather than Vietnam. Migration 202612050030000
   introduced nullable UTC columns without backfill; StoreDriveVerification
   exclusively writes UTC now or null and retains provider revision UTC.
   New display uses the verified UTC-to-Vietnam helper only for known
   DriveVerifiedAtUtc; no conversion of legacy DriveLockedAt, CapturedAt,
   cutoffs, CAS, queue state, or verification/publishing/grading rules.
   ScopeMismatch/unverified/error remains nondisclosable, unexpected explicit
   Local-kind date is not re-labeled. The existing staff-only notice remains
   staff-only; no direct viewer URL until independent verified publication.
   SubmittedViewerVerifiedAtUtc currently gates publication rather than
   displaying a timestamp; no new sink or policy added.

2. Focus monitoring: old table explicitly labeled stored value UTC and was
   not intrinsically wrong. Keep that exact UTC evidence alongside an
   additional Vietnam-time column for user convenience. Input is normalized
   DateTimeOffset.UtcDateTime and clamped against legacy local-derived start
   time; historical event origin/clamp is not reconstructed. Explicit
   wording says the displayed time is computed from stored UTC, not proof
   of misconduct or real-world occurrence. No focus logging/grade/security
   writer, scope, or timing behavior changes.

3. Login alerts: re-review found existing code is already correct for zone
   selection (both controller notice timestamps explicit Z, client
   Intl.DateTimeFormat('vi-VN', timeZone:'Asia/Ho_Chi_Minh')). No login runtime
   change; only exact source-extracted client formatter regression. No
   session expiries, TTLs or device access changes.

Private LocalDB synthetic scope/result test checks hidden student receipt,
authorized staff Drive/focus values, SQL Kind.Unspecified, unchanged ticks
and legacy evidence, publication gate, mismatch placeholder no metadata.
Browser gate uses exact synthetic server-produced strings and actual existing
login alert formatter under UTC, Los Angeles and Vietnam timezones; same
native Chromium CDP page timezone overrides from note pilot. Razor
compilation plus source assertion checks display sites, not authenticated HTTP
or actual production display. No migration, data rewrite, hosting, real
student records, Google/Drive calls or external page.
