---
layout: home

hero:
  name: TerraScale
  text: Documents and SQL in one database
  tagline: Schemaless speed, real foreign keys, FTS5 search, ACID transactions and realtime streams, with auth, files, webhooks and billing in one binary on terrascale.tech.
  image:
    light: /logo-terrascale-black.svg
    dark: /logo-terrascale-white.svg
    alt: TerraScale
  actions:
    - theme: brand
      text: Quickstart
      link: /quickstart
    - theme: alt
      text: Query API
      link: /querying
    - theme: alt
      text: SDKs
      link: /sdk-typescript

features:
  - icon: 🧬
    title: Hybrid Document + SQL Engine
    details: Every collection picks Schemaless, Schema or Hybrid mode. Typed snake_case fields become real SQLite columns with min, max, length and allowed-value constraints; everything else stays flexible JSON.
    link: /data-model
    linkText: Data model
  - icon: 🔗
    title: Real Foreign Keys & Relations
    details: Ref fields compile to SQLite FOREIGN KEY constraints with Restrict, Cascade or SetNull. Add relations at any time and include belongsTo and hasMany in one query.
    link: /querying#relations
    linkText: Relations
  - icon: ⚡
    title: FTS5 Search & ACID Transactions
    details: BM25-ranked full-text search on every collection, plus multi-collection transactions that commit atomically or roll back entirely.
    link: /querying#full-text-search
    linkText: Search & transactions
  - icon: 📡
    title: Realtime & Webhooks
    details: Stream inserts, updates and deletes over Server-Sent Events with resumable cursors, or receive HMAC-signed webhooks for documents, files, backups and billing.
    link: /realtime
    linkText: Realtime
  - icon: 🌍
    title: Multi-Region & Tiered Storage
    details: Millions of SQLite databases per node, active-active replication with read-your-writes bookmarks, Zstd-compressed S3 cold tiering, backups and point-in-time restore.
    link: /architecture
    linkText: Architecture
  - icon: 🛡️
    title: Auth, Files, Billing & Analytics
    details: Sessions, project API keys, OAuth/OIDC with consent, SHA-256 verified file buckets, per-project analytics and Stripe plans from $0 to $99/mo.
    link: /auth-and-billing
    linkText: Platform
---
