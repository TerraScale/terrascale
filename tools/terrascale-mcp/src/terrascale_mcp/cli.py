from __future__ import annotations

import argparse
import sys
from collections.abc import Sequence

from .config import TerraScaleMcpConfig
from .server import create_server


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="terrascale-mcp",
        description="Local stdio MCP server scoped to a TerraScale database and/or project.",
    )
    parser.add_argument("--url", help="Trusted TerraScale base URL (or set TERRASCALE_URL).")
    parser.add_argument(
        "--database",
        help="Optional TerraScale database name for document/collection tools (or set TERRASCALE_DATABASE). Required unless --project-id is set.",
    )
    parser.add_argument(
        "--project-id",
        help="Optional TerraScale project ID for project/tenant tools (or set TERRASCALE_PROJECT_ID). Required unless --database is set.",
    )
    parser.add_argument("--api-key", help="Explicit TerraScale API key (prefer --api-key-file or TERRASCALE_API_KEY).")
    parser.add_argument("--api-key-file", help="Path to a file containing the TerraScale API key (or set TERRASCALE_API_KEY).")
    parser.add_argument(
        "--allow-writes",
        action="store_true",
        default=None,
        help="Explicitly enable bounded document write tools (default is strictly read-only).",
    )
    parser.add_argument(
        "--allow-provisioning",
        action="store_true",
        default=None,
        help="Explicitly enable idempotent tenant and tenant database provisioning tools (or set TERRASCALE_MCP_ALLOW_PROVISIONING; default is disabled).",
    )
    parser.add_argument(
        "--allowed-collections",
        help="Optional comma-separated collection allowlist (or set TERRASCALE_MCP_ALLOWED_COLLECTIONS).",
    )
    parser.add_argument("--max-query-limit", type=int, help="Maximum items returned per query, search, tenant, or directory page (1-100).")
    parser.add_argument("--max-batch-ids", type=int, help="Maximum document IDs per get_documents call (1-100).")
    parser.add_argument("--max-bulk-write", type=int, help="Maximum documents per bulk_insert_documents call (1-100).")
    parser.add_argument("--max-output-bytes", type=int, help="Maximum UTF-8 bytes per tool response (1024-262144).")
    parser.add_argument("--timeout", type=float, help="HTTP request timeout in seconds (0.5-60).")
    parser.add_argument("--etag-cache-size", type=int, help="Maximum cached ETag read entries (0-1024).")
    parser.add_argument(
        "--no-forward-bookmarks",
        action="store_true",
        help="Disable X-TerraScale-Bookmark forwarding on reads.",
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        config = TerraScaleMcpConfig.from_env_and_args(
            url=args.url,
            database=args.database,
            project_id=args.project_id,
            api_key=args.api_key,
            api_key_file=args.api_key_file,
            allow_writes=True if args.allow_writes else None,
            allow_provisioning=True if args.allow_provisioning else None,
            allowed_collections=args.allowed_collections,
            max_query_limit=args.max_query_limit,
            max_batch_ids=args.max_batch_ids,
            max_bulk_write=args.max_bulk_write,
            max_output_bytes=args.max_output_bytes,
            timeout=args.timeout,
            etag_cache_size=args.etag_cache_size,
            forward_bookmarks=False if args.no_forward_bookmarks else None,
        )
    except ValueError as exc:
        print(f"terrascale-mcp configuration error: {exc}", file=sys.stderr)
        return 2

    server = create_server(config)
    server.run(transport="stdio")
    return 0
