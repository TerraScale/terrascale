---
layout: home

hero:
  name: TerraScale
  text: Documents and SQL in one database
  tagline: Schemaless speed, real foreign keys, FTS5 search and ACID transactions, with auth, files and billing on one unified terrascale.tech platform.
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
    details: Every collection picks Schemaless, Schema or Hybrid mode. Typed fields become real SQLite columns, everything else stays flexible JSON.
    link: /data-model
    linkText: Data model
  - icon: 🔗
    title: Real Foreign Keys & Relations
    details: Ref fields compile to SQLite FOREIGN KEY constraints with Restrict, Cascade or SetNull. Include belongsTo and hasMany relations in one query.
    link: /querying#relations
    linkText: Relations
  - icon: ⚡
    title: FTS5 Search & ACID Transactions
    details: BM25-ranked full-text search on every collection, plus multi-collection transactions that commit atomically or roll back entirely.
    link: /querying#full-text-search
    linkText: Search & transactions
  - icon: 🛡️
    title: Auth + Files + Billing
    details: Email and password sessions, project-scoped API keys, SHA-256 verified file buckets and Stripe billing, all on terrascale.tech.
    link: /auth-and-billing
    linkText: Platform
---
