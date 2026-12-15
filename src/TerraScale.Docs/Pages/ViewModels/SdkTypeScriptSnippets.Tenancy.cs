namespace TerraScale.Docs.Pages.ViewModels;

internal static partial class SdkTypeScriptSnippets
{
    public const string TenancyTemplate = """
        import { defineCollection, field, toCreateRequest, type SchemaTemplateRequest } from '@terrascale/sdk'

        const tenancy = ts.tenancy(projectId)

        const projects = defineCollection({
          name: 'projects',
          mode: 'schema',
          fields: {
            name: field.text({ required: true, maxLength: 120 }),
            owner_user_id: field.text({ required: true })
          }
        })

        const tasks = defineCollection({
          name: 'tasks',
          mode: 'schema',
          fields: {
            title: field.text({ required: true, maxLength: 200 }),
            done: field.bool({ defaultValue: 'false' }),
            project_id: field.ref('projects', { required: true, onDelete: 'cascade' })
          }
        })

        const workspace: SchemaTemplateRequest = {
          name: 'workspace',
          version: 1,
          collections: [toCreateRequest(projects), toCreateRequest(tasks)]
        }
        unwrap(await tenancy.createSchemaTemplate(workspace))

        const stored = unwrap(await tenancy.getSchemaTemplate('workspace', 1))
        console.log(`${stored.name} v${stored.version}: ${stored.collections.length} collections`)
        """;

    public const string TenancyTypes = """
        unwrap(await tenancy.updateSettings({
          personalDatabases: false,
          types: [{
            key: 'organization',
            label: 'Organization',
            fields: [{ name: 'plan', type: 'text' }],
            databases: [{ name: 'main', template: 'workspace', version: 1 }]
          }]
        }))
        """;

    public const string TenancyProvision = """
        const { tenant, database } = unwrap(await tenancy.provisionTenantDatabase(
          { type: 'organization', externalId: organization.id, displayName: organization.name, attributes: { plan: 'pro' } },
          { name: 'main', template: 'workspace', version: 1 }
        ))

        const orgDb = tenancy.db(database)
        unwrap(await orgDb.collection('projects').insert({ name: 'Launch', owner_user_id: user.id }))
        """;

    public const string TenancyRollout = """
        import { defineCollection, toCreateRequest, type DatabaseDirectoryPage, type SchemaTemplateRequest } from '@terrascale/sdk'

        const activity = defineCollection({ name: 'activity', mode: 'schemaless' })
        const next: SchemaTemplateRequest = {
          ...workspace,
          version: 2,
          collections: [...workspace.collections, toCreateRequest(activity)]
        }
        unwrap(await tenancy.createSchemaTemplate(next))

        const targets: string[] = []
        let cursor: string | null = null
        do {
          const page: DatabaseDirectoryPage = unwrap(await tenancy.databaseDirectory({ tenantId: tenant.id, limit: 200, cursor }))
          for (const { database } of page.items) {
            if (database.tenant?.template === 'workspace' && (database.tenant.version ?? 0) < 2) {
              targets.push(database.name)
            }
          }
          cursor = page.nextCursor ?? null
        } while (cursor !== null)

        for (let start = 0; start < targets.length; start += 25) {
          const batch = targets.slice(start, start + 25)
          const review = unwrap(await tenancy.previewSchemaRollout('workspace', 2, batch))
          for (const item of review.items) {
            if (item.state === 'blocked' || item.state === 'failed') {
              console.warn(item.database, item.error, item.changes)
            }
          }

          const ready = review.items.filter((item) => item.state === 'planned' || item.state === 'pending').map((item) => item.database)
          if (ready.length > 0) {
            const applied = unwrap(await tenancy.applySchemaRollout('workspace', 2, ready))
            console.log(`${applied.items.filter((item) => item.state === 'applied').length} of ${ready.length} applied`)
          }
        }
        """;

    public const string PersonalDatabase = """
        const personal = await tenancy.getPersonalDatabase('notes', session.userId)
        if (!personal.ok) {
          switch (personal.error.code) {
            case 'personal_database_pending':
              return Response.json({ status: 'setting_up' }, { status: 503, headers: { 'Retry-After': String(personal.error.retryAfterSeconds ?? 5) } })
            case 'personal_databases_disabled':
            case 'personal_database_blocked':
              return Response.json({ status: 'unavailable', reason: personal.error.message }, { status: 409 })
            default:
              return Response.json({ status: 'error' }, { status: personal.error.status ?? 500 })
          }
        }

        const notes = tenancy.db(personal.data).collection('notes')
        unwrap(await notes.insert({ title: 'First note' }))
        """;

    public const string ProvisioningIssues = """
        const issues = unwrap(await tenancy.listProvisioningIssues({ limit: 50 }))
        for (const issue of issues.items) {
          console.log(`${issue.displayName}: ${issue.reason} after ${issue.attempts} attempts, next ${issue.nextAttemptAt}`)
          const retried = await tenancy.retryProvisioning(issue.id)
          console.log(retried.ok ? `${retried.data.id} is ${retried.data.state}` : retried.error.code)
        }
        """;

    public const string RolloutJobs = """
        import type { SchemaRolloutJobRequest } from '@terrascale/sdk'

        const selector: SchemaRolloutJobRequest = { template: 'workspace', version: 2, environment: 'production', fromVersion: 1 }
        const preview = unwrap(await tenancy.createSchemaRolloutJob(selector))
        console.log(`Preview ${preview.id}: ${preview.state}`)

        for (const job of unwrap(await tenancy.listSchemaRolloutJobs({ limit: 20 })).items) {
          console.log(`${job.id} ${job.state}: ${job.applied} applied, ${job.pending} pending, ${job.blocked} blocked, ${job.failed} failed of ${job.processed}`)
        }

        const rollout = unwrap(await tenancy.createSchemaRolloutJob({ ...selector, preview: false }))
        unwrap(await tenancy.pauseSchemaRolloutJob(rollout.id))
        unwrap(await tenancy.resumeSchemaRolloutJob(rollout.id))
        """;

    public const string DirectoryAcrossTenants = """
        import { MAX_RESOLVE_DATABASES } from '@terrascale/sdk'

        const outdated = unwrap(await tenancy.databaseDirectory({
          search: 'main',
          limit: 50,
          acrossTenants: true,
          template: 'workspace',
          version: 1
        }))
        for (const entry of outdated.items) {
          console.log(entry.tenantDisplayName, entry.tenantType, entry.database.name, entry.storageState)
        }

        const names = outdated.items.slice(0, MAX_RESOLVE_DATABASES).map((entry) => entry.database.name)
        const pinned = unwrap(await tenancy.resolveDatabases(names))
        """;
}
