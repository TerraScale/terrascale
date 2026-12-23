using System.Text;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record SecretValue(string Value);

public readonly union SecretReadOutcome(SecretValue, StoreMissing, StoreFailed);

public sealed class FunctionSecrets(FunctionStore store, CryptoService crypto, TimeProvider time)
{
    public const int MaxValueBytes = 8 * 1024;
    public const int MaxPerEnvironment = 200;
    public static readonly TimeSpan ReadMarkInterval = TimeSpan.FromMinutes(5);

    public static string Id(string projectId, string environment, string name) => FunctionStore.Id(projectId, environment, name);

    public async ValueTask<FunctionResult<IReadOnlyList<SecretRecord>>> ListAsync(string projectId, string? environment, CancellationToken cancellationToken) =>
        await store.ListAllAsync<SecretRecord>(FunctionStore.Secrets, new StoreKeys(projectId, null, environment), 2000, cancellationToken) switch
        {
            StorePage<SecretRecord> page => page.Items.Where(secret => environment is null || secret.Environment == environment).OrderBy(static secret => secret.Name, StringComparer.Ordinal).ToList(),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };

    public async ValueTask<FunctionResult<SecretRecord>> PutAsync(string projectId, string environment, string name, string? value, CreatorRecord by, CancellationToken cancellationToken)
    {
        if (!FunctionNames.IsSecret(name))
        {
            return FunctionProblem.Invalid("Secret names match ^[A-Z_][A-Z0-9_]{0,63}$.");
        }

        if (value is null || value.Length == 0)
        {
            return FunctionProblem.Invalid("A secret needs a value.");
        }

        if (Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
        {
            return FunctionProblem.Invalid($"A secret value is at most {MaxValueBytes} bytes.");
        }

        var existing = await store.GetAsync<SecretRecord>(FunctionStore.Secrets, Id(projectId, environment, name), cancellationToken);
        if (existing is StoreFailed readFailed)
        {
            return FunctionProblem.Storage(readFailed);
        }

        if (existing is StoreMissing)
        {
            switch (await ListAsync(projectId, environment, cancellationToken))
            {
                case IReadOnlyList<SecretRecord> all when all.Count >= MaxPerEnvironment:
                    return FunctionProblem.PlanLimit($"An environment holds at most {MaxPerEnvironment} secrets.");
                case IReadOnlyList<SecretRecord>:
                    break;
                case FunctionProblem problem:
                    return problem;
            }
        }

        var record = new SecretRecord(projectId, environment, name, crypto.EncryptSecret(value), time.GetUtcNow(), by, existing is SecretRecord previous ? previous.LastReadAt : null);
        return await store.PutAsync(FunctionStore.Secrets, Id(projectId, environment, name), new StoreKeys(projectId, null, environment), record, cancellationToken) switch
        {
            StoreWritten => record,
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<FunctionResult<SecretRecord>> DeleteAsync(string projectId, string environment, string name, CancellationToken cancellationToken)
    {
        var found = await store.GetAsync<SecretRecord>(FunctionStore.Secrets, Id(projectId, environment, name), cancellationToken);
        return found switch
        {
            SecretRecord record => await store.DeleteAsync(FunctionStore.Secrets, Id(projectId, environment, name), cancellationToken) switch
            {
                StoreWritten => record,
                StoreFailed failed => FunctionProblem.Storage(failed),
            },
            StoreMissing => FunctionProblem.NotFound("secret_missing", $"The secret {name} is not set in {environment}."),
            StoreFailed failed => FunctionProblem.Storage(failed),
        };
    }

    public async ValueTask<SecretReadOutcome> ReadAsync(string projectId, string environment, string name, CancellationToken cancellationToken)
    {
        var found = await store.GetAsync<SecretRecord>(FunctionStore.Secrets, Id(projectId, environment, name), cancellationToken);
        switch (found)
        {
            case SecretRecord record:
                var now = time.GetUtcNow();
                if (record.LastReadAt is not { } last || now - last > ReadMarkInterval)
                {
                    _ = await store.PutAsync(FunctionStore.Secrets, Id(projectId, environment, name), new StoreKeys(projectId, null, environment), record with { LastReadAt = now }, cancellationToken);
                }

                return crypto.DecryptSecret(record.Sealed) switch
                {
                    string value => new SecretValue(value),
                    SecretDecryptFailed => new StoreFailed("the secret could not be unsealed"),
                };
            case StoreMissing missing:
                return missing;
            case StoreFailed failed:
                return failed;
        }

        return new StoreFailed("the secret store did not answer");
    }
}
