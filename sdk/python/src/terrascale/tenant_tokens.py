from __future__ import annotations

import base64
import hashlib
import hmac
import json
import math
import re
import time
from collections.abc import Callable, Sequence

from .errors import TerraScaleError

TENANT_TOKEN_PREFIX = "ts_tt_"
TENANT_TOKEN_DEFAULT_SECONDS = 900
TENANT_TOKEN_MAX_SECONDS = 3600

_ALLOWED = ("db:read", "db:write", "db:admin", "live:subscribe")
_TENANT_ID = re.compile(r"^[0-9a-f]{32}$")


def _b64url(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode("ascii")


def _invalid(message: str) -> TerraScaleError:
    return TerraScaleError("invalid", "validation_error", message)


class TenantTokenMinter:
    __slots__ = ("_default_scopes", "_now", "_signing_key", "key_id", "project_id")

    def __init__(
        self,
        api_key_secret: str,
        key_id: str,
        project_id: str,
        *,
        default_scopes: Sequence[str] = ("db:read", "db:write"),
        now: Callable[[], float] = time.time,
    ) -> None:
        if not api_key_secret.startswith("ts_key_") or not key_id or not project_id:
            raise _invalid("A tenant token minter needs the ts_key_ secret, its key id and its project id.")
        self.key_id = key_id
        self.project_id = project_id
        self._default_scopes = tuple(default_scopes)
        self._now = now
        self._signing_key = hmac.new(api_key_secret.encode("utf-8"), b"terrascale:tenant-token:v1", hashlib.sha256).digest()

    def __repr__(self) -> str:
        return f"TenantTokenMinter(key_id={self.key_id!r}, project_id={self.project_id!r})"

    def mint(self, tenant_id: str, scopes: Sequence[str] | None = None, lifetime_seconds: float = TENANT_TOKEN_DEFAULT_SECONDS) -> str:
        if not _TENANT_ID.match(tenant_id):
            raise _invalid("tenant_id must be a 32-character tenant id.")
        chosen = list(dict.fromkeys(scopes if scopes is not None else self._default_scopes))
        if not chosen or any(scope not in _ALLOWED for scope in chosen):
            raise _invalid("Tenant tokens carry only db:read, db:write, db:admin and live:subscribe.")
        lifetime = math.ceil(lifetime_seconds)
        if lifetime < 1 or lifetime > TENANT_TOKEN_MAX_SECONDS:
            raise _invalid(f"lifetime_seconds must be between 1 and {TENANT_TOKEN_MAX_SECONDS}.")
        iat = int(self._now())
        payload = {"v": 1, "k": self.key_id, "p": self.project_id, "t": tenant_id, "s": ",".join(chosen), "iat": iat, "exp": iat + lifetime}
        signed = TENANT_TOKEN_PREFIX + _b64url(json.dumps(payload, separators=(",", ":")).encode("utf-8"))
        signature = hmac.new(self._signing_key, signed.encode("ascii"), hashlib.sha256).digest()
        return f"{signed}.{_b64url(signature)}"
