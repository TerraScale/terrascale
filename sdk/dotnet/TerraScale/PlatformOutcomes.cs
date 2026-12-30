namespace TerraScale;

public readonly union GetHealthOutcome(HealthResponse, ApiFailure) : ISdkOutcome<GetHealthOutcome>
{
    static GetHealthOutcome ISdkOutcome<GetHealthOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetReadinessOutcome(HealthResponse, ApiFailure) : ISdkOutcome<GetReadinessOutcome>
{
    static GetReadinessOutcome ISdkOutcome<GetReadinessOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetDiscoveryOutcome(DiscoveryResponse, ApiFailure) : ISdkOutcome<GetDiscoveryOutcome>
{
    static GetDiscoveryOutcome ISdkOutcome<GetDiscoveryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListRegionsOutcome(IReadOnlyList<RegionPeer>, ApiFailure) : ISdkOutcome<ListRegionsOutcome>
{
    static ListRegionsOutcome ISdkOutcome<ListRegionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetOpenIdConfigurationOutcome(OpenIdConfiguration, ApiFailure) : ISdkOutcome<GetOpenIdConfigurationOutcome>
{
    static GetOpenIdConfigurationOutcome ISdkOutcome<GetOpenIdConfigurationOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetJwksOutcome(JsonWebKeySet, ApiFailure) : ISdkOutcome<GetJwksOutcome>
{
    static GetJwksOutcome ISdkOutcome<GetJwksOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RegisterOutcome(AuthResponse, ApiFailure) : ISdkOutcome<RegisterOutcome>
{
    static RegisterOutcome ISdkOutcome<RegisterOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union LoginOutcome(AuthResponse, MfaChallengeRequired, ApiFailure) : ISdkOutcome<LoginOutcome>
{
    static LoginOutcome ISdkOutcome<LoginOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union LogoutOutcome(LogoutResponse, ApiFailure) : ISdkOutcome<LogoutOutcome>
{
    static LogoutOutcome ISdkOutcome<LogoutOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetCurrentUserOutcome(UserInfo, ApiFailure) : ISdkOutcome<GetCurrentUserOutcome>
{
    static GetCurrentUserOutcome ISdkOutcome<GetCurrentUserOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListProjectsOutcome(IReadOnlyList<ProjectInfo>, ApiFailure) : ISdkOutcome<ListProjectsOutcome>
{
    static ListProjectsOutcome ISdkOutcome<ListProjectsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateProjectOutcome(ProjectInfo, ApiFailure) : ISdkOutcome<CreateProjectOutcome>
{
    static CreateProjectOutcome ISdkOutcome<CreateProjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteProjectOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteProjectOutcome>
{
    static DeleteProjectOutcome ISdkOutcome<DeleteProjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListApiKeysOutcome(IReadOnlyList<ApiKeyInfo>, ApiFailure) : ISdkOutcome<ListApiKeysOutcome>
{
    static ListApiKeysOutcome ISdkOutcome<ListApiKeysOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateApiKeyOutcome(CreatedApiKeyResponse, ApiFailure) : ISdkOutcome<CreateApiKeyOutcome>
{
    static CreateApiKeyOutcome ISdkOutcome<CreateApiKeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateApiKeyOutcome(ApiKeyInfo, ApiFailure) : ISdkOutcome<UpdateApiKeyOutcome>
{
    static UpdateApiKeyOutcome ISdkOutcome<UpdateApiKeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListKeyTenantsOutcome(KeyTenantReachResponse, ApiFailure) : ISdkOutcome<ListKeyTenantsOutcome>
{
    static ListKeyTenantsOutcome ISdkOutcome<ListKeyTenantsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union IssueTenantTokenOutcome(TenantTokenResponse, ApiFailure) : ISdkOutcome<IssueTenantTokenOutcome>
{
    static IssueTenantTokenOutcome ISdkOutcome<IssueTenantTokenOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CurrentKeyOutcome(CurrentKeyInfo, ApiFailure) : ISdkOutcome<CurrentKeyOutcome>
{
    static CurrentKeyOutcome ISdkOutcome<CurrentKeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RevokeApiKeyOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<RevokeApiKeyOutcome>
{
    static RevokeApiKeyOutcome ISdkOutcome<RevokeApiKeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListOAuthClientsOutcome(IReadOnlyList<OAuthClientInfo>, ApiFailure) : ISdkOutcome<ListOAuthClientsOutcome>
{
    static ListOAuthClientsOutcome ISdkOutcome<ListOAuthClientsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateOAuthClientOutcome(CreatedOAuthClientResponse, ApiFailure) : ISdkOutcome<CreateOAuthClientOutcome>
{
    static CreateOAuthClientOutcome ISdkOutcome<CreateOAuthClientOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteOAuthClientOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteOAuthClientOutcome>
{
    static DeleteOAuthClientOutcome ISdkOutcome<DeleteOAuthClientOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListDatabasesOutcome(IReadOnlyList<DatabaseInfo>, ApiFailure) : ISdkOutcome<ListDatabasesOutcome>
{
    static ListDatabasesOutcome ISdkOutcome<ListDatabasesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateDatabaseOutcome(DatabaseInfo, ApiFailure) : ISdkOutcome<CreateDatabaseOutcome>
{
    static CreateDatabaseOutcome ISdkOutcome<CreateDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateDatabaseOutcome(DatabaseInfo, ApiFailure) : ISdkOutcome<UpdateDatabaseOutcome>
{
    static UpdateDatabaseOutcome ISdkOutcome<UpdateDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteDatabaseOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteDatabaseOutcome>
{
    static DeleteDatabaseOutcome ISdkOutcome<DeleteDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListBillingPlansOutcome(IReadOnlyList<BillingPlan>, ApiFailure) : ISdkOutcome<ListBillingPlansOutcome>
{
    static ListBillingPlansOutcome ISdkOutcome<ListBillingPlansOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListPaymentProvidersOutcome(IReadOnlyList<PaymentProviderInfo>, ApiFailure) : ISdkOutcome<ListPaymentProvidersOutcome>
{
    static ListPaymentProvidersOutcome ISdkOutcome<ListPaymentProvidersOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetSubscriptionOutcome(BillingSubscription, ApiFailure) : ISdkOutcome<GetSubscriptionOutcome>
{
    static GetSubscriptionOutcome ISdkOutcome<GetSubscriptionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateCheckoutOutcome(CheckoutSession, ApiFailure) : ISdkOutcome<CreateCheckoutOutcome>
{
    static CreateCheckoutOutcome ISdkOutcome<CreateCheckoutOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateBillingPortalOutcome(BillingPortalSession, ApiFailure) : ISdkOutcome<CreateBillingPortalOutcome>
{
    static CreateBillingPortalOutcome ISdkOutcome<CreateBillingPortalOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetProjectUsageOutcome(ProjectUsage, ApiFailure) : ISdkOutcome<GetProjectUsageOutcome>
{
    static GetProjectUsageOutcome ISdkOutcome<GetProjectUsageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListProjectPlanOverridesOutcome(IReadOnlyList<ProjectPlanOverrideInfo>, ApiFailure) : ISdkOutcome<ListProjectPlanOverridesOutcome>
{
    static ListProjectPlanOverridesOutcome ISdkOutcome<ListProjectPlanOverridesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetProjectPlanOverrideOutcome(ProjectPlanOverrideInfo, ApiFailure) : ISdkOutcome<GetProjectPlanOverrideOutcome>
{
    static GetProjectPlanOverrideOutcome ISdkOutcome<GetProjectPlanOverrideOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SetProjectPlanOverrideOutcome(ProjectPlanOverrideInfo, ApiFailure) : ISdkOutcome<SetProjectPlanOverrideOutcome>
{
    static SetProjectPlanOverrideOutcome ISdkOutcome<SetProjectPlanOverrideOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ClearProjectPlanOverrideOutcome(ProjectPlanCleared, ApiFailure) : ISdkOutcome<ClearProjectPlanOverrideOutcome>
{
    static ClearProjectPlanOverrideOutcome ISdkOutcome<ClearProjectPlanOverrideOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetAnalyticsOutcome(ProjectAnalytics, ApiFailure) : ISdkOutcome<GetAnalyticsOutcome>
{
    static GetAnalyticsOutcome ISdkOutcome<GetAnalyticsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetMetricsSummaryOutcome(MetricsSummary, ApiFailure) : ISdkOutcome<GetMetricsSummaryOutcome>
{
    static GetMetricsSummaryOutcome ISdkOutcome<GetMetricsSummaryOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateWebhookOutcome(CreatedWebhookResponse, ApiFailure) : ISdkOutcome<CreateWebhookOutcome>
{
    static CreateWebhookOutcome ISdkOutcome<CreateWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListWebhooksOutcome(IReadOnlyList<WebhookInfo>, ApiFailure) : ISdkOutcome<ListWebhooksOutcome>
{
    static ListWebhooksOutcome ISdkOutcome<ListWebhooksOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetWebhookOutcome(WebhookInfo, ApiFailure) : ISdkOutcome<GetWebhookOutcome>
{
    static GetWebhookOutcome ISdkOutcome<GetWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateWebhookOutcome(WebhookInfo, ApiFailure) : ISdkOutcome<UpdateWebhookOutcome>
{
    static UpdateWebhookOutcome ISdkOutcome<UpdateWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteWebhookOutcome(WebhookDeletedResponse, ApiFailure) : ISdkOutcome<DeleteWebhookOutcome>
{
    static DeleteWebhookOutcome ISdkOutcome<DeleteWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union TestWebhookOutcome(WebhookDeliveryInfo, ApiFailure) : ISdkOutcome<TestWebhookOutcome>
{
    static TestWebhookOutcome ISdkOutcome<TestWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListWebhookDeliveriesOutcome(IReadOnlyList<WebhookDeliveryInfo>, ApiFailure) : ISdkOutcome<ListWebhookDeliveriesOutcome>
{
    static ListWebhookDeliveriesOutcome ISdkOutcome<ListWebhookDeliveriesOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListBucketsOutcome(IReadOnlyList<BucketInfo>, ApiFailure) : ISdkOutcome<ListBucketsOutcome>
{
    static ListBucketsOutcome ISdkOutcome<ListBucketsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateBucketOutcome(BucketInfo, ApiFailure) : ISdkOutcome<CreateBucketOutcome>
{
    static CreateBucketOutcome ISdkOutcome<CreateBucketOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteBucketOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteBucketOutcome>
{
    static DeleteBucketOutcome ISdkOutcome<DeleteBucketOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListObjectsOutcome(IReadOnlyList<ObjectInfo>, ApiFailure) : ISdkOutcome<ListObjectsOutcome>
{
    static ListObjectsOutcome ISdkOutcome<ListObjectsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UploadObjectOutcome(ObjectInfo, ApiFailure) : ISdkOutcome<UploadObjectOutcome>
{
    static UploadObjectOutcome ISdkOutcome<UploadObjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union CreateFileLinkOutcome(FileLink, ApiFailure) : ISdkOutcome<CreateFileLinkOutcome>
{
    static CreateFileLinkOutcome ISdkOutcome<CreateFileLinkOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DownloadObjectOutcome(DownloadedObject, ApiFailure) : ISdkOutcome<DownloadObjectOutcome>
{
    static DownloadObjectOutcome ISdkOutcome<DownloadObjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteObjectOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<DeleteObjectOutcome>
{
    static DeleteObjectOutcome ISdkOutcome<DeleteObjectOutcome>.FromFailure(ApiFailure failure) => failure;
}
