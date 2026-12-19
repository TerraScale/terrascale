import argparse
import math
import os
from collections.abc import Sequence
from pathlib import Path
from urllib.parse import urlsplit

from .server import Session, serve


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(
        prog="terrascale-mcp", description="Bridge stdio to TerraScale MCP v2."
    )
    parser.add_argument(
        "--url",
        default=os.getenv("TERRASCALE_URL", "https://terrascale.tech"),
        help="Base URL (TERRASCALE_URL, default https://terrascale.tech)",
    )
    parser.add_argument(
        "--project-id",
        default=os.getenv("TERRASCALE_PROJECT_ID"),
        help="Initial project (TERRASCALE_PROJECT_ID)",
    )
    parser.add_argument(
        "--database",
        default=os.getenv("TERRASCALE_DATABASE"),
        help="Initial database (TERRASCALE_DATABASE)",
    )
    parser.add_argument(
        "--api-key-file",
        type=Path,
        help="Read credentials here before TERRASCALE_API_KEY or TERRASCALE_TOKEN",
    )
    parser.add_argument(
        "--state-file",
        type=Path,
        default=os.getenv(
            "TERRASCALE_MCP_STATE_FILE", "~/.config/terrascale/mcp-session.json"
        ),
        help="Session path (TERRASCALE_MCP_STATE_FILE)",
    )
    parser.add_argument(
        "--timeout",
        type=float,
        default=os.getenv("TERRASCALE_MCP_TIMEOUT", "30"),
        help="HTTP timeout in seconds (default 30)",
    )
    args = parser.parse_args(argv)
    if not math.isfinite(args.timeout) or args.timeout <= 0:
        parser.error("Expected a positive finite timeout")
    try:
        url = args.url.strip().rstrip("/")
        parsed = urlsplit(url)
        if (
            parsed.scheme not in ("http", "https")
            or not parsed.hostname
            or parsed.username is not None
            or parsed.query
            or parsed.fragment
        ):
            parser.error(
                "Expected an HTTP(S) base URL without credentials, query or fragment"
            )
        api_key = (os.getenv("TERRASCALE_API_KEY") or "").strip()
        session_token = (os.getenv("TERRASCALE_TOKEN") or "").strip()
        if api_key and session_token and not args.api_key_file:
            parser.error("Set TERRASCALE_API_KEY or TERRASCALE_TOKEN, not both")
        token = api_key or session_token or None
        if args.api_key_file:
            token = args.api_key_file.expanduser().read_text(encoding="utf-8").strip()
            if not token:
                parser.error("Empty API key file")
        session = Session(
            url, args.state_file.expanduser(), token, args.project_id, args.database
        )
    except (OSError, ValueError) as exc:
        parser.error(f"Cannot load configuration or session ({type(exc).__name__})")
    serve(session, args.timeout)
    return 0
