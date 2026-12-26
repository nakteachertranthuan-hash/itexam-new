"""High-confidence tracked-file guard for disposable CI; not a full secret/history audit.

Only repository-tracked regular files are considered. No ignored/local settings,
environment values, raw content, or historical blobs are printed or inspected.
"""
import argparse
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import sys
import tempfile

MAX_BYTES = 8 * 1024 * 1024
BLOCK_NAMES = {"appsettings.config", "connectionstrings.config", "machinekey.config",
               "keys_sa.json", "sa.json"}
BLOCK_SUFFIXES = {".key", ".pem", ".p12", ".pfx", ".ppk", ".jks",
                  ".bak", ".mdf", ".ldf", ".bacpac", ".trn"}
TEXT_SUFFIXES = {".config", ".json", ".xml", ".txt", ".csv", ".yaml", ".yml", ".sql",
                 ".cs", ".csproj", ".ps1", ".py", ".js", ".mjs", ".ts", ".cshtml",
                 ".html", ".css", ".md", ".ini", ".properties", ".sh"}
# Construct markers in parts so the scanner and synthetic tests are not themselves
# mistaken for credentials. Do not print match text or matched bytes.
CONTENT_RULES = (
    ("private-key-material", re.compile(
        rb"-----" + rb"BEGIN (?:[A-Z0-9]+ )?" + rb"PRIVATE KEY-----"
        + rb"(?:\r?\n|\\n)[A-Za-z0-9+/=]{32,}")),
    ("github-token-shape", re.compile(
        rb"(?<![A-Za-z0-9_])(?:gh" + rb"[pousr]_[A-Za-z0-9]{36}|github"
        + rb"_pat_[A-Za-z0-9_]{70,100})(?![A-Za-z0-9_])")),
    ("inline-machine-validation-key", re.compile(
        rb'validationKey\s*=\s*["\'][A-Fa-f0-9]{64,256}["\']', re.I)),
    ("inline-machine-decryption-key", re.compile(
        rb'decryptionKey\s*=\s*["\'][A-Fa-f0-9]{32,128}["\']', re.I)),
)


def path_rule(relative):
    p = PurePosixPath(relative)
    name = p.name.casefold()
    if (p.is_absolute() or "\\" in relative or
            any(part in ("", ".", "..") for part in relative.split("/"))):
        return "unsafe-tracked-path"
    if name in BLOCK_NAMES or p.suffix.casefold() in BLOCK_SUFFIXES:
        return "private-config-key-or-backup-name"
    if name == ".env" or (name.startswith(".env.") and
                         name not in {".env.example", ".env.sample", ".env.template"}):
        return "private-environment-file-name"
    return None


def read_rules(data):
    # Support UTF-16 XML/config as well as UTF-8/text byte patterns.
    if data.startswith((b"\xff\xfe", b"\xfe\xff")):
        try:
            data = data.decode("utf-16").encode("utf-8")
        except UnicodeError:
            return ["invalid-utf16-content"]
    return [rule for rule, pattern in CONTENT_RULES if pattern.search(data)]


def scan(root, entries):
    issues = []
    inspected = skipped_large_binary = 0
    root = root.resolve(strict=True)
    for mode, stage, relative in entries:
        rejected = path_rule(relative)
        if rejected:
            issues.append((rejected, relative))
            continue                 # Never read a known private file.
        if stage != "0" or mode not in {"100644", "100755"}:
            issues.append(("non-regular-or-unmerged-tracked-entry", relative))
            continue
        try:
            candidate = root.joinpath(*PurePosixPath(relative).parts)
            if candidate.is_symlink():
                raise ValueError()
            path = candidate.resolve(strict=True)
            path.relative_to(root)
            if not path.is_file():
                raise ValueError()
            if path.stat().st_size > MAX_BYTES:
                if path.suffix.casefold() in TEXT_SUFFIXES:
                    issues.append(("oversize-text-not-inspected", relative))
                else:
                    skipped_large_binary += 1
                continue
            data = path.read_bytes()
            if len(data) > MAX_BYTES:
                issues.append(("changed-file-size-not-inspected", relative))
                continue
            inspected += 1
            issues.extend((r, relative) for r in read_rules(data))
        except (OSError, ValueError):
            issues.append(("unreadable-or-outside-worktree", relative))
    return issues, inspected, skipped_large_binary


def tracked_entries(root):
    result = subprocess.run(
        ["git", "-C", str(root), "ls-files", "--stage", "-z"],
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True)
    entries = []
    for raw in result.stdout.split(b"\0"):
        if raw:
            metadata, name = raw.split(b"\t", 1)
            mode, _object_id, stage = metadata.decode("ascii").split(" ")
            entries.append((mode, stage, name.decode("utf-8", "surrogateescape")))
    return entries


def self_test():
    assert path_rule("App_Data/keys_sa.json")
    assert path_rule("APPSETTINGS.CONFIG")
    assert path_rule("a/connectionStrings.config")
    assert path_rule("x/.env.local")
    assert path_rule("old/db.bak")
    assert path_rule("../outside")
    assert path_rule("safe/../outside")
    assert path_rule("AppSettings.example.config") is None
    assert path_rule("example/.env.template") is None
    assert not read_rules(b'{"private_key":"placeholder"}')
    token = b"gh" + b"p_" + b"A" * 36
    pem = b"-----" + b"BEGIN PRIVATE KEY-----\n" + b"A" * 40
    assert "github-token-shape" in read_rules(token)
    assert "private-key-material" in read_rules(pem)
    assert "private-key-material" in read_rules(pem.replace(b"\n", b"\\n"))
    assert "inline-machine-validation-key" in read_rules(
        ('validationKey="' + "A" * 128 + '"').encode("utf-16"))
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        (root / "safe.txt").write_text("ordinary fixture", encoding="utf-8")
        (root / "shape.txt").write_bytes(token)
        (root / "machineKey.config").write_bytes(b"do not read")
        entries = [("100644", "0", "safe.txt"), ("100644", "0", "shape.txt"),
                   ("100644", "0", "machineKey.config"), ("120000", "0", "link"),
                   ("100644", "0", "missing")]
        issues, inspected, skipped = scan(root, entries)
        assert inspected == 2 and skipped == 0
        assert {r for r, _ in issues} == {"github-token-shape",
            "private-config-key-or-backup-name", "non-regular-or-unmerged-tracked-entry",
            "unreadable-or-outside-worktree"}
    print("PASS: tracked private-file/key-shape guard synthetic positive and negative fixtures.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        self_test()
        return 0
    try:
        root = Path.cwd()
        entries = tracked_entries(root)
        if not entries:
            raise ValueError()
        issues, inspected, skipped = scan(root, entries)
    except (OSError, ValueError, subprocess.SubprocessError):
        print("FAIL: tracked-file inventory or worktree scan could not be validated.", file=sys.stderr)
        return 1
    for rule, relative in issues:
        # Escape all control characters. No matched value, line, environment variable or URL.
        print("FAIL:", rule, json.dumps(relative[:240], ensure_ascii=True), file=sys.stderr)
    print("Tracked-file guard:", len(entries), "entries;", inspected, "content-inspected;",
          skipped, "oversize non-text files not content-inspected;", len(issues), "issues.")
    if issues:
        return 1
    print("PASS: current tracked checkout high-confidence guard (not history/entropy/secret-rotation proof).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
