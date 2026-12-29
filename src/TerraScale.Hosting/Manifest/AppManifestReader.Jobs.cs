using System.Text.Json;
using TerraScale.Engine;

namespace TerraScale.Hosting;

public static partial class AppManifestReader
{
    private static HostingError? ReadCrons(
        Dictionary<string, JsonElement> root,
        out IReadOnlyList<AppCronBinding> crons)
    {
        var list = new List<AppCronBinding>();
        crons = list;
        if (!root.TryGetValue("crons", out var cronsEl))
        {
            return null;
        }

        if (cronsEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("crons must be an array.");
        }

        if (cronsEl.GetArrayLength() > MaxCrons)
        {
            return HostingError.Invalid($"crons cannot contain more than {MaxCrons} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in cronsEl.EnumerateArray())
        {
            var itemPath = $"crons[{index}]";
            var err = ReadObjectProperties(item, itemPath, CronKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            var nameRes = ReadRequiredString(props, "name", itemPath);
            if (nameRes.Error is not null)
            {
                return nameRes.Error;
            }

            var cronName = nameRes.Value!;
            if (!AppValidation.IsField(cronName))
            {
                return HostingError.Invalid($"{itemPath}.name must be 1 to 63 lowercase ASCII letters, digits, hyphens or underscores, starting with a letter.");
            }

            if (!seen.Add(cronName))
            {
                return HostingError.Invalid($"{itemPath}.name duplicates \"{cronName}\". Give each cron job a unique name.");
            }

            var scheduleRes = ReadRequiredString(props, "schedule", itemPath);
            if (scheduleRes.Error is not null)
            {
                return scheduleRes.Error;
            }

            var timezone = "UTC";
            if (props.TryGetValue("timezone", out var tzEl))
            {
                if (tzEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(tzEl.GetString()))
                {
                    return HostingError.Invalid($"{itemPath}.timezone must be a non-empty IANA timezone identifier such as \"UTC\" or \"America/Sao_Paulo\".");
                }

                timezone = tzEl.GetString()!;
            }

            var parsed = CronSchedule.Parse(scheduleRes.Value!, timezone) switch
            {
                CronSchedule => (HostingError?)null,
                HostingError error => HostingError.Invalid($"{itemPath}: {error.Message}"),
            };
            if (parsed is not null)
            {
                return parsed;
            }

            var exportRes = ReadRequiredString(props, "export", itemPath);
            if (exportRes.Error is not null)
            {
                return exportRes.Error;
            }

            if (!IsExportName(exportRes.Value))
            {
                return HostingError.Invalid($"{itemPath}.export must match ^[a-z][a-z0-9_]{{0,63}}$.");
            }

            list.Add(new AppCronBinding(cronName, scheduleRes.Value!, timezone, exportRes.Value!));
            index++;
        }

        return null;
    }

    private static HostingError? ReadQueues(
        Dictionary<string, JsonElement> root,
        IReadOnlyDictionary<string, AppDatabaseBinding> databases,
        AppManifestLimits limits,
        out IReadOnlyList<AppQueueBinding> queues)
    {
        var list = new List<AppQueueBinding>();
        queues = list;
        if (!root.TryGetValue("queues", out var queuesEl))
        {
            return null;
        }

        if (queuesEl.ValueKind != JsonValueKind.Array)
        {
            return HostingError.Invalid("queues must be an array.");
        }

        if (queuesEl.GetArrayLength() > MaxQueues)
        {
            return HostingError.Invalid($"queues cannot contain more than {MaxQueues} entries.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var item in queuesEl.EnumerateArray())
        {
            var itemPath = $"queues[{index}]";
            var err = ReadObjectProperties(item, itemPath, QueueKeys, out var props);
            if (err is not null)
            {
                return err;
            }

            var nameRes = ReadRequiredString(props, "name", itemPath);
            if (nameRes.Error is not null)
            {
                return nameRes.Error;
            }

            var queueName = nameRes.Value!;
            if (!IsQueueName(queueName))
            {
                return HostingError.Invalid($"{itemPath}.name must be 1 to {MaxQueueNameLength} characters using ASCII letters, digits, '_', '-', '.' or ':'.");
            }

            if (!seen.Add(queueName))
            {
                return HostingError.Invalid($"{itemPath}.name duplicates \"{queueName}\". Give each queue a unique name.");
            }

            var dbRes = ReadRequiredString(props, "database", itemPath);
            if (dbRes.Error is not null)
            {
                return dbRes.Error;
            }

            var dbBindingName = dbRes.Value!;
            if (!Identifiers.IsValidName(dbBindingName))
            {
                return HostingError.Invalid($"{itemPath}.database must be a valid database binding name.");
            }

            if (!databases.TryGetValue(dbBindingName, out var dbBinding))
            {
                return HostingError.Invalid($"{itemPath}.database references unknown binding \"{dbBindingName}\". Declare it in databases with access \"write\".");
            }

            if (dbBinding.Access != AppAccess.Write)
            {
                return HostingError.Invalid($"{itemPath}.database \"{dbBindingName}\" has read-only access. Set databases.{dbBindingName}.access to \"write\".");
            }

            if (dbBinding.Tenant)
            {
                return HostingError.Invalid($"{itemPath}.database \"{dbBindingName}\" is a tenant binding. Bind queues to a shared non-tenant write database.");
            }

            var exportRes = ReadRequiredString(props, "export", itemPath);
            if (exportRes.Error is not null)
            {
                return exportRes.Error;
            }

            if (!IsExportName(exportRes.Value))
            {
                return HostingError.Invalid($"{itemPath}.export must match ^[a-z][a-z0-9_]{{0,63}}$.");
            }

            var attemptsErr = ReadOptionalInt(props, "maxAttempts", itemPath, 5, 1, MaxQueueAttempts, out var maxAttempts);
            if (attemptsErr is not null)
            {
                return attemptsErr;
            }

            var maxConc = Math.Min(MaxQueueConcurrency, limits.Concurrency);
            var concErr = ReadOptionalInt(props, "concurrency", itemPath, 1, 1, maxConc, out var concurrency);
            if (concErr is not null)
            {
                return concErr;
            }

            list.Add(new AppQueueBinding(queueName, dbBindingName, exportRes.Value!, maxAttempts, concurrency));
            index++;
        }

        return null;
    }

}
