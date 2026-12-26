# PERF-04 / PERF-05 private identity index experiment

This branch has no application or database migration changes. The verified
G3-next CI 51922326109 already passed 1,042/1,042 tests. In its synthetic
4,098-user SQL_Latin1_General_CP1_CI_AS fixture, a LOWER/OR lookup used 127
logical reads and a clustered index scan; direct equality used 4 reads and
index seeks, with the same matched synthetic row. The fixture demonstrated
one cross-account username/email alias pair despite separate unique indexes.
These numbers do not establish behavior on target SQL2016 data.

The follow-up uses one strictly guarded private LocalDB catalog named
`ITExam_IdentityAudit_<CI suffix>`, compatibility level 130, synthetic
accounts only, and captures the exact EF-generated SQL/parameters for the
current credential projection (no actual credentials in fixture). It replays
the same SQL on ordinary connections with actual statistics IO/XML before and
after two **lab-only**, non-unique persisted LOWER computed indexes. No
deployable migration is generated. Observe logical reads and physical operators,
result identity equality, and ordinary EF insert/update/delete + rollback
bulk-copy write cost (40 synthetic rows each). Indexes and computed columns
are dropped in finally; original schema index count and row count are checked.
A separate temporary case-sensitive collation table demonstrates why direct
equality is not a universal replacement. Single-run DML wall/read samples are
diagnostic, not production capacity or durable index write-amplification claims.

## Inventory on a separately authorized local restored clone only

Use `tools/Measure-IdentityLookupInventory.sql` on a dedicated local connection
to a private restored clone specifically named `ITExam_IdentityAudit_<suffix>`.
Do not run on shared hosting. Independently verify exact local SQL server,
catalog, original principal, set a unique `ITExam.IdentityAudit.Clone` session
context marker on that same connection, replace the four placeholders, then
run. The default fails closed. Guards require loopback, shared-memory, or SQL-verified LocalDB named-pipe
transport and expected name/server/principal/marker. The script has no data
writes, DDL or migration; its only dynamic statement is an aggregate SELECT
using a validated column collation. It returns only collation/compatibility,
aggregate case/space/null/duplicate counts, cross-account alias count under
shared exact column collation (or an explicit unavailable status when
collations differ), and index metadata. It does not return usernames, emails,
IDs, passwords, hashes, row payloads or tokens. Use aggregate evidence only.
The focused lab verifies default and mismatched guards plus all six result
sets on its synthetic clone.

Before proposing an additive index migration: coordinate migration/schema
owner, confirm target collation/normalization and cross-namespace collisions
without merging accounts, collect representative workload plans/reads/writes,
validate required SET options through all application and bulk writers, and
rehearse Up/Down and restores on a separately approved clone. No production
query, index or application change is authorized by this experiment.
