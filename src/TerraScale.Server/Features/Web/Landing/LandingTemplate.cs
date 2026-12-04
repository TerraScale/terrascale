using TerraScale.Server.Features.Web.WebShared;

namespace TerraScale.Server.Features.Web.Landing;

public static class LandingTemplate
{
    private const string DocsUrl = "https://docs.terrascale.tech";

    private const string HeroSchemaless = """
        POST /projects/prj_7Hq2/databases/main/collections
        { "name": "events", "mode": "Schemaless" }

        POST .../collections/events/documents
        {
          "type": "checkout.completed",
          "customer": "acme-corp",
          "total": 249.00,
          "tags": ["annual", "launch"],
          "meta": { "source": "partner-portal" }
        }

        POST .../collections/events/search
        { "query": "acme launch", "limit": 20 }
        """;

    private const string HeroSchema = """
        POST /projects/prj_7Hq2/databases/main/collections
        {
          "name": "orders",
          "mode": "Schema",
          "fields": [
            { "name": "number", "type": "Whole", "required": true, "unique": true },
            { "name": "customerId", "type": "Ref", "refCollection": "customers", "onDelete": "Cascade" },
            { "name": "couponId", "type": "Ref", "refCollection": "coupons", "onDelete": "SetNull" },
            { "name": "total", "type": "Real", "required": true },
            { "name": "paid", "type": "Bool" },
            { "name": "placedAt", "type": "DateTime" },
            { "name": "lines", "type": "Json" },
            { "name": "note", "type": "Text", "searchable": true }
          ],
          "indexes": [
            { "name": "by_customer_date", "fields": ["customerId", "placedAt"] },
            { "name": "uq_number", "fields": ["number"], "unique": true }
          ]
        }
        """;

    private const string HeroHybrid = """
        POST .../collections/orders/documents
        {
          "number": 1042,
          "customerId": "cus_91",
          "total": 249.00,
          "channel": "partner",
          "utm": { "campaign": "launch-week" }
        }

        POST .../collections/orders/query
        {
          "where": { "op": "Gte", "field": "total", "value": 100 },
          "include": [{ "relation": "customer" }],
          "sort": [{ "field": "placedAt", "direction": "Desc" }],
          "limit": 25
        }

        POST .../collections/orders/aggregate
        { "groupBy": ["channel"], "metrics": [{ "as": "revenue", "function": "Sum", "field": "total" }] }

        POST /projects/prj_7Hq2/databases/main/transactions
        { "operations": [
          { "op": "Create", "collection": "orders", "data": { "number": 1043, "customerId": "cus_91", "total": 80 } },
          { "op": "Update", "collection": "customers", "id": "cus_91", "data": { "tier": "gold" } }
        ] }
        """;

    private const string DotnetDatabase = """
        using TerraScale;

        var client = new TerraScaleClient(
            new Uri("https://terrascale.tech"),
            Environment.GetEnvironmentVariable("TERRASCALE_API_KEY"));

        var db = client.Project("prj_7Hq2").Database("main");

        await db.Collections.CreateAsync(new CreateCollection("orders", CollectionMode.Hybrid)
        {
            Fields =
            [
                new Field("number", FieldType.Whole) { Required = true, Unique = true },
                new Field("customerId", FieldType.Ref) { RefCollection = "customers", OnDelete = OnDelete.Cascade },
                new Field("total", FieldType.Real) { Required = true },
            ],
            Indexes = [new Index("by_customer_total", ["customerId", "total"])],
            Relations = [new Relation("customer", "customers", "customerId")],
        });

        var orders = db.Collection("orders");
        await orders.CreateAsync(new { number = 1042, customerId = "cus_91", total = 249.0, channel = "partner" });

        var page = await orders.QueryAsync(new Query
        {
            Where = Filter.Gte("total", 100),
            Include = [new Include("customer")],
            Sort = [Sort.Desc("total")],
            Limit = 25,
        });

        var revenue = await orders.AggregateAsync(new Aggregate
        {
            GroupBy = ["channel"],
            Metrics = [Metric.Sum("revenue", "total")],
        });
        """;

    private const string DotnetAuth = """
        using TerraScale;

        var client = new TerraScaleClient(new Uri("https://terrascale.tech"));

        var session = await client.Auth.RegisterAsync("Ada Lovelace", "ada@example.com", "correct-horse-battery");
        var me = await client.Auth.MeAsync();

        var project = await client.Projects.CreateAsync("analytics");
        var key = await client.Project(project.Id).ApiKeys.CreateAsync("ingest-worker");

        Console.WriteLine($"{key.Key.Prefix} -> store {key.Secret} in your secret manager");

        var service = new TerraScaleClient(new Uri("https://terrascale.tech"), key.Secret);
        var keys = await service.Project(project.Id).ApiKeys.ListAsync();
        """;

    private const string DotnetFiles = """
        using TerraScale;

        var client = new TerraScaleClient(
            new Uri("https://terrascale.tech"),
            Environment.GetEnvironmentVariable("TERRASCALE_API_KEY"));

        var files = client.Project("prj_7Hq2").Files;
        await files.CreateBucketAsync("invoices");

        var invoices = files.Bucket("invoices");
        await using (var pdf = File.OpenRead("INV-1042.pdf"))
        {
            await invoices.PutAsync("2026/INV-1042.pdf", pdf, "application/pdf");
        }

        await foreach (var item in invoices.ListAsync(prefix: "2026/"))
        {
            Console.WriteLine($"{item.Key} {item.SizeBytes} {item.Sha256}");
        }

        await using var download = await invoices.GetAsync("2026/INV-1042.pdf");
        """;

    private const string TsDatabase = """
        import { TerraScaleClient } from "@terrascale/sdk";

        const client = new TerraScaleClient({
          baseUrl: "https://terrascale.tech",
          apiKey: process.env.TERRASCALE_API_KEY,
        });

        const db = client.project("prj_7Hq2").database("main");

        await db.collections.create({
          name: "orders",
          mode: "Hybrid",
          fields: [
            { name: "number", type: "Whole", required: true, unique: true },
            { name: "customerId", type: "Ref", refCollection: "customers", onDelete: "Cascade" },
            { name: "total", type: "Real", required: true },
          ],
          indexes: [{ name: "by_customer_total", fields: ["customerId", "total"] }],
          relations: [{ name: "customer", targetCollection: "customers", localField: "customerId" }],
        });

        const orders = db.collection("orders");
        await orders.create({ number: 1042, customerId: "cus_91", total: 249, channel: "partner" });

        const page = await orders.query({
          where: { op: "Gte", field: "total", value: 100 },
          include: [{ relation: "customer" }],
          sort: [{ field: "total", direction: "Desc" }],
          limit: 25,
        });

        const revenue = await orders.aggregate({
          groupBy: ["channel"],
          metrics: [{ as: "revenue", function: "Sum", field: "total" }],
        });
        """;

    private const string TsAuth = """
        import { TerraScaleClient } from "@terrascale/sdk";

        const client = new TerraScaleClient({ baseUrl: "https://terrascale.tech" });

        const session = await client.auth.register({
          name: "Ada Lovelace",
          email: "ada@example.com",
          password: "correct-horse-battery",
        });
        const me = await client.auth.me();

        const project = await client.projects.create({ name: "analytics" });
        const key = await client.project(project.id).apiKeys.create({ name: "ingest-worker" });

        console.log(`${key.key.prefix} -> store the secret in your secret manager`);

        const service = new TerraScaleClient({ baseUrl: "https://terrascale.tech", apiKey: key.secret });
        const keys = await service.project(project.id).apiKeys.list();
        """;

    private const string TsFiles = """
        import { readFile } from "node:fs/promises";
        import { TerraScaleClient } from "@terrascale/sdk";

        const client = new TerraScaleClient({
          baseUrl: "https://terrascale.tech",
          apiKey: process.env.TERRASCALE_API_KEY,
        });

        const files = client.project("prj_7Hq2").files;
        await files.createBucket({ name: "invoices" });

        const invoices = files.bucket("invoices");
        await invoices.put("2026/INV-1042.pdf", await readFile("INV-1042.pdf"), {
          contentType: "application/pdf",
        });

        for await (const item of invoices.list({ prefix: "2026/" })) {
          console.log(item.key, item.sizeBytes, item.sha256);
        }

        const download = await invoices.get("2026/INV-1042.pdf");
        """;

    public static string Render(string region, string node, bool isSignedIn) =>
        string.Concat(
            Header(isSignedIn),
            "<main>",
            Hero(region, node),
            DatabaseSection(),
            PlatformSection(),
            SdkSection(),
            PricingSection(),
            "</main>",
            Footer());

    private static string Header(bool isSignedIn)
    {
        var actions = isSignedIn
            ? """<a class="btn btn-primary" href="/app">Open Console</a>"""
            : """<a class="btn btn-ghost" href="/login">Sign in</a><a class="btn btn-primary" href="/register">Start Free</a>""";
        return $$"""
            <header class="site-header">
              <nav class="container site-nav" aria-label="Primary">
                <a class="site-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <div class="site-links">
                  <a href="#database">Database</a>
                  <a href="#platform">Platform</a>
                  <a href="#sdks">SDKs</a>
                  <a href="#pricing">Pricing</a>
                  <a href="{{DocsUrl}}">Docs</a>
                </div>
                <div class="site-actions">{{actions}}</div>
              </nav>
            </header>
            """;
    }

    private static string Hero(string region, string node) =>
        $$"""
            <section class="hero">
              <div class="container hero-grid">
                <div>
                  <span class="badge badge-accent">{{WebHtml.Enc(region)}} · {{WebHtml.Enc(node)}}</span>
                  <h1 class="hero-title" style="margin-top: 20px">Document ergonomics. Real SQL constraints. One fast binary.</h1>
                  <p class="hero-lead">Store JSON without a schema, lock down the collections that need typed columns and foreign keys, and mix both in one query. Auth, file storage, and billing ship in the same .NET 11 binary.</p>
                  <div class="hero-ctas">
                    <a class="btn btn-primary" href="/register">Create free account</a>
                    <a class="btn btn-secondary" href="/app">Open Console</a>
                    <a class="btn btn-ghost" href="{{DocsUrl}}">Read Docs</a>
                  </div>
                </div>
                <div class="hero-panel" data-signals="{heroMode: 'hybrid'}">
                  <div class="tabs" role="tablist" aria-label="Collection mode">
                    <button type="button" class="tab" role="tab" data-on:click="$heroMode = 'schemaless'" data-class:active="$heroMode === 'schemaless'" data-attr:aria-selected="$heroMode === 'schemaless'">Schemaless</button>
                    <button type="button" class="tab" role="tab" data-on:click="$heroMode = 'schema'" data-class:active="$heroMode === 'schema'" data-attr:aria-selected="$heroMode === 'schema'">Schema</button>
                    <button type="button" class="tab active" role="tab" data-on:click="$heroMode = 'hybrid'" data-class:active="$heroMode === 'hybrid'" data-attr:aria-selected="$heroMode === 'hybrid'">Hybrid</button>
                  </div>
                  <div class="code-block" data-show="$heroMode === 'schemaless'" style="display: none">
                    <div class="code-header"><span>Instant JSON inserts + automatic FTS5 search</span><span class="badge badge-muted">Schemaless</span></div>
                    <pre><code>{{WebHtml.Enc(HeroSchemaless)}}</code></pre>
                  </div>
                  <div class="code-block" data-show="$heroMode === 'schema'" style="display: none">
                    <div class="code-header"><span>Typed columns, FOREIGN KEY constraints, unique + composite indexes</span><span class="badge badge-muted">Schema</span></div>
                    <pre><code>{{WebHtml.Enc(HeroSchema)}}</code></pre>
                  </div>
                  <div class="code-block" data-show="$heroMode === 'hybrid'">
                    <div class="code-header"><span>Typed fields + extra JSON, include, aggregate, transactions</span><span class="badge badge-muted">Hybrid</span></div>
                    <pre><code>{{WebHtml.Enc(HeroHybrid)}}</code></pre>
                  </div>
                </div>
              </div>
            </section>
            """;

    private static string DatabaseSection() =>
        """
            <section class="section" id="database">
              <div class="container">
                <div class="section-head">
                  <span class="section-kicker">Hybrid database</span>
                  <h2 class="section-title">Pick the guarantees per collection, not per product.</h2>
                  <p class="section-lead">Every collection chooses a mode. Prototype schemaless, harden into typed SQL tables, or keep a typed core with flexible JSON around it. Same API, same query language.</p>
                </div>
                <div class="grid-3">
                  <article class="feature-card">
                    <span class="feature-icon">{ }</span>
                    <h3>Schemaless</h3>
                    <p>Insert any JSON document with zero setup. Every field is indexed for FTS5 full-text search automatically, and filters, sorting, and aggregates work on nested paths.</p>
                  </article>
                  <article class="feature-card">
                    <span class="feature-icon">#</span>
                    <h3>Schema</h3>
                    <p>Typed columns: Text, Whole, Real, Bool, DateTime, Json, and Ref. Required and unique fields, real FOREIGN KEY constraints with Cascade, Restrict, or SetNull, plus unique and composite indexes.</p>
                  </article>
                  <article class="feature-card">
                    <span class="feature-icon">⇄</span>
                    <h3>Hybrid</h3>
                    <p>Typed, indexed columns for the fields you query on, free-form JSON for everything else. Load related records with include, group with aggregate, and commit multi-collection writes in one atomic transaction.</p>
                  </article>
                </div>
              </div>
            </section>
            """;

    private static string PlatformSection() =>
        """
            <section class="section" id="platform">
              <div class="container">
                <div class="section-head">
                  <span class="section-kicker">Unified platform</span>
                  <h2 class="section-title">One terrascale binary. No sidecar zoo.</h2>
                  <p class="section-lead">A single .NET 11 process serves your data, users, files, and invoices. Deploy it once per region and route traffic to the nearest node.</p>
                </div>
                <div class="grid-4">
                  <article class="feature-card">
                    <span class="feature-icon">1</span>
                    <h3>Hybrid Document + SQL Engine</h3>
                    <p>Schemaless, Schema, and Hybrid collections with constraints, relations, full-text search, aggregates, and transactions.</p>
                  </article>
                  <article class="feature-card">
                    <span class="feature-icon">2</span>
                    <h3>Built-in Auth, Sessions &amp; OAuth 2.0</h3>
                    <p>Email and password accounts, Google and GitHub sign-in, revocable sessions, project API keys, and an OAuth 2.0 consent flow with PKCE.</p>
                  </article>
                  <article class="feature-card">
                    <span class="feature-icon">3</span>
                    <h3>Project File Storage Buckets</h3>
                    <p>Per-project buckets with prefix listing, content types, and SHA-256 checksums on every object.</p>
                  </article>
                  <article class="feature-card">
                    <span class="feature-icon">4</span>
                    <h3>Usage Metering &amp; Stripe Billing</h3>
                    <p>Documents, storage, and requests are metered per project and invoiced through Stripe, with plan limits visible in the console.</p>
                  </article>
                </div>
              </div>
            </section>
            """;

    private static string SdkSection() =>
        $$"""
            <section class="section" id="sdks" data-signals="{sdkLang: 'dotnet', sdkTopic: 'database', sdkCopied: false}">
              <div class="container">
                <div class="section-head">
                  <span class="section-kicker">SDKs</span>
                  <h2 class="section-title">Typed clients for .NET and TypeScript.</h2>
                  <p class="section-lead">Both SDKs speak the same API as the console. Point them at https://terrascale.tech with a session or a project API key.</p>
                </div>
                <div class="row-between" style="flex-wrap: wrap; gap: 12px">
                  <div class="tabs" role="tablist" aria-label="Language">
                    <button type="button" class="tab active" role="tab" data-on:click="$sdkLang = 'dotnet'" data-class:active="$sdkLang === 'dotnet'">.NET</button>
                    <button type="button" class="tab" role="tab" data-on:click="$sdkLang = 'ts'" data-class:active="$sdkLang === 'ts'">TypeScript</button>
                  </div>
                  <div class="tabs" role="tablist" aria-label="Topic">
                    <button type="button" class="tab active" role="tab" data-on:click="$sdkTopic = 'database'" data-class:active="$sdkTopic === 'database'">Database &amp; Relations</button>
                    <button type="button" class="tab" role="tab" data-on:click="$sdkTopic = 'auth'" data-class:active="$sdkTopic === 'auth'">Auth &amp; API Keys</button>
                    <button type="button" class="tab" role="tab" data-on:click="$sdkTopic = 'files'" data-class:active="$sdkTopic === 'files'">Files</button>
                  </div>
                </div>
                <div class="code-block" style="margin-top: 20px">
                  <div class="code-header">
                    <span data-text="($sdkLang === 'dotnet' ? 'C# · TerraScaleClient' : 'TypeScript · TerraScaleClient')">C# · TerraScaleClient</span>
                    <button type="button" class="btn btn-ghost btn-sm" data-on:click="navigator.clipboard.writeText(document.getElementById('sdk-' + $sdkLang + '-' + $sdkTopic).textContent).then(() => { $sdkCopied = true; setTimeout(() => { $sdkCopied = false }, 1600) })" data-text="$sdkCopied ? 'Copied' : 'Copy'">Copy</button>
                  </div>
            {{SdkSnippet("dotnet", "database", DotnetDatabase)}}
            {{SdkSnippet("dotnet", "auth", DotnetAuth)}}
            {{SdkSnippet("dotnet", "files", DotnetFiles)}}
            {{SdkSnippet("ts", "database", TsDatabase)}}
            {{SdkSnippet("ts", "auth", TsAuth)}}
            {{SdkSnippet("ts", "files", TsFiles)}}
                </div>
              </div>
            </section>
            """;

    private static string SdkSnippet(string lang, string topic, string code)
    {
        var hidden = lang == "dotnet" && topic == "database" ? string.Empty : " style=\"display: none\"";
        return $"<pre data-show=\"$sdkLang === '{lang}' &amp;&amp; $sdkTopic === '{topic}'\"{hidden}><code id=\"sdk-{lang}-{topic}\">{WebHtml.Enc(code)}</code></pre>";
    }

    private static string PricingSection() =>
        """
            <section class="section" id="pricing">
              <div class="container">
                <div class="section-head">
                  <span class="section-kicker">Pricing</span>
                  <h2 class="section-title">Transparent plans. Every feature on every tier.</h2>
                  <p class="section-lead">Limits scale with the plan. The engine, auth, and file storage are the same everywhere.</p>
                </div>
                <div class="pricing-grid">
                  <article class="pricing-card">
                    <h3>Free</h3>
                    <div class="pricing-price">$0 <small>/ mo</small></div>
                    <ul class="pricing-list">
                      <li>3 projects</li>
                      <li>500 MB storage</li>
                      <li>100k documents</li>
                      <li>Full Hybrid DB, Auth, Files &amp; API keys</li>
                    </ul>
                    <a class="btn btn-secondary btn-block" href="/register">Start free</a>
                  </article>
                  <article class="pricing-card featured">
                    <div class="row-between"><h3>Pro</h3><span class="badge badge-accent">Popular</span></div>
                    <div class="pricing-price">$29 <small>/ mo</small></div>
                    <ul class="pricing-list">
                      <li>25 projects</li>
                      <li>25 GB storage</li>
                      <li>5M documents</li>
                      <li>OAuth clients</li>
                      <li>Priority multi-region routing</li>
                    </ul>
                    <a class="btn btn-primary btn-block" href="/register">Start with Pro</a>
                  </article>
                  <article class="pricing-card">
                    <h3>Scale</h3>
                    <div class="pricing-price">$149 <small>/ mo</small></div>
                    <ul class="pricing-list">
                      <li>Unlimited projects</li>
                      <li>250 GB storage</li>
                      <li>50M documents</li>
                      <li>Dedicated nodes &amp; SLA</li>
                    </ul>
                    <a class="btn btn-secondary btn-block" href="/register">Start with Scale</a>
                  </article>
                </div>
              </div>
            </section>
            """;

    private static string Footer() =>
        $$"""
            <footer class="site-footer">
              <div class="container row-between" style="flex-wrap: wrap; gap: 16px">
                <a class="site-brand" href="/"><img src="/assets/logo-terrascale-white.svg" alt="TerraScale" /></a>
                <div class="row" style="flex-wrap: wrap; gap: 18px">
                  <a href="/register">Create account</a>
                  <a href="/login">Sign in</a>
                  <a href="/app">Console</a>
                  <a href="{{DocsUrl}}">Docs</a>
                  <a href="/docs">API reference</a>
                  <a href="/discovery">Discovery</a>
                </div>
              </div>
            </footer>
            """;
}
