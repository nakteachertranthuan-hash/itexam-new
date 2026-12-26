# SEC-08 Windows CNG candidate — no deployment authorization

The initial G3 managed PBKDF2-HMAC-SHA256 candidate, CI run 51921339089,
completed 1,041/1,041 tests. Managed .NET Framework 600,000-iteration median
was 2,352 ms (2,348 / 2,352 / 2,362 ms). That is too expensive to promote
without capacity and distributed throttle evidence, even though password
correctness and atomic upgrade passed.

This independent candidate uses the operating system's standard
`BCryptDeriveKeyPBKDF2` API on supported Windows, with SHA256 HMAC from the
Microsoft Primitive Provider. No custom PBKDF2 implementation, work factor
reduction, hash format change, third-party dependency, unmanaged buffer
ownership, or persistent key handle. Resolve bcrypt.dll from System32;
release the algorithm handle using SafeHandle; clear temporary password bytes
and derived-key arrays. The previously accepted 8-byte salt floor remains;
new password records use a cryptographically random 16-byte salt and 32-byte
hash. The same 600,000 cost and 1,200,000 parsing ceiling remain.

Official API reference:
- https://learn.microsoft.com/en-us/windows/win32/api/bcrypt/nf-bcrypt-bcryptderivekeypbkdf2
- https://learn.microsoft.com/en-us/windows/win32/api/bcrypt/nf-bcrypt-bcryptopenalgorithmprovider
- https://learn.microsoft.com/en-us/windows/win32/api/bcrypt/nf-bcrypt-bcryptclosealgorithmprovider

Microsoft lists Windows Server 2008 R2 or later for this API. Actual IIS
trust/provider configuration on Plesk remains unverified. If native access
is unsupported or disallowed, fall back to the existing BCL derivation with
the **same** iterations and output. Never silently write a weaker V1 hash.
Unexpected native failures throw a generic cryptographic error; do not
accept a proof or commit an upgraded hash. No configuration changes to
hosting are authorized.

Mandatory isolated Windows tests:
- Independent synthetic vectors (ASCII, UTF-8, embedded NUL) agree with CNG
  and the prior BCL reader. Current V2 hash is also accepted by previous
  binary's exact derivation, permitting rollback of application format.
- Explicit native execution proof, sequential warm cost and 1/4/8/16-worker
  per-derive p50/p95, batch wall and approximate process CPU. These are
  microbenchmarks, not school concurrent login or production hosting capacity.

Even if CNG materially improves the microbenchmark, SEC-08 stays HOLD until
G1 durable login throttling is integrated **before** KDF work, target Windows
trust/provider capability is verified, and an isolated IIS/SQL load test
covers legitimate school NAT bursts and capped wrong/unknown attempts at
30/100/150 users, first-login upgrades, session/auth revocation, CPU, p95
latency, false positives, and no plaintext credentials in evidence. Do not
infer production capacity from a GitHub Actions runner.
