import argparse
import base64
import hashlib
import http.client
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import time
from urllib.parse import urlsplit

parser = argparse.ArgumentParser()
parser.add_argument("modules", nargs="+", metavar="language=path.wasm")
parser.add_argument("--port", type=int, default=49500)
parser.add_argument("--server", type=Path, default=Path.home() / ".cache/tsx/green/server/TerraScale.Server")
parser.add_argument("--full", action="store_true")
parser.add_argument("--services", action="store_true")
parser.add_argument("--probe", metavar="LANGUAGE")
parser.add_argument("--cases", type=Path, default=Path(__file__).with_name("cases.json"))
args = parser.parse_args()
cases = json.loads(args.cases.read_text())
if args.full:
    sys.dont_write_bytecode = True
    import full
else:
    cases = [case for case in cases if not case.get("suite") or args.services and case["suite"] == "services"]
key = "ts_key_" + secrets.token_hex(32)


def request(method, path, body=None, host=None, extra=None):
    headers = {"Host": host} if host else {"Authorization": "Bearer " + key}
    if isinstance(body, dict):
        body = json.dumps(body)
        headers["Content-Type"] = "application/json"
    elif body is not None:
        headers["Content-Type"] = "application/octet-stream"
    if extra is not None:
        headers.update(extra)
    connection = http.client.HTTPConnection("127.0.0.1", args.port, timeout=60)
    try:
        connection.request(method, path, body, headers)
        response = connection.getresponse()
        data = response.read()
        if host:
            return (response.status, data, response.headers) if extra is not None else (response.status, data)
        if not 200 <= response.status < 300:
            if path.endswith("/releases") and response.status == 400:
                print("Manifest rejected", json.loads(data).get("message", "invalid manifest"))
            raise RuntimeError(f"{method} {path} returned {response.status}")
        return json.loads(data) if data else None
    finally:
        connection.close()


def provision_secrets(path):
    with tempfile.TemporaryDirectory() as directory:
        def openssl(*args):
            return subprocess.check_output(["openssl", *args], cwd=directory, stderr=subprocess.DEVNULL)
        openssl("req", "-newkey", "rsa:2048", "-x509", "-nodes", "-days", "1", "-subj", "/CN=local-probe",
                "-keyout", "key.pem", "-out", "cert.pem")
        pfx = openssl("pkcs12", "-export", "-in", "cert.pem", "-inkey", "key.pem", "-passout", "pass:")
        request("PUT", path + "/secrets/PROBE_CERT", {"kind": "pkcs12", "value": base64.b64encode(pfx).decode()})
        request("PUT", path + "/secrets/PROBE_TEXT", {"kind": "text", "value": secrets.token_hex(32)})


def deploy(name, wasm, probe=False):
    path = "/projects/00000000000000000000000101/apps/" + name
    digest = hashlib.sha256(wasm).hexdigest()
    if request("POST", path + "/blobs/missing", {"digests": [digest]})["missing"]:
        request("PUT", path + "/blobs/" + digest, wasm)
    manifest = {"abi": 2, "name": name, "component": "app.wasm"}
    root = "/projects/00000000000000000000000101"
    request("POST", root + "/databases", {"name": name})
    request("POST", root + "/databases/" + name + "/collections", {"name": "notes"})
    request("POST", root + "/buckets", {"name": name})
    manifest["databases"] = {"main": {"name": name, "access": "write"}}
    manifest["buckets"] = {"files": {"name": name, "access": "write"}}
    if name == "sdkcallee" or b"\x0bhandle_tool\x00" in wasm:
        manifest["exposes"] = ["handle_tool"]
    assets = full.configure(request, path, manifest, wasm) if args.full else []
    release = request("POST", path + "/releases", {"manifest": manifest, "module": digest, "assets": assets})
    if probe:
        provision_secrets(path)
    return urlsplit(release["url"]).netloc


def strict(schema):
    if isinstance(schema, list):
        return [strict(item) for item in schema]
    if not isinstance(schema, dict):
        return schema
    result = {key: strict(value) for key, value in schema.items()}
    if "properties" in schema:
        result["additionalProperties"] = False
    return result


def run():
    failures = 0
    if args.full:
        full.theme(request)
        for module in args.modules:
            wasm = Path(module.split("=", 1)[1]).read_bytes()
            if b"\x0bhandle_tool\x00" in wasm:
                deploy("sdkcallee", wasm)
                break
    print("language bytes deploy_ms", *(case["path"] for case in cases))
    for index, module in enumerate(args.modules):
        language, path = module.split("=", 1)
        wasm = Path(path).read_bytes()
        if language == args.probe and not args.full:
            deploy("sdkcallee", wasm)
        start = time.monotonic()
        try:
            host = deploy("sdkcheck" + str(index), wasm, args.full or language == args.probe)
        except RuntimeError as error:
            print(language, "deployment failed", error)
            failures += 1
            continue
        elapsed = round(1000 * (time.monotonic() - start))
        results = []
        if args.full:
            operations = full.Operations(request, host, strict)
        for case in cases:
            if "hostOperation" in case:
                status, passed = operations.check(case)
            elif args.full:
                status, passed = full.perform(request, host, case, "sdkcheck" + str(index))
            else:
                status, data = request(case["method"], case["path"], host=host)
                passed = status == case["status"] and data == case["body"].encode()
            if not passed:
                print(language, case["path"], "failed", status)
            failures += not passed
            results.append("PASS" if passed else f"FAIL({status})")
        print(language, len(wasm), elapsed, *results)
        if language == args.probe:
            status, raw = request("GET", "/probe", host=host)
            if status != 200:
                raise RuntimeError(f"Probe returned {status}")
            spec = json.loads(Path(__file__).parents[1].joinpath("host.json").read_text())
            answers = json.loads(raw)
            if [(m, op) for m, op, _ in answers] != [(s["module"], s["op"]) for s in spec]:
                raise RuntimeError("Probe operation list differs from host.json")
            from jsonschema import Draft202012Validator
            for (module, operation, outcome), entry in zip(answers, spec):
                expected = entry.get("expectedError", "success")
                actual = outcome.get("code", "success")
                failures += actual != expected
                print(module, operation, actual)
                if "result" in outcome:
                    validator = Draft202012Validator(strict(entry["output"]))
                    for error in validator.iter_errors(outcome["result"]):
                        failures += 1
                        print("Schema mismatch", error.json_path, error.validator, error.validator_value)
                    if outcome["bytes"] and "x-body" not in entry["output"]:
                        failures += 1
                        print("Unexpected binary body")
    return int(failures > 0)


with tempfile.TemporaryDirectory() as data, tempfile.TemporaryFile() as server_log:
    env = dict(os.environ, TS_LOCAL_KEY=key, DOTNET_gcServer="0")
    if not env.get("DOTNET_ROOT"):
        runtimes = subprocess.check_output(["dotnet", "--list-runtimes"], text=True)
        runtime = [line for line in runtimes.splitlines() if line.startswith("Microsoft.NETCore.App ")][-1]
        env["DOTNET_ROOT"] = str(Path(runtime.split("[")[-1].rstrip("]")).parents[1])
    server = subprocess.Popen([args.server.resolve(), "local", "--port", str(args.port), "--data", data],
                              cwd=args.server.resolve().parent, env=env, stdout=server_log,
                              stderr=subprocess.STDOUT)
    try:
        for _ in range(450):
            if server.poll() is not None:
                server_log.seek(0)
                output = server_log.read().decode(errors="replace").replace(key, "[key]")
                lines = [line for line in output.splitlines() if line.strip() and not line.startswith("   at ")]
                raise RuntimeError(f"Local server exited during startup with code {server.returncode}\n" + "\n".join(lines[-15:]))
            try:
                if request("GET", "/ready", host="127.0.0.1")[0] == 200:
                    break
            except OSError:
                pass
            time.sleep(0.1)
        else:
            raise TimeoutError("Local server did not become ready")
        raise SystemExit(run())
    finally:
        server.terminate()
        try:
            server.wait(10)
        except subprocess.TimeoutExpired:
            server.kill()
            server.wait()
