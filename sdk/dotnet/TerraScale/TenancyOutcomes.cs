namespace TerraScale;

public sealed record ProvisionedTenantDatabase(TenantInfo Tenant, DatabaseInfo Database);

public readonly union GetTenancySettingsOutcome(TenancySettings, ApiFailure) : ISdkOutcome<GetTenancySettingsOutcome>
{
    static GetTenancySettingsOutcome ISdkOutcome<GetTenancySettingsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateTenancySettingsOutcome(TenancySettings, ApiFailure) : ISdkOutcome<UpdateTenancySettingsOutcome>
{
    static UpdateTenancySettingsOutcome ISdkOutcome<UpdateTenancySettingsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListTenantsOutcome(TenantListResponse, ApiFailure) : ISdkOutcome<ListTenantsOutcome>
{
    static ListTenantsOutcome ISdkOutcome<ListTenantsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EnsureTenantOutcome(TenantInfo, ApiFailure) : ISdkOutcome<EnsureTenantOutcome>
{
    static EnsureTenantOutcome ISdkOutcome<EnsureTenantOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetTenantOutcome(TenantInfo, ApiFailure) : ISdkOutcome<GetTenantOutcome>
{
    static GetTenantOutcome ISdkOutcome<GetTenantOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteTenantOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteTenantOutcome>
{
    static DeleteTenantOutcome ISdkOutcome<DeleteTenantOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union EnsureTenantDatabaseOutcome(DatabaseInfo, ApiFailure) : ISdkOutcome<EnsureTenantDatabaseOutcome>
{
    static EnsureTenantDatabaseOutcome ISdkOutcome<EnsureTenantDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ProvisionTenantDatabaseOutcome(ProvisionedTenantDatabase, ApiFailure) : ISdkOutcome<ProvisionTenantDatabaseOutcome>
{
    static ProvisionTenantDatabaseOutcome ISdkOutcome<ProvisionTenantDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListDatabaseDirectoryOutcome(DatabaseDirectoryPage, ApiFailure) : ISdkOutcome<ListDatabaseDirectoryOutcome>
{
    static ListDatabaseDirectoryOutcome ISdkOutcome<ListDatabaseDirectoryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListSchemaTemplatesOutcome(SchemaTemplateList, ApiFailure) : ISdkOutcome<ListSchemaTemplatesOutcome>
{
    static ListSchemaTemplatesOutcome ISdkOutcome<ListSchemaTemplatesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ReadSchemaTemplateOutcome(SchemaTemplateInfo, ApiFailure) : ISdkOutcome<ReadSchemaTemplateOutcome>
{
    static ReadSchemaTemplateOutcome ISdkOutcome<ReadSchemaTemplateOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateSchemaTemplateOutcome(SchemaTemplateInfo, ApiFailure) : ISdkOutcome<CreateSchemaTemplateOutcome>
{
    static CreateSchemaTemplateOutcome ISdkOutcome<CreateSchemaTemplateOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RolloutSchemaOutcome(SchemaRolloutResult, ApiFailure) : ISdkOutcome<RolloutSchemaOutcome>
{
    static RolloutSchemaOutcome ISdkOutcome<RolloutSchemaOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetPersonalDatabaseOutcome(DatabaseInfo, ApiFailure) : ISdkOutcome<GetPersonalDatabaseOutcome>
{
    static GetPersonalDatabaseOutcome ISdkOutcome<GetPersonalDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListProvisioningIssuesOutcome(ProvisioningIssuePage, ApiFailure) : ISdkOutcome<ListProvisioningIssuesOutcome>
{
    static ListProvisioningIssuesOutcome ISdkOutcome<ListProvisioningIssuesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RetryProvisioningOutcome(ProvisioningIssue, ApiFailure) : ISdkOutcome<RetryProvisioningOutcome>
{
    static RetryProvisioningOutcome ISdkOutcome<RetryProvisioningOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateSchemaRolloutJobOutcome(SchemaRolloutJob, ApiFailure) : ISdkOutcome<CreateSchemaRolloutJobOutcome>
{
    static CreateSchemaRolloutJobOutcome ISdkOutcome<CreateSchemaRolloutJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListSchemaRolloutJobsOutcome(SchemaRolloutJobPage, ApiFailure) : ISdkOutcome<ListSchemaRolloutJobsOutcome>
{
    static ListSchemaRolloutJobsOutcome ISdkOutcome<ListSchemaRolloutJobsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ControlSchemaRolloutJobOutcome(SchemaRolloutJob, ApiFailure) : ISdkOutcome<ControlSchemaRolloutJobOutcome>
{
    static ControlSchemaRolloutJobOutcome ISdkOutcome<ControlSchemaRolloutJobOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ResolveDatabasesOutcome(DatabaseDirectoryPage, ApiFailure) : ISdkOutcome<ResolveDatabasesOutcome>
{
    static ResolveDatabasesOutcome ISdkOutcome<ResolveDatabasesOutcome>.FromFailure(ApiFailure failure) => failure;
}
