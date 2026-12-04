#!/usr/bin/env python3
"""Export run bundles for cut_audit.py from the local staging stack. Read-only: SELECTs and object GETs only.

    python3 export_runs.py --runs runs.json --out-dir bundles/

`runs.json` is a list (or an object of objects) with `film` and `executionId` for each run to export. Only those
executions are read. Storage credentials are read from the local stack env file and are never printed.
"""
from __future__ import annotations

import argparse
import datetime
import hashlib
import hmac
import json
import os
import re
import subprocess
import sys
import urllib.parse
import urllib.request
import uuid

STACK_ENV = os.path.expanduser("~/.config/reelbolt/local-staging.stack.env")
PG = ["docker", "exec", "-i", "reelbolt-local-staging-postgres-1", "psql", "-U", "postgres", "-d", "reelforge", "-qAt"]
COMMAND_TAGS = ("SET", "BEGIN", "COMMIT", "RESET")
SAFE_NAME = re.compile(r"^[A-Za-z0-9._-]+$")


def safe_name(name):
    """A file stem that cannot leave the output directory."""
    if not isinstance(name, str) or not SAFE_NAME.match(name) or name in (".", ".."):
        raise ValueError(f"unsafe film name: {name!r}")
    return name


def safe_path(out_dir, filename):
    root = os.path.realpath(out_dir)
    path = os.path.realpath(os.path.join(root, filename))
    if os.path.dirname(path) != root:
        raise ValueError("path leaves the output directory")
    return path

GARAGE = "reelbolt-local-staging-garage-1"
REGION = "garage"


def _env():
    out = {}
    with open(STACK_ENV, encoding="utf-8") as f:
        for line in f:
            if "=" in line and not line.lstrip().startswith("#"):
                k, v = line.rstrip("\n").split("=", 1)
                out[k] = v.strip().strip('"')
    return out


def json_payload(text):
    """The psql output without the leading command tags (such as SET) it prints before the result."""
    lines = text.strip().splitlines()
    while lines and re.fullmatch(r"[A-Z][A-Z ]*", lines[0].strip()) and lines[0].strip() in COMMAND_TAGS:
        lines.pop(0)
    return "\n".join(lines).strip()


def _sql(query):
    p = subprocess.run(PG, input="SET default_transaction_read_only = on;\n" + query, env={**os.environ, "PGOPTIONS": "-c default_transaction_read_only=on"}, capture_output=True, text=True, check=True)
    return json_payload(p.stdout)


def _endpoint():
    ip = subprocess.run(["docker", "inspect", GARAGE, "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}"],
                        capture_output=True, text=True, check=True).stdout.strip()
    return f"http://{ip}:3900"


def _sign(key, msg):
    return hmac.new(key, msg.encode(), hashlib.sha256).digest()


def s3_get(env, endpoint, bucket, key):
    host = endpoint.split("//", 1)[1]
    path = "/" + bucket + "/" + urllib.parse.quote(key, safe="/")
    now = datetime.datetime.now(datetime.timezone.utc)
    amz, day = now.strftime("%Y%m%dT%H%M%SZ"), now.strftime("%Y%m%d")
    payload = hashlib.sha256(b"").hexdigest()
    headers = f"host:{host}\nx-amz-content-sha256:{payload}\nx-amz-date:{amz}\n"
    signed = "host;x-amz-content-sha256;x-amz-date"
    canonical = f"GET\n{path}\n\n{headers}\n{signed}\n{payload}"
    scope = f"{day}/{REGION}/s3/aws4_request"
    to_sign = f"AWS4-HMAC-SHA256\n{amz}\n{scope}\n{hashlib.sha256(canonical.encode()).hexdigest()}"
    k = _sign(_sign(_sign(_sign(("AWS4" + env["MINIO_SECRET_KEY"]).encode(), day), REGION), "s3"), "aws4_request")
    sig = hmac.new(k, to_sign.encode(), hashlib.sha256).hexdigest()
    req = urllib.request.Request(endpoint + path, headers={
        "x-amz-date": amz, "x-amz-content-sha256": payload,
        "Authorization": f"AWS4-HMAC-SHA256 Credential={env['MINIO_ACCESS_KEY']}/{scope}, SignedHeaders={signed}, Signature={sig}"})
    with urllib.request.urlopen(req, timeout=60) as r:
        return json.loads(r.read().decode("utf-8"))


def export_one(env, endpoint, film, run_id, execution_id):
    execution_id = str(uuid.UUID(str(execution_id)))
    """One run's bundle: the LAST completed compile pass (the film a run delivers) and the editor output that pass consumed."""
    rows = _sql(f"""select json_agg(t) from (
      select ws.step_order as step_order, ws.step_type as step_type, r.id as result_id, r.completed_at as completed_at,
             r.output_json as output, r.artifact_storage_key as artifact_key, r.timeline_storage_key as timeline_key,
             ws.video_compile_config_json as compile_config
      from workflow_step_results r join workflow_steps ws on ws.id = r.workflow_step_id
      where r.workflow_execution_id = '{execution_id}'::uuid and r.status = 'Completed' and r.superseded_at is null
        and r.completed_at is not null
      order by r.completed_at) t""")
    steps = json.loads(rows or "[]") or []
    request = _sql(f"select coalesce(user_request,'') || E'\\n' || coalesce(run_brief_json::text,'') from workflow_executions where id = '{execution_id}'::uuid")
    analyze = [s for s in steps if s["step_type"] == "VideoAnalyze"]
    compile_ = [s for s in steps if s["step_type"] == "VideoCompile"]
    if not analyze or not compile_:
        raise SystemExit(f"{film}: no completed VideoAnalyze/VideoCompile step")
    an, cp = analyze[-1], compile_[-1]
    decision_step = ((cp.get("compile_config") or {}).get("decision") or {}).get("stepOrder")
    editor = None
    for s in steps:
        if (s["step_type"] == "Agent" and s["completed_at"] < cp["completed_at"] and isinstance(s.get("output"), dict)
                and isinstance(s["output"].get("keep"), list) and (decision_step is None or s["step_order"] == decision_step)):
            editor = s["output"]["keep"]
    bucket = env.get("MINIO_BUCKET", "reelforge")
    return {"film": film, "runId": run_id, "executionId": execution_id, "request": request,
            "passes": {"compile": len(compile_), "editor": len([s for s in steps if s["step_type"] == "Agent" and s["step_order"] == decision_step])},
            "editorStepOrder": decision_step,
            "editorKeep": editor, "compileOutput": cp["output"],
            "analysis": s3_get(env, endpoint, bucket, an["artifact_key"]),
            "edl": s3_get(env, endpoint, bucket, cp["artifact_key"]),
            "timeline": s3_get(env, endpoint, bucket, cp["timeline_key"]) if cp.get("timeline_key") else None}


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--runs", required=True)
    ap.add_argument("--out-dir", required=True)
    a = ap.parse_args(argv)
    with open(a.runs, encoding="utf-8") as f:
        runs = json.load(f)
    runs = list(runs.values()) if isinstance(runs, dict) else runs
    env, endpoint = _env(), _endpoint()
    os.makedirs(a.out_dir, exist_ok=True)
    for r in runs:
        b = export_one(env, endpoint, r["film"], r.get("runId"), r["executionId"])
        with open(safe_path(a.out_dir, safe_name(r["film"]) + ".bundle.json"), "w", encoding="utf-8") as f:
            json.dump(b, f)
        print(r["film"], "exported")
    return 0


if __name__ == "__main__":
    sys.exit(main())
