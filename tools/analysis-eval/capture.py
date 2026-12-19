#!/usr/bin/env python3
"""Dump what an agent's analysis read tools return for one video on a running stack. Developer tooling only.

Uploads one video to a project, requests analysis kinds, waits until they settle, then writes one JSON file per
call: the raw stored kinds, every analysis read tool called through the assistant tool bridge (with paging followed
to the end) and the tool catalog entries of those tools. A manifest lists every call with pages, bytes, characters
and wall time. Credentials and tokens are never written.

    python3 capture.py --base-url http://localhost:8080 --email a@b.c --password ... --create-project name \\
        --file film.mp4 --out dump/
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import time
import urllib.error
import urllib.request
import uuid

FREE_KINDS = ["silence", "shots", "motion", "events", "beats", "shot_look", "subtitle_track"]
PAID_KINDS = ["transcript", "shot_captions"]
TOOL_KINDS = ["shots", "silences", "motion", "events", "beats", "gaps"]
STORED_TO_TOOL_KIND = {"silence": "silences", "shots": "shots", "motion": "motion", "events": "events", "beats": "beats"}
READ_TOOLS = ["GetMediaAnalysis", "ReadProjectTranscript", "GetMusicBeats", "GetOutput"]
SETTLED = {"ready", "failed", "not_applicable", "none"}
PAGE_LIMIT = 200
MAX_PAGES = 500
DEFAULT_DURATION_SEC = 86400.0


class ApiError(Exception):
    def __init__(self, status, body):
        super().__init__(f"HTTP {status}")
        self.status = status
        self.body = body


def follow_pages(fetch, max_pages=MAX_PAGES):
    """Call fetch(cursor) from cursor None until the payload has no nextCursor; return every payload in order."""
    pages = []
    cursor = None
    while len(pages) < max_pages:
        payload = fetch(cursor)
        pages.append(payload)
        cursor = payload.get("nextCursor") if isinstance(payload, dict) else None
        if not cursor:
            break
    return pages


def unwrap_tool_result(response):
    """The bridge answers {content:[{type:text,text:<json>}],isError}; return the parsed answer, marking isError."""
    if isinstance(response, dict) and isinstance(response.get("content"), list):
        text = "".join(part.get("text", "") for part in response["content"] if isinstance(part, dict))
        try:
            parsed = json.loads(text)
        except ValueError:
            parsed = {"text": text}
        if response.get("isError") and isinstance(parsed, dict):
            parsed["isError"] = True
        return parsed
    return response


def count_items(payload):
    if isinstance(payload, dict):
        for key in ("items", "words", "ranges", "shots", "windows", "events"):
            if isinstance(payload.get(key), list):
                return len(payload[key])
    if isinstance(payload, list):
        return len(payload)
    return None


class Manifest:
    def __init__(self):
        self.calls = []
        self.started = time.monotonic()
        self.extra = {}

    def record(self, name, file, pages, payloads, seconds, status="ok", note=None):
        text = [json.dumps(p, ensure_ascii=False, separators=(",", ":")) for p in payloads]
        entry = {
            "name": name,
            "file": file,
            "status": status,
            "pages": pages,
            "bytes": sum(len(t.encode("utf-8")) for t in text),
            "chars": sum(len(t) for t in text),
            "items": sum(n for n in (count_items(p) for p in payloads) if n),
            "seconds": round(seconds, 3),
        }
        if note:
            entry["note"] = note
        self.calls.append(entry)
        return entry

    def to_dict(self):
        read_chars = sum(c["chars"] for c in self.calls if c["file"].startswith("tools/") and c["status"] == "ok" and c["name"] != "tool_catalog")
        return {
            "calls": self.calls,
            "totals": {
                "calls": len(self.calls),
                "pages": sum(c["pages"] for c in self.calls),
                "bytes": sum(c["bytes"] for c in self.calls),
                "chars": sum(c["chars"] for c in self.calls),
                "tool_chars": read_chars,
                "wall_seconds": round(time.monotonic() - self.started, 3),
            },
            **self.extra,
        }


class Client:
    def __init__(self, base_url, token=None):
        self.base = base_url.rstrip("/")
        self.token = token

    def request(self, method, path, body=None, data=None, content_type=None, timeout=300):
        headers = {}
        if self.token:
            headers["Authorization"] = "Bearer " + self.token
        if body is not None:
            data = json.dumps(body).encode("utf-8")
            content_type = "application/json"
        if content_type:
            headers["Content-Type"] = content_type
        req = urllib.request.Request(self.base + path, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read()
                status = resp.status
        except urllib.error.HTTPError as err:
            raw = err.read()
            raise ApiError(err.code, raw.decode("utf-8", "replace")) from None
        if not raw:
            return status, None
        try:
            return status, json.loads(raw)
        except ValueError:
            return status, raw.decode("utf-8", "replace")

    def login(self, email, password):
        _, body = self.request("POST", "/api/v1/auth/token", {"email": email, "password": password})
        self.token = body["accessToken"]

    def upload(self, project_id, path):
        boundary = uuid.uuid4().hex
        name = os.path.basename(path).replace('"', "")
        head = (f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name}\"\r\n"
                "Content-Type: video/mp4\r\n\r\n").encode("utf-8")
        with open(path, "rb") as handle:
            payload = head + handle.read() + f"\r\n--{boundary}--\r\n".encode("utf-8")
        _, body = self.request("POST", f"/api/v1/projects/{project_id}/files", data=payload,
                               content_type=f"multipart/form-data; boundary={boundary}", timeout=900)
        return body

    def tool(self, project_id, name, arguments):
        _, body = self.request("POST", "/api/v1/assistant/tool-call",
                               {"name": name, "arguments": arguments, "context": {"projectId": project_id}})
        return body


def write_json(out_dir, relative, value):
    path = os.path.join(out_dir, relative)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(value, handle, ensure_ascii=False, indent=1)
    return relative


def find_project(client, name):
    _, projects = client.request("GET", "/api/v1/projects")
    items = projects if isinstance(projects, list) else (projects or {}).get("items", [])
    for project in items:
        if project.get("name") == name:
            return project["id"]
    return None


def wait_settled(client, analysis_path, kinds, timeout_sec, poll_sec=3.0):
    deadline = time.monotonic() + timeout_sec
    while True:
        _, states = client.request("GET", analysis_path)
        kind_states = states["kinds"]
        pending = [k for k in kinds if kind_states.get(k, {}).get("state") not in SETTLED]
        if not pending or time.monotonic() > deadline:
            return states, pending
        time.sleep(poll_sec)


def timed(function):
    started = time.monotonic()
    try:
        return function(), time.monotonic() - started, None
    except ApiError as err:
        return None, time.monotonic() - started, err


def capture_tool(client, project_id, manifest, out_dir, label, name, arguments, paged):
    def fetch(cursor):
        args = dict(arguments)
        if cursor:
            args["cursor"] = cursor
        return unwrap_tool_result(client.tool(project_id, name, args))

    started = time.monotonic()
    try:
        pages = follow_pages(fetch) if paged else [fetch(None)]
    except ApiError as err:
        manifest.record(label, "", 0, [], time.monotonic() - started, "refused", f"HTTP {err.status}: {err.body[:500]}")
        manifest.calls[-1]["file"] = write_json(out_dir, f"tools/{label}.error.json", {"status": err.status, "body": err.body})
        return []
    seconds = time.monotonic() - started
    relative = write_json(out_dir, f"tools/{label}.json", {"tool": name, "arguments": arguments, "pages": pages})
    manifest.record(label, relative, len(pages), pages, seconds)
    return pages


def film_duration(raw):
    ends = []
    for kind in ("shots", "silence", "motion"):
        data = raw.get(kind)
        if isinstance(data, dict):
            for key in ("durationSec", "duration", "durationSeconds"):
                if isinstance(data.get(key), (int, float)):
                    ends.append(float(data[key]))
    return max(ends) if ends else DEFAULT_DURATION_SEC


def run(args):
    client = Client(args.base_url, args.token)
    if not client.token:
        client.login(args.email, args.password)
    manifest = Manifest()
    out_dir = args.out
    os.makedirs(out_dir, exist_ok=True)

    project_id = args.project
    if not project_id:
        project_id = find_project(client, args.create_project)
        if not project_id:
            _, created = client.request("POST", "/api/v1/projects", {"name": args.create_project})
            project_id = created["id"]
    uploaded = client.upload(project_id, args.file)
    file_id = uploaded["id"]
    media_ref = f"file:{file_id}"
    analysis = f"/api/v1/projects/{project_id}/media/{media_ref}/analysis"
    manifest.extra["project_id"] = project_id
    manifest.extra["media_ref"] = media_ref

    free = [k for k in args.kinds if k not in PAID_KINDS]
    requests = [("free", free, {})] if free else []
    if args.paid:
        if "transcript" in args.kinds:
            requests.append(("transcript", ["transcript"], {"language": args.language}))
        if "shot_captions" in args.kinds:
            requests.append(("shot_captions", ["shot_captions"], {"consent": True}))
    manifest.extra["paid_requested"] = bool(args.paid)

    manifest.extra["requests"] = []
    for label, kinds, extra in requests:
        record = {"label": label, "kinds": kinds}
        if label != "free":
            result, _, err = timed(lambda: client.request("POST", analysis + "/estimate", {"kinds": kinds, **extra})[1])
            record["estimate"] = result if err is None else {"status": err.status, "body": err.body}
            print(f"estimate {label}: {json.dumps(record['estimate'])[:400]}")
        result, _, err = timed(lambda: client.request("POST", analysis, {"kinds": kinds, **extra})[1])
        record["start"] = result if err is None else {"status": err.status, "body": err.body}
        manifest.extra["requests"].append(record)
        if err is None:
            states, pending = wait_settled(client, analysis, kinds, args.timeout)
            record["settled"] = {k: states["kinds"].get(k) for k in kinds}
            record["still_pending"] = pending
        else:
            print(f"request {label} refused: HTTP {err.status} {err.body[:300]}")

    states, _ = wait_settled(client, analysis, args.kinds, 0)
    write_json(out_dir, "states.json", states)
    manifest.extra["states"] = {k: v.get("state") for k, v in states["kinds"].items()}

    raw = {}
    for kind, state in states["kinds"].items():
        if state.get("state") != "ready":
            continue
        data, seconds, err = timed(lambda: client.request("GET", f"{analysis}/{kind}")[1])
        if err is not None:
            manifest.record(f"raw_{kind}", "", 0, [], seconds, "refused", f"HTTP {err.status}: {err.body[:300]}")
            continue
        raw[kind] = data
        relative = write_json(out_dir, f"raw/{kind}.json", data)
        manifest.record(f"raw_{kind}", relative, 1, [data], seconds)

    catalog_payload = client.request("GET", "/api/v1/assistant/tool-catalog")[1]
    entries = [t for t in catalog_payload["tools"] if t["name"] in READ_TOOLS]
    relative = write_json(out_dir, "tools/catalog.json", entries)
    manifest.record("tool_catalog", relative, 1, [entries], 0.0)

    for kind in TOOL_KINDS:
        capture_tool(client, project_id, manifest, out_dir, f"GetMediaAnalysis_{kind}", "GetMediaAnalysis",
                     {"mediaRef": media_ref, "kind": kind, "limit": PAGE_LIMIT}, True)
    duration = film_duration(raw)
    manifest.extra["duration_used_sec"] = duration
    capture_tool(client, project_id, manifest, out_dir, "ReadProjectTranscript", "ReadProjectTranscript",
                 {"mediaRef": media_ref, "fromSec": 0.0, "toSec": duration, "limit": PAGE_LIMIT}, True)
    capture_tool(client, project_id, manifest, out_dir, "GetMusicBeats", "GetMusicBeats", {"fileId": file_id}, False)
    if args.output_id:
        capture_tool(client, project_id, manifest, out_dir, "GetOutput", "GetOutput", {"outputId": args.output_id}, False)

    stored_without_tool = sorted(k for k in raw if k not in STORED_TO_TOOL_KIND and k != "transcript")
    manifest.extra["stored_kinds_without_read_tool"] = stored_without_tool
    write_json(out_dir, "manifest.json", manifest.to_dict())
    return manifest


def parse_args(argv):
    env = os.environ.get
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--base-url", default=env("ANALYSIS_EVAL_URL"))
    parser.add_argument("--email", default=env("ANALYSIS_EVAL_EMAIL"))
    parser.add_argument("--password", default=env("ANALYSIS_EVAL_PASSWORD"))
    parser.add_argument("--token", default=env("ANALYSIS_EVAL_TOKEN"))
    parser.add_argument("--project")
    parser.add_argument("--create-project")
    parser.add_argument("--file", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--kinds", type=lambda v: [k for k in v.split(",") if k], default=list(FREE_KINDS))
    parser.add_argument("--paid", action="store_true")
    parser.add_argument("--language", default="it")
    parser.add_argument("--output-id")
    parser.add_argument("--timeout", type=float, default=900.0)
    args = parser.parse_args(argv)
    if not args.base_url:
        parser.error("--base-url is required")
    if not args.token and not (args.email and args.password):
        parser.error("give --token or --email and --password")
    if bool(args.project) == bool(args.create_project):
        parser.error("give exactly one of --project or --create-project")
    return args


def main(argv=None):
    args = parse_args(argv if argv is not None else sys.argv[1:])
    try:
        manifest = run(args)
    except ApiError as err:
        print(f"request failed: HTTP {err.status} {err.body[:500]}", file=sys.stderr)
        return 1
    print(json.dumps(manifest.to_dict()["totals"]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
