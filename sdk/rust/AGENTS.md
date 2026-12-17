# TerraScale Rust SDK (`sdk/rust/`)

Extends root `AGENTS.md`.
- **Panic-free & safe**: `unsafe_code` forbidden, no `unwrap`/`expect`/`panic!` in library code, `SdkResult<T>` everywhere, zero comments, `<= 800` lines/file.
- **Build speed**: no `doctest`, `build.rs`, or extra proc-macro deps; keep lean dep list and `.cargo/config.toml` profiles.
- **Verify**: `cargo test && cargo clippy --all-targets -- -D warnings` + root `bash scripts/verify.sh --e2e`.
