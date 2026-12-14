using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.PlatformMigration;

internal readonly record struct SyntheticResult(int ExitCode, string Message);

internal static class SyntheticData
{
    public const string MarkerFile = "synthetic-platform-data.marker";

    private const string System = PlatformMigrationLayout.SystemDb;
    private const string Auth = PlatformMigrationLayout.AuthDb;
    private const string Dashboard = PlatformMigrationLayout.DashboardDb;

    public static async ValueTask<SyntheticResult> RunAsync(Arguments arguments, TimeProvider time, CancellationToken cancellationToken)
    {
        var data = Path.GetFullPath(arguments.Data);
        if (string.Equals(arguments.Command, "seed", StringComparison.Ordinal))
        {
            if (Directory.Exists(data) && Directory.EnumerateFileSystemEntries(data).Any())
            {
                return new SyntheticResult(2, $"refused: '{data}' is not empty; seed only creates new disposable directories.");
            }

            Directory.CreateDirectory(Path.Combine(data, "dbs"));
            await File.WriteAllTextAsync(Path.Combine(data, MarkerFile), "synthetic", cancellationToken);
        }
        else if (!File.Exists(Path.Combine(data, MarkerFile)))
        {
            return new SyntheticResult(2, $"refused: '{data}' was not created by seed.");
        }

        if (string.Equals(arguments.Command, "tamper", StringComparison.Ordinal))
        {
            await using var staging = new DocumentEngine(Path.Combine(Path.GetFullPath(arguments.Run), "staging"), time, arguments.Node);
            var first = await FirstIdAsync(staging, Auth, "users", cancellationToken);
            var tampered = await Require(staging.UpdateDocumentAsync(Auth, "users", first, Json(new() { ["name"] = "tampered" }), cancellationToken: cancellationToken));
            return new SyntheticResult(0, $"tampered staging users/{tampered}");
        }

        await using var engine = new DocumentEngine(data, time, arguments.Node);
        var seeder = new Seeder(engine, time);
        var summary = arguments.Command switch
        {
            "seed" => await seeder.SeedAsync(arguments.Users, cancellationToken),
            "mutate" => await seeder.MutateLegacyAsync(cancellationToken),
            "mutate-split" => await seeder.MutateSplitAsync(cancellationToken),
            "orphan-split" => await seeder.OrphanSplitAsync(cancellationToken),
            var other => $"unknown synthetic command {other}",
        };
        return new SyntheticResult(0, summary);
    }

    public static JsonElement Json(Dictionary<string, object?> values) => JsonSerializer.SerializeToElement(values, ServerJson.Options);

    public static async ValueTask<string> Require(ValueTask<WriteDocumentOutcome> pending) =>
        await pending switch
        {
            StoredDocument document => document.Id,
            CollectionNotFound missing => throw new InvalidOperationException($"collection {missing.Name} is missing"),
            DocumentNotFound missing => throw new InvalidOperationException($"document {missing.Id} is missing"),
            EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
            UniqueConstraintFailure unique => throw new InvalidOperationException(unique.Detail),
            ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
            StorageFailure failure => throw new InvalidOperationException(failure.Detail),
        };

    public static async ValueTask<string> FirstIdAsync(DocumentEngine engine, string databaseKey, string collection, CancellationToken cancellationToken) =>
        await engine.QueryAsync(databaseKey, collection, new QueryRequest(Sort: [new SortSpec("id")], Limit: 1, IncludeTotal: false), cancellationToken) switch
        {
            QueryResponse { Items.Count: > 0 } page => page.Items[0].Id,
            QueryResponse => throw new InvalidOperationException($"{databaseKey}.{collection} is empty"),
            CollectionNotFound missing => throw new InvalidOperationException($"collection {missing.Name} is missing"),
            EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
            StorageFailure failure => throw new InvalidOperationException(failure.Detail),
        };

    private sealed class Seeder(DocumentEngine engine, TimeProvider time)
    {
        private static FieldDefinition Ref(string name, string target, OnDeleteAction onDelete = OnDeleteAction.Cascade, bool required = true, bool unique = false) =>
            new(name, FieldType.Ref, Required: required, Unique: unique, RefCollection: target, OnDelete: onDelete);

        private static FieldDefinition Text(string name, bool required = true, bool unique = false) =>
            new(name, FieldType.Text, Required: required, Unique: unique);

        private static readonly CreateCollectionRequest[] Collections =
        [
            new("users", CollectionMode.Schema, [Text("email", unique: true), Text("name"), Text("password_hash"), new("email_verified", FieldType.Bool)]),
            new("sessions", CollectionMode.Schema, [Ref("user_id", "users"), Text("token_hash", unique: true), new("expires_at", FieldType.DateTime, Required: true)]),
            new("projects", CollectionMode.Schema, [Ref("owner_id", "users"), Text("name")], [new IndexDefinition("owner_name", ["owner_id", "name"], Unique: true)]),
            new("plans", CollectionMode.Schema, [Text("name")]),
            new("subscriptions", CollectionMode.Schema, [Ref("user_id", "users", unique: true), Ref("plan_id", "plans", OnDeleteAction.Restrict), Text("status")]),
            new("request_budgets", CollectionMode.Schema, [Ref("user_id", "users"), new("monthly_limit", FieldType.Whole, Required: true)]),
            new("request_alerts", CollectionMode.Schema, [Ref("user_id", "users"), new("threshold", FieldType.Whole, Required: true)]),
            new("project_members", CollectionMode.Schema, [Ref("project_id", "projects"), Ref("user_id", "users"), Text("role")]),
            new("oauth_clients", CollectionMode.Schema, [Ref("project_id", "projects"), Text("name")]),
            new("oauth_refresh_tokens", CollectionMode.Schema, [Ref("user_id", "users"), Ref("client_id", "oauth_clients"), Text("token_hash", unique: true), new("revoked", FieldType.Bool, Required: true)]),
            new("auth_ledger", CollectionMode.Schemaless),
            new("api_keys", CollectionMode.Schema, [Ref("project_id", "projects"), Text("name"), Text("key_hash", unique: true)]),
            new("api_key_ledger", CollectionMode.Schemaless),
            new("databases", CollectionMode.Schema, [Ref("project_id", "projects"), Text("name")], [new IndexDefinition("project_db_name", ["project_id", "name"], Unique: true)]),
            new("feature_gates", CollectionMode.Hybrid, [Ref("project_id", "projects"), Ref("parent", "feature_gates", required: false), Text("key")]),
        ];

        public async ValueTask<string> SeedAsync(int users, CancellationToken cancellationToken)
        {
            foreach (var definition in Collections)
            {
                var created = await engine.CreateCollectionAsync(System, definition, cancellationToken);
                _ = created switch
                {
                    CollectionDefinition => true,
                    CollectionAlreadyExists => true,
                    EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                    StorageFailure failure => throw new InvalidOperationException(failure.Detail),
                };
            }

            var plan = await Require(engine.InsertDocumentAsync(System, "plans", Json(new() { ["name"] = "free" }), "plan0free", cancellationToken));
            for (var index = 0; index < users; index++)
            {
                await SeedUserAsync(System, index, plan, legacy: true, cancellationToken);
            }

            return $"seeded {users} synthetic accounts into {System}";
        }

        private async ValueTask<string> SeedUserAsync(string userDb, int index, string plan, bool legacy, CancellationToken cancellationToken)
        {
            var label = index.ToString("D4", CultureInfo.InvariantCulture);
            var expires = time.GetUtcNow().AddDays(30).ToString("O", CultureInfo.InvariantCulture);
            var user = await Require(engine.InsertDocumentAsync(userDb, "users", Json(new()
            {
                ["email"] = $"synthetic-{label}-{Guid.NewGuid():N}@example.invalid",
                ["name"] = $"Synthetic {label}",
                ["password_hash"] = $"synthetic-hash-{label}",
                ["email_verified"] = index % 2 == 0,
            }), cancellationToken: cancellationToken));
            for (var session = 0; session < 2; session++)
            {
                await Require(engine.InsertDocumentAsync(userDb, "sessions", Json(new()
                {
                    ["user_id"] = user,
                    ["token_hash"] = $"session-{Guid.NewGuid():N}",
                    ["expires_at"] = expires,
                }), cancellationToken: cancellationToken));
            }

            var project = await Require(engine.InsertDocumentAsync(System, "projects", Json(new() { ["owner_id"] = user, ["name"] = $"project-{label}" }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "project_members", Json(new() { ["project_id"] = project, ["user_id"] = user, ["role"] = "owner" }), cancellationToken: cancellationToken));
            if (!legacy)
            {
                return user;
            }

            await Require(engine.InsertDocumentAsync(System, "subscriptions", Json(new() { ["user_id"] = user, ["plan_id"] = plan, ["status"] = "active" }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "request_budgets", Json(new() { ["user_id"] = user, ["monthly_limit"] = 1000 + index }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "request_alerts", Json(new() { ["user_id"] = user, ["threshold"] = 80 }), cancellationToken: cancellationToken));
            var client = await Require(engine.InsertDocumentAsync(System, "oauth_clients", Json(new() { ["project_id"] = project, ["name"] = $"client-{label}" }), cancellationToken: cancellationToken));
            var refresh = await Require(engine.InsertDocumentAsync(System, "oauth_refresh_tokens", Json(new()
            {
                ["user_id"] = user,
                ["client_id"] = client,
                ["token_hash"] = $"refresh-{Guid.NewGuid():N}",
                ["revoked"] = index % 3 == 0,
            }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "auth_ledger", Json(new()
            {
                ["kind"] = "session",
                ["subject"] = refresh,
                ["user_id"] = user,
                ["cutoff_hlc"] = index,
            }), $"s_{label}{Guid.NewGuid():N}"[..30], cancellationToken));
            var key = await Require(engine.InsertDocumentAsync(System, "api_keys", Json(new() { ["project_id"] = project, ["name"] = "default", ["key_hash"] = $"key-{Guid.NewGuid():N}" }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "api_key_ledger", Json(new() { ["key_id"] = key, ["revoked_at"] = index % 4 == 0 ? expires : null }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "databases", Json(new() { ["project_id"] = project, ["name"] = "main" }), cancellationToken: cancellationToken));
            var parent = await Require(engine.InsertDocumentAsync(System, "feature_gates", Json(new() { ["project_id"] = project, ["key"] = "root", ["note"] = "hybrid extra" }), $"zz{label}parent", cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "feature_gates", Json(new() { ["project_id"] = project, ["parent"] = parent, ["key"] = "child" }), $"aa{label}child", cancellationToken));
            return user;
        }

        public async ValueTask<string> MutateLegacyAsync(CancellationToken cancellationToken)
        {
            var added = await SeedUserAsync(System, 9000 + (int)(time.GetTimestamp() % 900), "plan0free", legacy: true, cancellationToken);
            var renamed = await FirstIdAsync(engine, System, "users", cancellationToken);
            await Require(engine.UpdateDocumentAsync(System, "users", renamed, Json(new() { ["name"] = "Renamed after snapshot" }), cancellationToken: cancellationToken));
            var token = await FirstIdAsync(engine, System, "oauth_refresh_tokens", cancellationToken);
            await Require(engine.UpdateDocumentAsync(System, "oauth_refresh_tokens", token, Json(new() { ["revoked"] = true }), cancellationToken: cancellationToken));
            await Require(engine.InsertDocumentAsync(System, "auth_ledger", Json(new() { ["kind"] = "session", ["subject"] = token, ["cutoff_hlc"] = 99 }), cancellationToken: cancellationToken));
            var session = await FirstIdAsync(engine, System, "sessions", cancellationToken);
            var deleted = await engine.DeleteDocumentAsync(System, "sessions", session, cancellationToken) switch
            {
                DocumentDeleted deletedSession => deletedSession.Id,
                CollectionNotFound missing => throw new InvalidOperationException(missing.Name),
                DocumentNotFound missing => throw new InvalidOperationException(missing.Id),
                ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };
            var owner = await LastIdAsync(System, "users", cancellationToken);
            var removed = await engine.DeleteDocumentAsync(System, "users", owner, cancellationToken) switch
            {
                DocumentDeleted gone => gone.Id,
                CollectionNotFound missing => throw new InvalidOperationException(missing.Name),
                DocumentNotFound missing => throw new InvalidOperationException(missing.Id),
                ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };
            return $"legacy changes: added user {added}, renamed {renamed}, revoked {token}, deleted session {deleted}, deleted account {removed} with cascades";
        }

        private async ValueTask<string> LastIdAsync(string databaseKey, string collection, CancellationToken cancellationToken) =>
            await engine.QueryAsync(databaseKey, collection, new QueryRequest(Sort: [new SortSpec("id", SortDirection.Desc)], Limit: 1, IncludeTotal: false), cancellationToken) switch
            {
                QueryResponse { Items.Count: > 0 } page => page.Items[0].Id,
                QueryResponse => throw new InvalidOperationException($"{databaseKey}.{collection} is empty"),
                CollectionNotFound missing => throw new InvalidOperationException($"collection {missing.Name} is missing"),
                EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };

        public async ValueTask<string> MutateSplitAsync(CancellationToken cancellationToken)
        {
            var owner = await FirstIdAsync(engine, Auth, "users", cancellationToken);
            await SplitStartupAsync(owner, cancellationToken);
            var added = await SeedUserAsync(Auth, 9900 + (int)(time.GetTimestamp() % 90), "plan0free", legacy: false, cancellationToken);
            var renamed = await FirstIdAsync(engine, Auth, "users", cancellationToken);
            await Require(engine.UpdateDocumentAsync(Auth, "users", renamed, Json(new() { ["name"] = "Renamed after cutover" }), cancellationToken: cancellationToken));
            var token = await FirstIdAsync(engine, Auth, "oauth_refresh_tokens", cancellationToken);
            await Require(engine.UpdateDocumentAsync(Auth, "oauth_refresh_tokens", token, Json(new() { ["revoked"] = true }), cancellationToken: cancellationToken));
            var session = await FirstIdAsync(engine, Auth, "sessions", cancellationToken);
            var deleted = await DeleteAsync(Auth, "sessions", session, cancellationToken);
            var victim = await VictimAsync(owner, cancellationToken);
            var dependents = await LinkVictimAsync(owner, victim, cancellationToken);
            var erased = await DeleteAccountAsync(victim, cancellationToken);
            return $"split changes: added user {added} with a project owned by plain id, renamed {renamed}, revoked {token}, deleted session {deleted}, "
                + $"deleted account {victim} after linking {dependents} dependents and erasing {erased} rows the way the split server does";
        }

        public async ValueTask<string> OrphanSplitAsync(CancellationToken cancellationToken)
        {
            var owner = await FirstIdAsync(engine, Auth, "users", cancellationToken);
            await SplitStartupAsync(owner, cancellationToken);
            var victim = await VictimAsync(owner, cancellationToken);
            var erased = await DeleteAccountAsync(victim, cancellationToken);
            var late = await Require(engine.InsertDocumentAsync(System, "request_alerts", Json(new() { ["user_id"] = victim, ["threshold"] = 90 }), cancellationToken: cancellationToken));
            return $"split drift: deleted account {victim} with {erased} rows, then a late request_alerts/{late} still names it";
        }

        private async ValueTask SplitStartupAsync(string owner, CancellationToken cancellationToken)
        {
            await AddFieldAsync(Auth, "users", new FieldDefinition("failed_login_attempts", FieldType.Whole), cancellationToken);
            await AddFieldAsync(Auth, "users", new FieldDefinition("login_locked_until", FieldType.DateTime), cancellationToken);
            await EnsureAsync(System, new CreateCollectionRequest("project_file_purges", CollectionMode.Schema, [Text("project_id")]), cancellationToken);
            await EnsureAsync(System, new CreateCollectionRequest(
                "personal_tenant_jobs",
                CollectionMode.Schema,
                [Ref("project_id", "projects"), Text("app_id"), Text("user_id"), Text("state"), new("attempts", FieldType.Whole, Required: true), new("next_attempt_ms", FieldType.Whole, Required: true)],
                [new IndexDefinition("personal_job_due", ["next_attempt_ms"])]), cancellationToken);
            await EnsureAsync(System, new CreateCollectionRequest("personal_tenant_progress", CollectionMode.Schema, [Text("cursor", required: false), new("completed", FieldType.Bool, Required: true)]), cancellationToken);
            _ = await engine.CreateEmptyDatabaseAsync(Dashboard, cancellationToken) switch
            {
                DbCreatedEmpty => true,
                DbAlreadyLocal => true,
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };
            await EnsureAsync(Dashboard, new CreateCollectionRequest(
                "directory_views",
                CollectionMode.Schema,
                [Text("project_id"), Text("name"), Text("created_by"), Text("updated_by")],
                [new IndexDefinition("project_view_name", ["project_id", "name"], Unique: true)]), cancellationToken);
            await EnsureAsync(Dashboard, new CreateCollectionRequest("directory_defaults", CollectionMode.Schema, [Text("project_id", unique: true), Text("view_id"), Text("updated_by")]), cancellationToken);
            await Require(engine.UpsertDocumentAsync(System, "projects", PlatformMigrationLayout.ReservedProjectId, Json(new() { ["owner_id"] = owner, ["name"] = "terrascale" }), cancellationToken));
            foreach (var (id, name) in ((string, string)[])[
                ("00000000000000000000000002", "system"),
                (PlatformMigrationLayout.ReservedAuthDatabaseId, PlatformMigrationLayout.ReservedAuthDatabaseName),
                (PlatformMigrationLayout.ReservedDashboardDatabaseId, PlatformMigrationLayout.ReservedDashboardDatabaseName)])
            {
                await Require(engine.UpsertDocumentAsync(System, "databases", id, Json(new() { ["project_id"] = PlatformMigrationLayout.ReservedProjectId, ["name"] = name }), cancellationToken));
            }

            var view = await Require(engine.InsertDocumentAsync(Dashboard, "directory_views", Json(new()
            {
                ["project_id"] = PlatformMigrationLayout.ReservedProjectId,
                ["name"] = "production",
                ["created_by"] = owner,
                ["updated_by"] = owner,
            }), cancellationToken: cancellationToken));
            await Require(engine.UpsertDocumentAsync(Dashboard, "directory_defaults", PlatformMigrationLayout.ReservedProjectId, Json(new()
            {
                ["project_id"] = PlatformMigrationLayout.ReservedProjectId,
                ["view_id"] = view,
                ["updated_by"] = owner,
            }), cancellationToken));
        }

        private async ValueTask<string> VictimAsync(string owner, CancellationToken cancellationToken)
        {
            foreach (var user in await IdsWhereAsync(Auth, "users", null, null, cancellationToken))
            {
                if (!string.Equals(user, owner, StringComparison.Ordinal)
                    && (await IdsWhereAsync(System, "subscriptions", "user_id", user, cancellationToken)).Count > 0
                    && (await IdsWhereAsync(Auth, "oauth_refresh_tokens", "user_id", user, cancellationToken)).Count > 0)
                {
                    return user;
                }
            }

            throw new InvalidOperationException("no synthetic account has the full set of dependents");
        }

        private async ValueTask<int> LinkVictimAsync(string owner, string victim, CancellationToken cancellationToken)
        {
            var ownerProject = (await IdsWhereAsync(System, "projects", "owner_id", owner, cancellationToken))
                .First(id => !string.Equals(id, PlatformMigrationLayout.ReservedProjectId, StringComparison.Ordinal));
            await Require(engine.InsertDocumentAsync(System, "project_members", Json(new() { ["project_id"] = ownerProject, ["user_id"] = victim, ["role"] = "member" }), cancellationToken: cancellationToken));
            var linked = 1;
            foreach (var project in await IdsWhereAsync(System, "projects", "owner_id", victim, cancellationToken))
            {
                foreach (var client in await IdsWhereAsync(Auth, "oauth_clients", "project_id", project, cancellationToken))
                {
                    await Require(engine.InsertDocumentAsync(Auth, "oauth_refresh_tokens", Json(new()
                    {
                        ["user_id"] = owner,
                        ["client_id"] = client,
                        ["token_hash"] = $"refresh-{Guid.NewGuid():N}",
                        ["revoked"] = false,
                    }), cancellationToken: cancellationToken));
                    linked++;
                }
            }

            await Require(engine.InsertDocumentAsync(System, "personal_tenant_jobs", Json(new()
            {
                ["project_id"] = PlatformMigrationLayout.ReservedProjectId,
                ["app_id"] = "console",
                ["user_id"] = victim,
                ["state"] = "pending",
                ["attempts"] = 0,
                ["next_attempt_ms"] = time.GetUtcNow().ToUnixTimeMilliseconds(),
            }), cancellationToken: cancellationToken));
            return linked + 1;
        }

        private async ValueTask<int> DeleteAccountAsync(string victim, CancellationToken cancellationToken)
        {
            var erased = 0;
            foreach (var project in await IdsWhereAsync(System, "projects", "owner_id", victim, cancellationToken))
            {
                foreach (var database in await IdsWhereAsync(System, "databases", "project_id", project, cancellationToken))
                {
                    await DeleteAsync(System, "databases", database, cancellationToken);
                    erased++;
                }

                foreach (var client in await IdsWhereAsync(Auth, "oauth_clients", "project_id", project, cancellationToken))
                {
                    await DeleteAsync(Auth, "oauth_clients", client, cancellationToken);
                    erased++;
                }

                await TransactAsync(System, [
                    new TransactionOperation(TransactionOpKind.Delete, "projects", project),
                    new TransactionOperation(TransactionOpKind.Create, "project_file_purges", Data: Json(new() { ["project_id"] = project })),
                ], cancellationToken);
                erased++;
            }

            foreach (var collection in (string[])["project_members", "subscriptions", "request_budgets", "request_alerts"])
            {
                foreach (var row in await IdsWhereAsync(System, collection, "user_id", victim, cancellationToken))
                {
                    await DeleteAsync(System, collection, row, cancellationToken);
                    erased++;
                }
            }

            var expires = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero).ToString("O", CultureInfo.InvariantCulture);
            await TransactAsync(Auth, [
                new TransactionOperation(TransactionOpKind.Create, "auth_ledger", $"d_{victim}", Json(new()
                {
                    ["kind"] = "deleted",
                    ["subject"] = victim,
                    ["node"] = "node-a",
                    ["expires_at"] = expires,
                    ["created_at"] = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                    ["user_id"] = victim,
                })),
                new TransactionOperation(TransactionOpKind.Delete, "users", victim),
            ], cancellationToken);
            return erased + 1;
        }

        private async ValueTask<IReadOnlyList<string>> IdsWhereAsync(string databaseKey, string collection, string? field, string? value, CancellationToken cancellationToken)
        {
            var where = field is null ? null : new FilterNode(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));
            return await engine.QueryAsync(databaseKey, collection, new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: 500, IncludeTotal: false), cancellationToken) switch
            {
                QueryResponse page => page.Items.Select(static document => document.Id).ToArray(),
                CollectionNotFound => [],
                EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };
        }

        private async ValueTask<string> DeleteAsync(string databaseKey, string collection, string id, CancellationToken cancellationToken) =>
            await engine.DeleteDocumentAsync(databaseKey, collection, id, cancellationToken) switch
            {
                DocumentDeleted gone => gone.Id,
                CollectionNotFound missing => throw new InvalidOperationException(missing.Name),
                DocumentNotFound missing => throw new InvalidOperationException(missing.Id),
                ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };

        private async ValueTask TransactAsync(string databaseKey, TransactionOperation[] operations, CancellationToken cancellationToken) =>
            _ = await engine.ExecuteTransactionAsync(databaseKey, new TransactionRequest(operations), cancellationToken) switch
            {
                TransactionResponse response => response.Results.Count,
                CollectionNotFound missing => throw new InvalidOperationException(missing.Name),
                DocumentNotFound missing => throw new InvalidOperationException(missing.Id),
                EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                UniqueConstraintFailure unique => throw new InvalidOperationException(unique.Detail),
                ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };

        private async ValueTask EnsureAsync(string databaseKey, CreateCollectionRequest definition, CancellationToken cancellationToken) =>
            _ = await engine.CreateCollectionAsync(databaseKey, definition, cancellationToken) switch
            {
                CollectionDefinition => true,
                CollectionAlreadyExists => true,
                EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };

        private async ValueTask AddFieldAsync(string databaseKey, string collection, FieldDefinition field, CancellationToken cancellationToken) =>
            _ = await engine.AddFieldAsync(databaseKey, collection, field, cancellationToken) switch
            {
                CollectionDefinition => true,
                CollectionNotFound missing => throw new InvalidOperationException(missing.Name),
                EngineValidationFailure invalid => throw new InvalidOperationException(invalid.Message),
                UniqueConstraintFailure unique => throw new InvalidOperationException(unique.Detail),
                ForeignKeyFailure foreignKey => throw new InvalidOperationException(foreignKey.Detail),
                StorageFailure failure => throw new InvalidOperationException(failure.Detail),
            };
    }
}
