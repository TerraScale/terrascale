import hashlib
import json
import secrets
import time
from pathlib import Path
from jsonschema import Draft202012Validator


def asset(request, base, path, content):
    digest = hashlib.sha256(content).hexdigest()
    request("PUT", base + "/blobs/" + digest, content)
    return {"path": path, "sha256": digest, "bytes": len(content), "contentType": "text/plain"}


def configure(request, path, manifest, wasm):
    manifest.update(instances="long-lived", assets={"directory": "public", "path": "/static"},
                    sharedAssets=[{"bundle": "theme", "path": "/shared-assets"}])
    if b"\x0dbefore_upload\x00" in wasm:
        manifest["uploads"] = [{"path": "/upload", "bucket": "files", "prefix": "demo/",
                                "maxBytes": 4096, "access": "authorize"}]
    return [asset(request, path, "demo.txt", b"static")]


def theme(request):
    base = "/projects/00000000000000000000000101/asset-bundles/theme"
    request("POST", base + "/versions", {"assets": [asset(request, base, "theme.css", b"body{}")]})


def perform(request, host, case, app):
    headers = case.get("headers", {}).copy()
    if "spanOutcome" in case:
        trace_id = secrets.token_hex(16)
        headers["traceparent"] = f"00-{trace_id}-{secrets.token_hex(8)}-01"
        request("POST", "/host/ts_telemetry/captureError",
                {"op": "captureError", "type": "Probe", "message": "retain timing trace"}, host, headers)
    body = case.get("request", "").encode() or None
    if case.get("multipart"):
        headers["Content-Type"] = "multipart/form-data; boundary=demo"
        body = (b'--demo\r\nContent-Disposition: form-data; name="document"; filename="demo.txt"\r\n'
                b'Content-Type: text/plain\r\n\r\nhello\r\n--demo--\r\n')
    status, raw, response_headers = request(case["method"], case["path"], body, host, headers)
    expected = case["body"].encode()
    matches = raw.endswith(expected) if case.get("endsWith") else raw == expected
    for key, value in case.get("responseHeaders", {}).items():
        matches &= response_headers.get(key) == value
    if "spanOutcome" in case and matches:
        path = f"/projects/00000000000000000000000101/apps/{app}/traces/{trace_id}"
        for attempt in range(5):
            try:
                rows = request("GET", path)["waterfall"]
                parents = {row["id"] for row in rows if row["service"] == "runtime" and row["operation"] == "guest_run"}
                steps = [row for row in rows if row["service"] == "guest" and row["parentId"] in parents]
                if steps:
                    matches = any(row["outcome"] == case["spanOutcome"] for row in steps)
                    break
                if attempt == 4:
                    return status, False
                time.sleep(0.05)
            except RuntimeError as error:
                if "returned 404" not in str(error) or attempt == 4:
                    return status, False
                time.sleep(0.05)
    return status, status == case["status"] and matches


class Operations:
    def __init__(self, request, host, strict):
        self.request = request
        self.host = host
        self.strict = strict
        self.spec = {(s["module"], s["op"]): s for s in json.loads(Path(__file__).parents[1].joinpath("host.json").read_text())}
        self.messages = []
        self.job = None

    def check(self, case):
        module, op = case["hostOperation"]
        if case.get("integerRoundTrip"):
            target = {"collection": "notes", "id": "00000000000000000000000077"}
            expected = 9007199254740993
            for operation in ("upsert", "get", "delete"):
                meta = dict(target, op=operation)
                if operation == "upsert":
                    meta["data"] = {"integer": expected}
                status, raw, _ = self.request("POST", "/host/ts_db/" + operation, meta, self.host, {})
                if status != 200:
                    return status, False
                result = json.loads(raw).get("result")
                if operation != "delete":
                    value = (result or {}).get("data", {}).get("integer")
                    if type(value) is not int or value != expected:
                        return status, False
            return status, True
        entry = self.spec[module, op]
        meta = dict(entry["example"], op=op)
        headers = {}
        if "x-body" in entry["input"]:
            headers["X-Probe-Body"] = '<root><note Id="note">hello</note></root>' if op == "signXml" else "abc"
        if module == "ts_jobs" and op != "schedule":
            meta["id"] = self.job
        if module == "ts_queues" and op not in ("send", "receive"):
            if not self.messages:
                return 0, False
            message = self.messages.pop()
            meta.update(id=message["id"], lease=message["lease"])
        if not Draft202012Validator(self.strict(entry["input"])).is_valid(meta):
            return 0, False
        for _ in range(4 if op == "send" else 1):
            status, raw, _ = self.request("POST", case["path"], meta, self.host, headers)
            if status != 200:
                return status, False
            try:
                outcome = json.loads(raw)
            except ValueError:
                return status, False
            if not isinstance(outcome, dict):
                return status, False
            if "expectedError" in entry:
                return status, outcome.get("code") == entry["expectedError"]
            if "result" not in outcome or "code" in outcome:
                return status, False
            result = outcome["result"]
            if op == "span" and result != {"accepted": True}:
                return status, False
            if not Draft202012Validator(self.strict(entry["output"])).is_valid(result):
                return status, False
            if "x-body" in entry["output"] and op != "call":
                if not isinstance(outcome.get("bytes"), int) or outcome["bytes"] <= 0:
                    return status, False
            if op == "receive":
                self.messages = result["messages"]
            if op == "schedule":
                self.job = result["id"]
            if module == "ts_secrets" and result.get("value") != "[redacted]":
                return status, False
            if op == "call" and result["result"] != meta["payload"]:
                return status, False
        return status, True
