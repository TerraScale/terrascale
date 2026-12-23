namespace TerraScale;

public readonly union ChangePasswordOutcome(PasswordChangedResponse, ApiFailure) : ISdkOutcome<ChangePasswordOutcome>
{
    static ChangePasswordOutcome ISdkOutcome<ChangePasswordOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListSessionsOutcome(IReadOnlyList<AccountSession>, ApiFailure) : ISdkOutcome<ListSessionsOutcome>
{
    static ListSessionsOutcome ISdkOutcome<ListSessionsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RevokeSessionOutcome(DeletedResponse, ApiFailure) : ISdkOutcome<RevokeSessionOutcome>
{
    static RevokeSessionOutcome ISdkOutcome<RevokeSessionOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union LogoutAllOutcome(SessionsRevokedResponse, ApiFailure) : ISdkOutcome<LogoutAllOutcome>
{
    static LogoutAllOutcome ISdkOutcome<LogoutAllOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateMeOutcome(UserInfo, ApiFailure) : ISdkOutcome<UpdateMeOutcome>
{
    static UpdateMeOutcome ISdkOutcome<UpdateMeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union DeleteMeOutcome(AccountDeletedResponse, ApiFailure) : ISdkOutcome<DeleteMeOutcome>
{
    static DeleteMeOutcome ISdkOutcome<DeleteMeOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetStepUpRequirementsOutcome(AccountStepUpRequirements, ApiFailure) : ISdkOutcome<GetStepUpRequirementsOutcome>
{
    static GetStepUpRequirementsOutcome ISdkOutcome<GetStepUpRequirementsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SocialStartUrlOutcome(Uri, ApiFailure) : ISdkOutcome<SocialStartUrlOutcome>
{
    static SocialStartUrlOutcome ISdkOutcome<SocialStartUrlOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateOAuthClientOutcome(OAuthClientInfo, ApiFailure) : ISdkOutcome<UpdateOAuthClientOutcome>
{
    static UpdateOAuthClientOutcome ISdkOutcome<UpdateOAuthClientOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RotateOAuthClientSecretOutcome(CreatedOAuthClientResponse, ApiFailure) : ISdkOutcome<RotateOAuthClientSecretOutcome>
{
    static RotateOAuthClientSecretOutcome ISdkOutcome<RotateOAuthClientSecretOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union OAuthTokenOutcome(OAuthTokenResponse, ApiFailure) : ISdkOutcome<OAuthTokenOutcome>
{
    static OAuthTokenOutcome ISdkOutcome<OAuthTokenOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetOidcUserInfoOutcome(OidcUserInfo, ApiFailure) : ISdkOutcome<GetOidcUserInfoOutcome>
{
    static GetOidcUserInfoOutcome ISdkOutcome<GetOidcUserInfoOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RevokeOAuthTokenOutcome(OAuthRevokeResponse, ApiFailure) : ISdkOutcome<RevokeOAuthTokenOutcome>
{
    static RevokeOAuthTokenOutcome ISdkOutcome<RevokeOAuthTokenOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetProjectOutcome(ProjectInfo, ApiFailure) : ISdkOutcome<GetProjectOutcome>
{
    static GetProjectOutcome ISdkOutcome<GetProjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union UpdateProjectOutcome(ProjectInfo, ApiFailure) : ISdkOutcome<UpdateProjectOutcome>
{
    static UpdateProjectOutcome ISdkOutcome<UpdateProjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RotateApiKeyOutcome(CreatedApiKeyResponse, ApiFailure) : ISdkOutcome<RotateApiKeyOutcome>
{
    static RotateApiKeyOutcome ISdkOutcome<RotateApiKeyOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union AddFunctionsAccessOutcome(ApiKeyInfo, ApiFailure) : ISdkOutcome<AddFunctionsAccessOutcome>
{
    static AddFunctionsAccessOutcome ISdkOutcome<AddFunctionsAccessOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetDatabaseOutcome(DatabaseDetails, ApiFailure) : ISdkOutcome<GetDatabaseOutcome>
{
    static GetDatabaseOutcome ISdkOutcome<GetDatabaseOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListPageOutcome<T>(ItemPage<T>, ApiFailure) : ISdkOutcome<ListPageOutcome<T>>
{
    static ListPageOutcome<T> ISdkOutcome<ListPageOutcome<T>>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetAccountUsageOutcome(AccountUsage, ApiFailure) : ISdkOutcome<GetAccountUsageOutcome>
{
    static GetAccountUsageOutcome ISdkOutcome<GetAccountUsageOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RotateWebhookSecretOutcome(RotatedWebhookSecret, ApiFailure) : ISdkOutcome<RotateWebhookSecretOutcome>
{
    static RotateWebhookSecretOutcome ISdkOutcome<RotateWebhookSecretOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union RedeliverWebhookOutcome(WebhookDeliveryInfo, ApiFailure) : ISdkOutcome<RedeliverWebhookOutcome>
{
    static RedeliverWebhookOutcome ISdkOutcome<RedeliverWebhookOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union HeadObjectOutcome(ObjectHead, ApiFailure) : ISdkOutcome<HeadObjectOutcome>
{
    static HeadObjectOutcome ISdkOutcome<HeadObjectOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SetRequestBudgetOutcome(RequestBudget, ApiFailure) : ISdkOutcome<SetRequestBudgetOutcome>
{
    static SetRequestBudgetOutcome ISdkOutcome<SetRequestBudgetOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union SetStorageBudgetOutcome(StorageBudget, ApiFailure) : ISdkOutcome<SetStorageBudgetOutcome>
{
    static SetStorageBudgetOutcome ISdkOutcome<SetStorageBudgetOutcome>.FromFailure(ApiFailure failure) => failure;
}
