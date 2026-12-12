using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class AuthStore
{
    private const string FamilyIdIndex = "family_id_idx";
    private const string ParentTokenIndex = "parent_token_idx";
    private const string CodeFamilyIndex = "code_family_idx";

    private async ValueTask<AuthInitializeOutcome> MigrateAsync(CancellationToken cancellationToken)
    {
        string?[] failures =
        [
            await EnsureFieldAsync(SocialStatesCol, new FieldDefinition(ExpectedUserIdField, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(RefreshTokensCol, new FieldDefinition(FamilyIdField, FieldType.Text), cancellationToken),
            await EnsureIndexAsync(RefreshTokensCol, new CreateIndexRequest(FamilyIdIndex, [FamilyIdField]), cancellationToken),
            await EnsureFieldAsync(RefreshTokensCol, new FieldDefinition(ParentTokenIdField, FieldType.Text), cancellationToken),
            await EnsureIndexAsync(RefreshTokensCol, new CreateIndexRequest(ParentTokenIndex, [ParentTokenIdField], Unique: true), cancellationToken),
            await EnsureFieldAsync(OAuthCodesCol, new FieldDefinition(FamilyIdField, FieldType.Text), cancellationToken),
            await EnsureIndexAsync(OAuthCodesCol, new CreateIndexRequest(CodeFamilyIndex, [FamilyIdField]), cancellationToken),
            await EnsureFieldAsync(OAuthClientsCol, new FieldDefinition(CredentialAttribution.Field, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(OAuthClientsCol, new FieldDefinition(CredentialAuthor.UserField, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(OAuthClientsCol, new FieldDefinition(CredentialAuthor.GrantField, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(OAuthClientsCol, new FieldDefinition(CredentialAuthor.ActorField, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(OAuthCodesCol, new FieldDefinition(IssuedHlcField, FieldType.Whole), cancellationToken),
            await EnsureFieldAsync(OAuthCodesCol, new FieldDefinition(CredentialFingerprintField, FieldType.Text), cancellationToken),
            await EnsureFieldAsync(RefreshTokensCol, new FieldDefinition(FamilyHlcField, FieldType.Whole), cancellationToken),
            await EnsureFieldAsync(RefreshTokensCol, new FieldDefinition(CredentialFingerprintField, FieldType.Text), cancellationToken),
        ];
        return failures.OfType<string>().FirstOrDefault() is { } failure
            ? new AuthInitializeFailed(nameof(AuthStore), failure)
            : new AuthReady(nameof(AuthStore));
    }

    private async ValueTask<string?> EnsureFieldAsync(string collection, FieldDefinition field, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(candidate => candidate.Name == field.Name),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var added = await engine.AddFieldAsync(SystemDb, collection, field, cancellationToken);
        return DescribeAlter(collection, added);
    }

    private async ValueTask<string?> EnsureIndexAsync(string collection, CreateIndexRequest index, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => candidate.Name == index.Name),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var created = await engine.CreateIndexAsync(SystemDb, collection, index, cancellationToken);
        return DescribeAlter(collection, created);
    }

    private static string? DescribeAlter(string collection, AlterCollectionOutcome outcome) => outcome switch
    {
        CollectionDefinition => null,
        CollectionNotFound nf => $"Collection '{nf.Name}' not found.",
        EngineValidationFailure v => $"Collection '{collection}' migration failed: {v.Message}",
        UniqueConstraintFailure u => $"Collection '{collection}' migration failed: {u.Detail}",
        ForeignKeyFailure fk => $"Collection '{collection}' migration failed: {fk.Detail}",
        StorageFailure st => $"Collection '{collection}' migration failed: {st.Detail}",
    };
}
