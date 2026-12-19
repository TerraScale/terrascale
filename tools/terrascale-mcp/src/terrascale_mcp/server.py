import json
import sys
from pathlib import Path
from tempfile import NamedTemporaryFile

import httpx

PROJECT = "X-TerraScale-Project"
DATABASE = "X-TerraScale-Database"


def obj(value):
    return value if isinstance(value, dict) else {}


class Session:
    def __init__(self, url: str, path: Path, credential, project, database):
        self.url = url
        self.path = path
        self.credential = credential
        try:
            saved = obj(json.loads(path.read_bytes()))
        except FileNotFoundError:
            saved = {}
        if saved.get("url") != url:
            saved = {}
        self.token = saved.get("token")
        self.version = "2026-07-28"
        self.project = project or saved.get("projectId")
        self.database = database or (
            saved.get("database") if self.project == saved.get("projectId") else None
        )

    def headers(self, method, name):
        headers = {"Mcp-Method": method}
        if method != "initialize":
            headers["MCP-Protocol-Version"] = self.version
        if name:
            headers["Mcp-Name"] = name
        if token := self.credential or self.token:
            headers["Authorization"] = f"Bearer {token}"
        if self.project:
            headers[PROJECT] = self.project
        if self.database:
            headers[DATABASE] = self.database
        return headers

    def save(self):
        state = {
            "url": self.url,
            "token": self.token,
            "projectId": self.project,
            "database": self.database,
        }
        self.path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        with NamedTemporaryFile(dir=self.path.parent, delete=False) as temp:
            pending = Path(temp.name)
            try:
                temp.write(json.dumps(state).encode())
                temp.close()
                pending.replace(self.path)
            finally:
                pending.unlink(missing_ok=True)

    def update(self, name, result):
        if result.get("isError") or name not in ("login", "sign_out", "use_context"):
            return
        if name == "sign_out":
            self.token = self.project = self.database = None
            if (
                self.path.exists()
                and obj(json.loads(self.path.read_bytes())).get("url") == self.url
            ):
                self.path.unlink()
            return
        data = obj(result.get("structuredContent"))
        if not data and result.get("content"):
            try:
                data = obj(json.loads(result["content"][0]["text"]))
            except (KeyError, TypeError, ValueError):
                return
        if name == "login":
            token = data.get("token")
            if not isinstance(token, str) or not token:
                return
            self.token = token
        else:
            headers = obj(data.get("headers"))
            project = (
                headers.get(PROJECT)
                or data.get("projectId")
                or obj(data.get("project")).get("id")
            )
            database = headers.get(DATABASE) or data.get("database")
            if isinstance(database, dict):
                database = database.get("name")
            if not isinstance(project, str) or not project:
                return
            self.project = project
            self.database = database
        self.save()


def error(request_id, code, message):
    return {
        "jsonrpc": "2.0",
        "id": request_id,
        "error": {"code": code, "message": message},
    }


def forward(client, session, line):
    try:
        request = obj(json.loads(line))
    except ValueError:
        return error(None, -32700, "Parse error")
    method = request.get("method")
    if not isinstance(method, str) or not method:
        return error(None, -32600, "Invalid Request")
    notification = "id" not in request and method.startswith("notifications/")
    request_id = request.get("id")
    name = obj(request.get("params")).get("name") if method == "tools/call" else None
    try:
        response = client.post(
            session.url + "/mcp", headers=session.headers(method, name), content=line
        )
        if notification:
            return None
        reply = obj(response.json())
        if reply.get("jsonrpc") != "2.0" or not ("result" in reply or "error" in reply):
            return error(request_id, -32000, "Invalid MCP response")
    except (httpx.HTTPError, httpx.InvalidURL, ValueError, TypeError, OSError):
        if notification:
            return None
        return error(request_id, -32000, "MCP request failed")
    if response.is_success and reply.get("id") == request_id and "error" not in reply:
        negotiated = obj(reply.get("result")).get("protocolVersion")
        if method == "initialize" and isinstance(negotiated, str):
            session.version = negotiated
        try:
            session.update(name, obj(reply.get("result")))
        except (OSError, ValueError):
            print("Could not persist the TerraScale session", file=sys.stderr)
    return reply


def serve(session: Session, timeout: float):
    with httpx.Client(
        timeout=timeout, headers={"Content-Type": "application/json"}
    ) as client:
        for line in sys.stdin.buffer:
            if line.strip():
                reply = forward(client, session, line)
                if reply is not None:
                    print(json.dumps(reply, separators=(",", ":")), flush=True)
