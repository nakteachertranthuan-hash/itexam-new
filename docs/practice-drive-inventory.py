#!/usr/bin/env python3
"""Inventory public ACLs for practice Drive IDs; makes only authenticated GET requests."""
import argparse
import csv
import json
import os
import re
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import quote, urlencode
from urllib.request import HTTPRedirectHandler, Request, build_opener

MAPPING = ("kind", "file_id", "topic_id", "submission_id", "topic_school_id", "student_school_id")
FINDINGS = ("status", "acl_item_id", "permission_id", "role", "discovery", "permission_details")
DRIVE = "https://www.googleapis.com/drive/v3"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def drive_get(opener, token, path, **params):
    url = f"{DRIVE}/{path}?{urlencode(params)}"
    request = Request(url, method="GET", headers={"Authorization": f"Bearer {token}"})
    with opener.open(request, timeout=30) as response:
        return json.load(response)


def findings_for_file(opener, token, file_id, cache):
    if not re.fullmatch(r"[A-Za-z0-9_-]+", file_id):
        return [{"status": "external_or_invalid_reference"}]

    seen, pending, findings = set(), [file_id], []
    while pending:
        acl_item = pending.pop()
        if acl_item in seen:
            continue
        seen.add(acl_item)
        if acl_item not in cache:
            path = f"files/{quote(acl_item, safe='')}"
            try:
                item = drive_get(opener, token, path, supportsAllDrives="true", fields="id,parents,driveId")
                public, page_token = [], None
                while True:
                    options = {"pageToken": page_token} if page_token else {}
                    page = drive_get(opener, token, path + "/permissions", supportsAllDrives="true", pageSize=100,
                                     fields="nextPageToken,permissions(id,type,role,allowFileDiscovery,permissionDetails)",
                                     **options)
                    public.extend(p for p in page.get("permissions", []) if p["type"] == "anyone")
                    page_token = page.get("nextPageToken")
                    if not page_token:
                        break
                parents = item.get("parents") or []
                drive_id = item.get("driveId")
                if drive_id and drive_id != acl_item:
                    parents = [*parents, drive_id]
                cache[acl_item] = (parents, public, None)
            except HTTPError as error:
                cache[acl_item] = ([], [], f"unverified_http_{error.code}")
            except (URLError, TimeoutError, ValueError, KeyError):
                cache[acl_item] = ([], [], "unverified_response")
        parents, public, issue = cache[acl_item]
        if issue:
            findings.append({"status": issue, "acl_item_id": acl_item})
        for permission in public:
            findings.append({"status": "anyone_on_file" if acl_item == file_id else "anyone_on_ancestor",
                             "acl_item_id": acl_item, "permission_id": permission.get("id"),
                             "role": permission.get("role"), "discovery": permission.get("allowFileDiscovery"),
                             "permission_details": json.dumps(permission.get("permissionDetails", []))})
        pending.extend(parents)
    return findings or [{"status": "no_anyone_observed"}]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mapping_csv", help="CSV from the final result of practice-school-attribution.sql")
    args = parser.parse_args()
    token = os.environ.get("GOOGLE_DRIVE_READONLY_TOKEN")
    if not token:
        parser.error("Set GOOGLE_DRIVE_READONLY_TOKEN to an approved short-lived Drive metadata read-only token.")
    opener = build_opener(NoRedirect())
    cache = {}
    with open(args.mapping_csv, encoding="utf-8-sig", newline="") as source:
        rows = csv.DictReader(source)
        if not set(MAPPING).issubset(rows.fieldnames or []):
            parser.error("Mapping CSV does not have the required columns.")
        writer = csv.DictWriter(sys.stdout, fieldnames=MAPPING + FINDINGS)
        writer.writeheader()
        for row in rows:
            mapping = {key: row.get(key) for key in MAPPING}
            for finding in findings_for_file(opener, token, (row.get("file_id") or "").strip(), cache):
                writer.writerow({**mapping, **finding})


if __name__ == "__main__":
    main()
