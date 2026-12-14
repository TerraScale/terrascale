using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string S01 = """
        cd sdk/ts && bun install --frozen-lockfile && bun pm pack
        """;

    public const string S02 = """
        import { createClient } from '@terrascale/sdk'

        const ts = createClient({
          url: 'https://terrascale.tech',
          apiKey: process.env.TS_KEY ?? null
        })

        const db = ts.db('main')
        """;

    public const string S03 = """
        const sessionClient = createClient({ url: 'https://terrascale.tech', token: process.env.TS_TOKEN ?? null })
        const projectId = process.env.TS_PROJECT ?? ''
        const scoped = sessionClient.db(projectId, 'main')
        """;

    public const string S04 = """
        const created = unwrap(await ts.databases.create('analytics'))
        const all = unwrap(await ts.databases.list())
        const details = unwrap(await ts.databases.get('main'))
        const page = unwrap(await ts.databases.listPage({ limit: 50 }))
        unwrap(await ts.databases.delete('analytics'))
        const main = ts.databases.db('main')
        """;

    public const string S05 = """
        type SdkResult<T> = { ok: true; data: T } | { ok: false; error: SdkError }
        """;

    public const string S06 = """
        import { isRetryable, type SdkError, type SdkResult } from '@terrascale/sdk'

        function describe(error: SdkError): string {
          switch (error.category) {
            case 'validation':
              return `invalid input: ${error.message}`
            case 'unauthorized':
            case 'forbidden':
              return `check your token: ${error.code}`
            case 'plan_limit_exceeded':
              return 'upgrade your plan'
            case 'not_found':
              return `missing: ${error.code}`
            case 'conflict':
              return `conflict: ${error.code}`
            case 'payload_too_large':
              return 'payload too large'
            case 'rate_limited':
            case 'service_unavailable':
              return `retry in ${error.retryAfterSeconds ?? 1}s`
            case 'server':
            case 'unexpected':
            case 'network':
            case 'timeout':
            case 'aborted':
            case 'parse':
            case 'invalid':
              return `${error.kind} failure (request ${error.requestId ?? 'n/a'})`
          }
        }

        function unwrap<T>(result: SdkResult<T>): T {
          if (!result.ok) {
            throw new Error(describe(result.error))
          }
          return result.data
        }
        """;

    public const string S07 = """
        const registered = unwrap(await ts.auth.register({ email: 'ada@example.com', password: 'correct-horse-battery', name: 'Ada' }))
        const owner = ts.withToken(registered.token)
        const project = unwrap(await owner.projects.create('blog'))
        const key = unwrap(await owner.projects.createKey(project.id, 'backend'))
        console.log(key.key.id)

        unwrap(await owner.projects.createDatabase(project.id, 'main'))
        """;

    public const string S08 = """
        unwrap(await owner.auth.updateMe({ name: 'Ada Lovelace' }))
        unwrap(await owner.auth.changePassword({ currentPassword: 'correct-horse-battery', newPassword: 'even-longer-passphrase' }))

        for (const s of unwrap(await owner.auth.listSessions())) {
          console.log(s.id, s.current, s.createdAt, s.expiresAt)
        }
        """;

    public const string S09 = """
        unwrap(await owner.projects.update(project.id, { name: 'blog_prod' }))
        console.log(unwrap(await owner.projects.get(project.id)).name)

        const reader = unwrap(
          await owner.projects.createKey(project.id, 'analytics-reader', {
            scopes: ['read'],
            expiresAt: new Date(Date.now() + 30 * 24 * 3600 * 1000)
          })
        )

        const rotated = unwrap(await owner.projects.rotateKey(project.id, reader.key.id))
        console.log(rotated.key.id)

        for (const k of unwrap(await owner.projects.listKeys(project.id))) {
          console.log(k.name, k.scopes, k.expiresAt, k.lastUsedAt)
        }

        const details = unwrap(await owner.projects.getDatabase(project.id, 'main'))
        """;

    public const string Team = """
        const invite = unwrap(await owner.projects.inviteMember(project.id, 'grace@example.com', 'viewer'))

        const joined = unwrap(await graceClient.projects.acceptInvite(invite.token))
        console.log(joined.role)

        const invitee = unwrap(await graceClient.auth.me())
        unwrap(await owner.projects.updateMemberRole(joined.projectId, invitee.id, 'member'))

        const audit = unwrap(await owner.projects.listAuditLogs(project.id, { action: 'member.joined', limit: 50 }))
        for (const entry of audit.items) {
          console.log(entry.createdAt, entry.actorId, entry.action, entry.targetId)
        }
        """;

    public const string S10 = """
        let cursor: string | null = null
        do {
          const result = await owner.projects.listPage({ limit: 50, cursor })
          const page = unwrap(result)
          for (const p of page.items) {
            console.log(p.id, p.name)
          }
          cursor = page.nextCursor
        } while (cursor !== null)
        """;

    public const string S11 = """
        import { defineCollection, field } from '@terrascale/sdk'

        export const authors = defineCollection({
          name: 'authors',
          mode: 'schema',
          fields: {
            name: field.text({ required: true, minLength: 1, maxLength: 120 }),
            email: field.text({ required: true, unique: true }),
            tier: field.text({ allowedValues: ['free', 'pro', 'scale'] })
          }
        })

        export const posts = defineCollection({
          name: 'posts',
          mode: 'hybrid',
          fields: {
            title: field.text({ required: true, searchable: true, maxLength: 200 }),
            views: field.whole({ min: 0, defaultValue: '0' }),
            rating: field.real({ min: 0, max: 5 }),
            published: field.bool(),
            author_id: field.ref('authors', { required: true, onDelete: 'cascade' })
          },
          indexes: [{ name: 'by_author_views', fields: ['author_id', 'views'] }]
        })

        const created = await db.createCollection(authors)
        if (!created.ok) {
          console.error(created.error.code, created.error.message, created.error.requestId)
        }
        unwrap(await db.createCollection(posts))
        """;

    public const string S12 = """
        const postsCol = db.collection(posts)
        unwrap(await postsCol.addField('category', field.text({ searchable: true })))
        """;

    public const string S13 = """
        unwrap(await postsCol.dropField('category'))
        unwrap(await db.dropRelation('posts', 'writer'))

        for (const index of unwrap(await postsCol.listIndexes())) {
          console.log(index.name, index.fields, index.unique, index.implicit)
        }

        const info = unwrap(await db.get())
        console.log(info.collectionCount, info.tier)
        """;

    public const string S14 = """
        const authorsCol = db.collection(authors)

        const ada = unwrap(await authorsCol.insert({ name: 'Ada', email: 'ada@example.com', tier: 'pro' }))

        const post = unwrap(
          await postsCol.insert({ title: 'Hello TerraScale', author_id: ada.id, published: true, tags: ['intro'] })
        )

        unwrap(await postsCol.update(post.id, { views: 42 }))
        unwrap(await postsCol.upsert('welcome', { title: 'Welcome', author_id: ada.id }))

        const loaded = unwrap(await postsCol.get(post.id, { include: ['author'], select: ['title', 'views'] }))
        console.log(loaded.data.title, loaded.createdAt, loaded.updatedAt)

        const cards = unwrap(await postsCol.getMany([post.id, 'welcome'], { select: ['title'] }))
        console.log(cards[0]?.data.title, cards[1]?.data.title)

        unwrap(await postsCol.delete('welcome'))
        """;

    public const string S15 = """
        const current = unwrap(await postsCol.get(post.id))

        const saved = await postsCol.update(
          post.id,
          { views: (current.data.views ?? 0) + 1 },
          { expectedUpdatedAt: current.updatedAt, unset: ['rating'] }
        )
        if (!saved.ok && saved.error.code === 'precondition_failed') {
          console.log('changed by someone else, reload and retry')
        }

        unwrap(await postsCol.delete(post.id, { expectedUpdatedAt: current.updatedAt }))
        """;

    public const string S16 = """
        const batch = unwrap(await postsCol.bulkInsert([
          { title: 'First post', author_id: ada.id, published: true, views: 0 },
          { title: 'Second post', author_id: ada.id, published: false, views: 0 }
        ]))
        console.log(batch.count, batch.items.map((p) => p.id))

        const archived = unwrap(await postsCol.bulkUpdate((f) => f.lt('views', 10), { published: false }))
        console.log(archived.matched, archived.affected, archived.ids)

        unwrap(await postsCol.bulkDelete((f) => f.and(f.eq('published', false), f.lt('views', 1))))
        """;

    public const string S17 = """
        const events = db.collection('events')
        unwrap(await events.create())
        unwrap(await events.insert({ type: 'signup', meta: { source: 'web' } }))
        unwrap(await events.createIndex('by_source', ['meta.source']))
        """;

    public const string S18 = """
        const top = unwrap(
          await postsCol.list({
            where: { published: true, views: { gte: 10 } },
            sort: ['-views', 'title'],
            include: ['author'],
            select: ['title', 'views'],
            limit: 20
          })
        )
        console.log(top.total, top.items.map((item) => item.data.title))

        const openCount = unwrap(await postsCol.count({ published: true }))
        const allCount = unwrap(await postsCol.count())
        """;

    public const string S19 = """
        const urgent = unwrap(
          await db.collection('tickets').list({
            where: {
              status: 'open',
              score: { gte: 10 },
              $or: [{ priority: 'high' }, { tags: { arrayContains: 'urgent' } }],
              $not: { title: { contains: 'test' } }
            }
          })
        )

        const withPosts = unwrap(
          await db.collection('authors').list({ where: { posts: { relation: { views: { gt: 1000 } } } } })
        )
        """;

    public const string S20 = """
        const page = unwrap(
          await postsCol
            .query()
            .where('published', 'eq', true)
            .and('views', 'gte', 10)
            .include('author')
            .sort('views', 'desc')
            .limit(20)
            .run()
        )

        for (const item of page.items) {
          console.log(item.data.title, item.data.views, item.data.author)
        }
        """;

    public const string S21 = """
        const flagged = await postsCol
          .query()
          .where((f) => f.or(f.gte('views', 1000), f.isNull('rating')))
          .not((f) => f.contains('title', 'draft'))
          .select('title', 'views')
          .first()
        """;

    public const string S22 = """
        const tagged = await postsCol
          .query()
          .where((f) => f.and(f.arrayContains('tags', 'intro'), f.exists('rating'), f.notIn('author_id', ['spam-bot'])))
          .where((f) => f.iContains('title', 'terrascale'))
          .run()
        """;

    public const string S23 = """
        const newest = postsCol.query().sort('createdAt', 'desc').limit(100).includeTotal(false)

        let page = unwrap(await newest.run())
        for (;;) {
          for (const item of page.items) {
            console.log(item.id)
          }
          if (!page.nextCursor) {
            break
          }
          page = unwrap(await newest.cursor(page.nextCursor).run())
        }
        """;

    public const string S24 = """
        unwrap(await db.addRelation('posts', 'writer', { targetCollection: 'authors', localField: 'author_id' }))
        """;

    public const string S25 = """
        const prolific = unwrap(
          await db
            .collection('authors')
            .query()
            .whereRelation('posts', (f) => f.gt('views', 1000))
            .include('posts', {
              as: 'latest_posts',
              where: (f) => f.eq('published', true),
              sort: [{ field: 'createdAt', direction: 'desc' }],
              limit: 5
            })
            .run()
        )
        """;

    public const string S26 = """
        const stats = unwrap(
          await postsCol.aggregate({
            where: (f) => f.eq('published', true),
            groupBy: ['author_id'],
            metrics: [
              { as: 'posts', function: 'count' },
              { as: 'total_views', function: 'sum', field: 'views' },
              { as: 'avg_rating', function: 'avg', field: 'rating' }
            ]
          })
        )

        for (const row of stats.rows) {
          console.log(row.author_id, row.posts, row.total_views, row.avg_rating)
        }

        const hits = unwrap(
          await postsCol.search('hybrid documents', {
            where: { published: true },
            include: ['author'],
            select: ['title', 'views'],
            includeTotal: false,
            limit: 20
          })
        )
        """;

    public const string S27 = """
        const tx = unwrap(
          await db.transaction((t) => {
            t.create(authors, { name: 'Grace', email: 'grace@example.com' }, { id: 'grace' })
              .create(posts, { title: 'Compilers', author_id: 'grace' })
              .update(posts, post.id, { views: 1001 })
              .delete('comments', '01JFCMT')
          })
        )
        console.log(tx.results.length)
        """;

    public const string S28 = """
        const live = db.live()

        const top = live.query(postsCol, (q) =>
          q.where('published', 'eq', true).include('author').sort('views', 'desc').limit(20).includeTotal()
        )
        const drafts = live.query('posts', { where: { published: false }, sort: ['-updatedAt'], limit: 50, total: true })
        const one = live.doc(postsCol, 'live-queries', { select: ['title', 'views'] })
        const hits = live.search(postsCol, 'hybrid documents', { where: { published: true }, limit: 10 })
        const byAuthor = live.aggregate(postsCol, {
          where: { published: true },
          groupBy: ['author_id'],
          metrics: [
            { as: 'posts', function: 'count' },
            { as: 'views', function: 'sum', field: 'views' }
          ]
        })

        const stop = top.subscribe(() => {
          const snap = top.get()
          console.log(snap.status, snap.total, snap.items.map((row) => row.data.title))
        })

        stop()
        top.close()
        live.close()
        """;

    public const string S29 = """
        const feed = postsCol.live({ where: { published: true }, sort: ['-views'], limit: 10 })
        feed.subscribe(() => console.log(feed.get().items.length))
        feed.close()
        """;

    public const string S30 = """
        const created = live.mutate.insert('posts', { title: 'Draft', views: 0, published: true }, { into: [top], at: 'start' })
        const bumped = live.mutate.update('posts', 'live-queries', { views: 100 }, { unset: ['rating'] })
        const removed = live.mutate.delete('posts', 'old-post')

        const written = await created.written
        const settled = await created.settled
        if (!settled.ok) {
          console.error(settled.error.code)
        }
        """;

    public const string S31 = """
        import { computed, effect, toSignal } from '@terrascale/sdk/signals'

        const topSignal = toSignal(top)
        const titles = computed(() => topSignal.value.items.map((row) => row.data.title))

        const dispose = effect(() => {
          console.log(titles.value)
        })

        dispose()
        topSignal.dispose()
        """;

    public const string S32 = """
        import { useLive, useSignal } from '@terrascale/sdk/react'

        function TopPosts() {
          const snap = useLive(top)
          const names = useSignal(titles)
          if (snap.status === 'connecting') {
            return <p>Loading</p>
          }
          return (
            <ul>
              {snap.items.map((row) => (
                <li key={row.id} style={{ opacity: row.pending ? 0.5 : 1 }}>
                  {row.data.title} ({row.data.views})
                </li>
              ))}
              <li>{names.length} posts</li>
            </ul>
          )
        }
        """;

    public const string S33 = """
        const controller = new AbortController()
        const subscription = postsCol.subscribe({ afterSeq: 0, signal: controller.signal })

        for await (const change of subscription) {
          if (change.eventType === 'overflow') {
            console.warn('resync needed', change.overflowReason, subscription.lastEventId)
            break
          }
          console.log(change.eventType, change.documentId, change.seq, change.hlc, change.document?.title)
        }

        if (subscription.error !== null) {
          console.error(subscription.error.code, isRetryable(subscription.error))
        }
        """;

    public const string S34 = """
        const feed = db.subscribe({ events: ['insert'], idleTimeoutMs: 45_000 })
        for await (const change of feed) {
          console.log(change.collection, change.documentId)
        }

        const everything = ts.projects.subscribe(projectId, { events: ['delete'] })
        """;

    public const string S35 = """
        const files = ts.files()
        unwrap(await files.createBucket('avatars'))

        const avatars = files.bucket('avatars')
        const info = unwrap(await avatars.put('users/ada.png', new Uint8Array([137, 80, 78, 71]), { contentType: 'image/png' }))
        console.log(info.sizeBytes, info.sha256)

        const download = unwrap(await avatars.get('users/ada.png'))
        const bytes = unwrap(await download.bytes())

        for (const obj of unwrap(await avatars.list({ prefix: 'users/', limit: 100 }))) {
          console.log(obj.key, obj.sizeBytes)
        }
        """;

    public const string S36 = """
        const created = await avatars.put('users/grace.png', bytes, { contentType: 'image/png', ifNoneMatch: '*' })
        if (!created.ok && created.error.code === 'precondition_failed') {
          console.log('already exists')
        } else {
          unwrap(created)
        }

        const meta = unwrap(await avatars.head('users/ada.png'))
        console.log(meta.etag, meta.lastModified, meta.contentLength, meta.sha256)

        if (meta.etag !== null) {
          const again = unwrap(await avatars.get('users/ada.png', { ifNoneMatch: meta.etag }))
          console.log(again.notModified)
          await again.close()
        }

        const firstKb = unwrap(await avatars.get('users/ada.png', { range: { start: 0, end: 1023 } }))
        console.log(firstKb.status, firstKb.partial, firstKb.contentRange)

        await firstKb.close()

        const preview = unwrap(await avatars.get('users/ada.png', { disposition: 'inline' }))
        await preview.close()

        const removed = await avatars.delete(info.key, { headers: { 'If-Match': `"${info.sha256}"` } })
        if (!removed.ok && removed.error.code === 'precondition_failed') {
          console.log('content changed, kept the current object')
        } else {
          unwrap(removed)
        }
        """;

    public const string S37 = """
        const backup = unwrap(await db.createBackup({ label: 'before-migration' }))
        console.log(backup.id, backup.format, backup.chainDepth)
        const { items, schedule } = unwrap(await db.backupList())
        console.log(items.length, schedule?.enabled, schedule?.intervalHours)

        const archive = unwrap(await db.downloadBackup(backup.id))
        console.log(archive.fileName, archive.sha256)

        const restored = unwrap(await db.restoreBackup(backup.id))
        console.log(restored.databaseName)

        unwrap(await db.deleteBackup(backup.id))
        """;

    public const string S38 = """
        const storage = unwrap(await db.getStorage())
        console.log(storage.tier, storage.tieringEnabled, storage.localBytes)

        const evicted = await db.evict()
        if (evicted.ok) {
          console.log(evicted.data.compressedBytes)
        } else {
          console.log(evicted.error.code)
        }
        """;

    public const string S39 = """
        for (const plan of unwrap(await sessionClient.billing.plans())) {
          console.log(plan.slug, plan.monthlyPriceCents / 100, plan.limits.maxStorageBytes)
        }

        const subscription = unwrap(await sessionClient.billing.subscription())

        const usage = unwrap(await sessionClient.billing.usage(projectId))
        console.log(usage.monthlyRequests, usage.monthlyRowsRead, usage.monthlyRowsWritten)

        const account = unwrap(await sessionClient.billing.getAccountUsage())
        console.log(account.monthlyRequests, account.limits.maxMonthlyRequests, account.monthlyFrames)
        console.log(account.effectivePlanSlug, account.subscriptionStatus, account.storageBytes, account.limits.maxStorageBytes)

        const billingUrl = 'https://terrascale.tech/app/billing'
        const redirect = manageExistingSubscription
          ? unwrap(await sessionClient.billing.portal({ returnUrl: billingUrl }))
          : unwrap(await sessionClient.billing.checkout({
              planSlug: 'hobby',
              successUrl: billingUrl + '?checkout=success',
              cancelUrl: billingUrl + '?checkout=canceled'
            }))
        window.location.assign(redirect.url)
        """;

    public const string S40 = """
        const analytics = unwrap(await ts.analytics.getAnalytics(projectId, { range: '24h', database: 'main' }))
        console.log(analytics.totals.requests, analytics.totals.latencyMs.p95, analytics.storage.coldDbBytes)

        const summary = unwrap(await ts.analytics.getMetricsSummary(projectId, { range: '7d' }))
        console.log(summary.errorRate, summary.p99Ms)
        """;

    public const string S41 = """
        const hooks = ts.webhooks()
        """;

    public const string S42 = """

        const hook = unwrap(
          await hooks.create({
            url: 'https://example.com/hooks/terrascale',
            events: ['document.created', 'document.updated', 'backup.completed'],
            description: 'search indexer',
            database: 'main'
          })
        )
        console.log(hook.id)

        unwrap(await hooks.update(hook.id, { enabled: false }))
        const ping = unwrap(await hooks.test(hook.id))
        console.log(ping.status, ping.lastStatusCode)

        const page = unwrap(await hooks.listDeliveriesPage(hook.id, { limit: 20 }))
        for (const delivery of page.items) {
          console.log(delivery.eventType, delivery.status, delivery.attemptCount, delivery.lastStatusCode)
        }
        const older = unwrap(await hooks.listDeliveriesPage(hook.id, { limit: 20, before: page.nextCursor }))

        const rotated = unwrap(await hooks.rotateSecret(hook.id))
        console.log(rotated.previousSecretExpiresAt)

        const failed = page.items.find((d) => d.status === 'failed')
        if (failed !== undefined) {
          unwrap(await hooks.redeliver(hook.id, failed.id))
        }
        """;

    public const string S43 = """
        import { verifyWebhookSignature, WEBHOOK_SIGNATURE_HEADER } from '@terrascale/sdk'

        export async function handle(request: Request): Promise<Response> {
          const raw = await request.text()
          const verified = await verifyWebhookSignature(
            process.env.TS_WEBHOOK_SECRET ?? '',
            request.headers.get(WEBHOOK_SIGNATURE_HEADER),
            raw,
            { toleranceSeconds: 300 }
          )
          if (!verified.ok) {
            return new Response(verified.error.message, { status: 400 })
          }
          const event = JSON.parse(raw)
          console.log(event.type, verified.data.timestamp)
          return new Response(null, { status: 204 })
        }
        """;

    public const string S44 = """
        const oauthClient = unwrap(
          await sessionClient.oauthClients.create(projectId, { name: 'cli', redirectUris: ['http://127.0.0.1:7777/callback'] })
        )
        const clientId = oauthClient.client.clientId

        const discovery = unwrap(await ts.discovery.discovery())
        console.log(discovery.endpoints.oidcConfiguration, discovery.endpoints.openApi, discovery.regions.length)
        """;

    public const string S45 = """
        const tokens = unwrap(
          await ts.oauthClients.exchangeCode({
            clientId,
            code,
            redirectUri: 'http://127.0.0.1:7777/callback',
            codeVerifier: verifier
          })
        )
        const me = unwrap(await ts.oauthClients.getUserInfo(tokens.access_token))
        unwrap(await ts.oauthClients.revokeToken({ clientId, token: tokens.refresh_token ?? tokens.access_token }))
        """;

    public const string S46 = """
        const replica = createClient({
          url: 'https://fra.terrascale.tech',
          apiKey: process.env.TS_KEY ?? null,
          bookmark: ts.bookmark
        })

        const fresh = unwrap(await replica.db(projectId, 'main').collection(posts).get(post.id))
        """;

    public static readonly DocsCodeTab[] Group01 =
    [
        new("npm", "Shell", """
            git clone https://github.com/TerraScale/terrascale.git
            (cd terrascale/sdk/ts && bun install --frozen-lockfile && bun pm pack)
            npm install ./terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz
            """),
        new("pnpm", "Shell", """
            git clone https://github.com/TerraScale/terrascale.git
            (cd terrascale/sdk/ts && bun install --frozen-lockfile && bun pm pack)
            pnpm add ./terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz
            """),
        new("bun", "Shell", """
            git clone https://github.com/TerraScale/terrascale.git
            (cd terrascale/sdk/ts && bun install --frozen-lockfile && bun pm pack)
            bun add ./terrascale/sdk/ts/terrascale-sdk-0.1.0.tgz
            """),
    ];
}
