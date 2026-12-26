# Existing-password login baseline (owner decision, private lab only)

Owner decision: preserve existing PBKDF2-HMAC-SHA256 10,000-round
writer/reader behavior; no automatic rehash, no forced password changes,
no CNG/native or high-cost SEC08 writer. Existing writer salts 16 bytes,
derives 32-byte key, stores `iterations.base64salt.base64key`; reader
uses stored rounds and fixed-time compare, not silently downgrading or
rewriting existing strings. This is source policy, not evidence about
actual production hash distribution. Exact helper blob
bd368490d2f1ca42559d4169071a672af8c85b8c matches phase1 and reviewed
G1 server-batch candidate 476d205a030bec216e08ac231601f7b39a7a5238
(1043/1043 CI). No runtime or schema change in first baseline. Existing
normal login remains under reviewed durable SQL four-bucket reservation
and server-side autonomous reserve/release; genuine proof release does
not erase others' failures. No resource/KDF gate or fresh retry until
a measured baseline failure requires minimal correction. Use only
private Windows LocalDB, exact source refs, synthetic random credentials
(not real/default passwords) 30/100/150 same peer and distinct salts
generated outside timed sign-in, all hashes start 10000. Verify stored
bytes per account and ordered aggregate digest unchanged, no hash values
or IDs output. Verify exact session user/stamp/student role/school/class,
no exam/answer/transfer mutation, all account/pair/network/burst
successful releases, generic wrong+unknown proof cap, concurrent hostile
mix and independent school, genuine short cooldown recovery with long
suspicion maintained, SQL error count/p95 stage, request p50/p95/p99 and
throughput. Stop ramp on legitimate denial or SQL error. These are
service/private SQL metrics, not real IIS/browser or hosting guarantees.

Prior high-cost candidate 6db209e4d7ec894f4e3c905d80bfeaeb36490a5a
CI51936438873 had 1074/1074 passing including 150/150 but p95 near
29s, unacceptable to owner. Keep that only as deferred evidence;
no 600k upgrade, native gate, writer, migration or capacity experiment
in current-password branch. No deployable artifact/overlay, no Plesk,
real users, production, master or PR163 write.

New owner cap-five decision: exactly 5 failed proofs per canonical account
and pair in existing 5-minute fixed window, including across aliases/peers;
successful verified proof releases only own charge. G1 exact
1c13e34981572b6a5dbfeb8f59b1db0a11c247b5 CI51939600482 green
independent mandatory fifth/sixth/alias/cross-peer/cooldown/NAT, runtime
blob e9735b04fe9d77fb3c4f88afd728df7b8fc6a4dc only PairLimit5/
AccountLimit5, suspicious pair2 and network thresholds/windows unchanged.
Original password helper and AccountOrchestratorService runtime exact
unchanged. Initial comparative d3d575f41db6420ba92c2e165a4fb2b40b0fce32
CI51939210605 build/Razor pass but three private LocalDB SQL50 process
startup failures; NUnit skipped, no comparative performance result.
Do not rerun obsolete cap8/30. This final cap5 branch starts exact green
G1 cap5 runtime, retains only test/CI changes. Explicit assert pair5,
account5, window300, suspicious pair2 and mixed 12+12 known-wrong/unknown
each exactly account/pair5, network10; same generic denial for sixth+
and wrong, valid proof releases only own. Original per-account unchanged
10k hash byte/digest, role/session school/class and 30/100/150 ramp.
