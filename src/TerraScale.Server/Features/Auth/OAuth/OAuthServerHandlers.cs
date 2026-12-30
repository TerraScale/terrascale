using System.Text.Json;
using Microsoft.AspNetCore;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace TerraScale.Server.Features.Auth.OAuth;

public static class OAuthRequestParameters
{
    public const string Consent = "consent";
    public const string CsrfToken = "csrf_token";
    public const string Decision = "decision";
}

public static class ExtractJsonOrFormRequest
{
    public static OpenIddictServerHandlerDescriptor For<TContext>() where TContext : BaseValidatingContext =>
        OpenIddictServerHandlerDescriptor.CreateBuilder<TContext>()
            .UseSingletonHandler<ExtractJsonOrFormRequest<TContext>>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ExtractPostRequest<TContext>.Descriptor.Order)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();
}

public sealed class ExtractJsonOrFormRequest<TContext> : IOpenIddictServerHandler<TContext> where TContext : BaseValidatingContext
{
    private const string FormContentType = "application/x-www-form-urlencoded";
    private const string JsonContentType = "application/json";

    public async ValueTask HandleAsync(TContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Transaction.GetHttpRequest() ?? throw new InvalidOperationException("The ASP.NET Core request is not available.");
        if (!HttpMethods.IsPost(request.Method))
        {
            context.Reject(OpenIddictConstants.Errors.InvalidRequest, "The specified HTTP method is not valid.");
            return;
        }

        var media = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsed) ? parsed.MediaType.Value : null;
        if (string.Equals(media, FormContentType, StringComparison.OrdinalIgnoreCase) && request.HasFormContentType)
        {
            try
            {
                var form = await request.ReadFormAsync(context.CancellationToken);
                if (form.Any(static parameter => parameter.Value.Count != 1))
                {
                    context.Reject(OpenIddictConstants.Errors.InvalidRequest, "Each parameter must appear only once.");
                    return;
                }

                context.Transaction.Request = new OpenIddictRequest(form);
            }
            catch (Exception exception) when (exception is InvalidDataException or BadHttpRequestException)
            {
                context.Reject(OpenIddictConstants.Errors.InvalidRequest, "The form body is invalid.");
            }

            return;
        }
        if (!string.Equals(media, JsonContentType, StringComparison.OrdinalIgnoreCase))
        {
            context.Reject(OpenIddictConstants.Errors.InvalidRequest, "The request body must be application/x-www-form-urlencoded or application/json.");
            return;
        }

        var parameters = await ReadJsonAsync(request, context.CancellationToken);
        if (parameters is null)
        {
            context.Reject(OpenIddictConstants.Errors.InvalidRequest, "The request body must be a JSON object of string parameters.");
            return;
        }

        context.Transaction.Request = new OpenIddictRequest(parameters);
    }

    private static async ValueTask<Dictionary<string, StringValues>?> ReadJsonAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
            if (document.RootElement.ValueKind is not JsonValueKind.Object)
            {
                return null;
            }

            var parameters = new Dictionary<string, StringValues>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    return null;
                }

                switch (property.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        parameters[property.Name] = property.Value.GetString();
                        break;
                    case JsonValueKind.Null:
                        break;
                    case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False:
                        parameters[property.Name] = property.Value.GetRawText();
                        break;
                    case JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array:
                        return null;
                }
            }

            return parameters;
        }
        catch (Exception exception) when (exception is JsonException or BadHttpRequestException)
        {
            return null;
        }
    }
}

public sealed class ExtractConsentDecision(OAuthConsentTokens consentTokens) : IOpenIddictServerHandler<ExtractAuthorizationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ExtractAuthorizationRequestContext>()
            .UseSingletonHandler<ExtractConsentDecision>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.ExtractGetOrPostRequest<ExtractAuthorizationRequestContext>.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ExtractAuthorizationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var http = context.Transaction.GetHttpRequest() ?? throw new InvalidOperationException("The ASP.NET Core request is not available.");
        var request = context.Transaction.Request;
        var consent = request is null ? null : (string?)request.GetParameter(OAuthRequestParameters.Consent);
        if (HttpMethods.IsPost(http.Method) && consent is null)
        {
            consent = request?.Request;
        }
        var isPost = HttpMethods.IsPost(http.Method);
        if (consent is null)
        {
            if (isPost)
            {
                context.Reject(OpenIddictConstants.Errors.InvalidRequest, "Authorization requests must use GET; POST is reserved for consent decisions.");
            }

            return ValueTask.CompletedTask;
        }
        if (!isPost)
        {
            context.Reject(OpenIddictConstants.Errors.InvalidRequest, "Consent decisions must be submitted with POST.");
            return ValueTask.CompletedTask;
        }

        switch (consentTokens.ReadSigned(consent))
        {
            case OAuthConsentPayload payload:
                context.Transaction.Request = FromConsent(payload, consent, request!);
                break;
            case OAuthConsentInvalid invalid:
                context.Reject(OpenIddictConstants.Errors.InvalidRequest, invalid.Reason);
                break;
        }

        return ValueTask.CompletedTask;
    }

    private static OpenIddictRequest FromConsent(OAuthConsentPayload payload, string consent, OpenIddictRequest submitted)
    {
        var request = new OpenIddictRequest
        {
            ClientId = payload.ClientId,
            RedirectUri = payload.RedirectUri,
            ResponseType = ResponseTypes.Code,
            Scope = payload.Scope,
            State = payload.State,
            Nonce = payload.Nonce,
            CodeChallenge = payload.CodeChallenge,
            CodeChallengeMethod = payload.CodeChallengeMethod,
        };
        request.SetParameter(OAuthRequestParameters.Consent, consent);
        request.SetParameter(OAuthRequestParameters.CsrfToken, (string?)submitted.GetParameter(OAuthRequestParameters.CsrfToken));
        request.SetParameter(OAuthRequestParameters.Decision, (string?)submitted.GetParameter(OAuthRequestParameters.Decision));
        return request;
    }
}

public sealed class AlignTokenIssuer(ServerConfig config, OAuthGrantStore grants, AuthLedger ledger, CryptoService crypto, OAuthIssuerNode issuer) : IOpenIddictServerHandler<ProcessSignInContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ProcessSignInContext>()
            .UseSingletonHandler<AlignTokenIssuer>()
            .SetOrder(OpenIddictServerHandlers.GenerateAccessToken.Descriptor.Order - 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(ProcessSignInContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        foreach (var principal in new[] { context.AccessTokenPrincipal, context.AuthorizationCodePrincipal, context.RefreshTokenPrincipal, context.IdentityTokenPrincipal })
        {
            principal?.SetClaim(Claims.Private.Issuer, config.Oidc.Issuer);
        }

        context.RefreshTokenPrincipal?.SetClaim(OAuthIssuerNode.Claim, issuer.NodeId);
        if (context.AccessTokenPrincipal is { } access && access.GetAuthorizationId() is { } id)
        {
            var found = await grants.FindAuthorizationAsync(id, context.CancellationToken);
            if (found is not OAuthAuthorization { Status: Statuses.Valid } grant)
            {
                context.Reject(found is SystemStorageError ? OpenIddictConstants.Errors.TemporarilyUnavailable : OpenIddictConstants.Errors.InvalidGrant);
                return;
            }

            var binding = crypto.GenerateUrlSafeToken(16);
            access.SetClaim("fid", id);
            access.SetClaim(OAuthIssuerNode.Claim, issuer.NodeId);
            access.SetClaim("fhlc", grant.IssuedHlc.ToString(System.Globalization.CultureInfo.InvariantCulture));
            access.SetClaim("ts_binding", binding);
            access.SetClaim("cfp", ledger.BindCredential(binding, grant.CredentialFingerprint));
        }
    }
}

public sealed class RevokeAuthorizationFamily(IOpenIddictTokenManager tokens, OAuthGrantStore grants) : IOpenIddictServerHandler<HandleRevocationRequestContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<HandleRevocationRequestContext>()
            .UseScopedHandler<RevokeAuthorizationFamily>()
            .SetOrder(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor.Order)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public async ValueTask HandleAsync(HandleRevocationRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var principal = context.GenericTokenPrincipal;
        if (principal is null)
        {
            return;
        }

        var legacy = context.Transaction.GetHttpRequest()?.HttpContext.Items[typeof(LegacyGrant)] as LegacyGrant;
        var family = principal.GetAuthorizationId() ?? legacy?.Authorization.Id ?? principal.GetClaim("fid");
        if (family is { Length: > 0 } authorizationId && principal.GetClaim(Claims.Subject) is { Length: > 0 } subject)
        {
            if (await grants.RevokeFamilyAsync(authorizationId, subject, context.CancellationToken) is not null)
            {
                context.Reject(OpenIddictConstants.Errors.TemporarilyUnavailable, "Token revocation is temporarily unavailable.");
                return;
            }


            return;
        }

        if (principal.GetTokenId() is { Length: > 0 } tokenId && await tokens.FindByIdAsync(tokenId, context.CancellationToken) is { } token)
        {
            await tokens.TryRevokeAsync(token, context.CancellationToken);
        }
    }
}

public sealed class AttachRevokedFlag : IOpenIddictServerHandler<ApplyRevocationResponseContext>
{
    public static OpenIddictServerHandlerDescriptor Descriptor { get; } =
        OpenIddictServerHandlerDescriptor.CreateBuilder<ApplyRevocationResponseContext>()
            .UseSingletonHandler<AttachRevokedFlag>()
            .SetOrder(OpenIddictServerAspNetCoreHandlers.AttachHttpResponseCode<ApplyRevocationResponseContext>.Descriptor.Order + 500)
            .SetType(OpenIddictServerHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(ApplyRevocationResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrEmpty(context.Response.Error))
        {
            context.Response.SetParameter("revoked", true);
        }
        else if (context.Response.Error == OpenIddictConstants.Errors.TemporarilyUnavailable && context.Transaction.GetHttpRequest() is { } request)
        {
            request.HttpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.ErrorDescription = "Token revocation is temporarily unavailable.";
        }

        return ValueTask.CompletedTask;
    }
}
