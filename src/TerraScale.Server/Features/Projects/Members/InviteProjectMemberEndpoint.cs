using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class InviteProjectMemberEndpoint(
    RequestAuth auth,
    AuthStore authStore,
    ProjectTeamStore team,
    BillingStore billingStore,
    AuditStore audit,
    ServerConfig config,
    AuthMailContent mailContent,
    MailOutbox mailOutbox,
    LocalRateLimiter limiter,
    CredentialAuthors authors)
    : Endpoint<InviteProjectMemberRequest, IResult>
{
    private const int PerInviterLimitPerMinute = 15;
    private const int PerRecipientLimitPerMinute = 3;

    public override void Configure()
    {
        Post("/projects/{projectId}/members/invite");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Invite project member");
        Description("Creates a 7-day invite for an email address with role admin, member or viewer and returns the one-time invite token and accept URL. emailQueued is true only when the invite email was queued for delivery; when it is false, share the accept URL yourself. Requires the user session of the project owner or an admin; only the owner can invite admins. When transactional email is enabled, the inviter must have a verified email address. Re-inviting an email replaces its pending invite. Members plus pending invites are capped by the project owner's plan (maxMembersPerProject); a full project returns 402 plan_limit_exceeded.");
        Produces<CreatedProjectInviteResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override async ValueTask<IResult> HandleAsync(InviteProjectMemberRequest request, CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted { Project.IsPlatform: true } => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "platform_owner_only", "Platform access cannot be delegated."),
            ProjectRoleGranted granted => await InviteAsync(granted, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> InviteAsync(ProjectRoleGranted granted, InviteProjectMemberRequest request, CancellationToken cancellationToken)
    {
        if (limiter.Acquire($"invite-user:{granted.User.UserId}", PerInviterLimitPerMinute) is RateLimitExceeded inviterLimited)
        {
            return AuthHttp.Throttled(HttpContext, inviterLimited.RetryAfter);
        }

        if (mailOutbox.IsConfigured)
        {
            var claims = await authStore.GetUserByIdAsync(granted.User.UserId, cancellationToken);
            var blocked = claims switch
            {
                UserInfo { EmailVerified: true } => null,
                UserInfo => RequestAuth.ErrorResult(
                    StatusCodes.Status403Forbidden,
                    "email_unverified",
                    "Verify your email address before inviting project members."),
                UserNotFound => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", "Session user no longer exists."),
                SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
            };
            if (blocked is not null)
            {
                return blocked;
            }
        }

        if (granted.Project.IsPersonal)
        {
            return PlanQuotaHttp.PersonalProject();
        }

        var role = ProjectRoles.ParseAssignable(request.Role);
        if (role == ProjectRole.None)
        {
            return ProjectTeamHttp.InvalidRole();
        }

        if (role == ProjectRole.Admin && granted.Role != ProjectRole.Owner)
        {
            return ProjectTeamHttp.InsufficientRole("Only the project owner can invite admins.");
        }

        if (AccountRules.NormalizeEmail(request.Email) is not { } normalizedEmail)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "A valid email address is required.");
        }

        if (limiter.Acquire($"invite-rcpt:{normalizedEmail}", PerRecipientLimitPerMinute) is RateLimitExceeded recipientLimited)
        {
            return AuthHttp.Throttled(HttpContext, recipientLimited.RetryAfter);
        }

        await using var lease = await billingStore.AcquireOwnerQuotaGateAsync(granted.Project.OwnerId, cancellationToken);
        var seats = await team.CountSeatsAsync(granted.Project.Id, normalizedEmail, cancellationToken);
        var quota = seats switch
        {
            long used => await billingStore.CheckMemberQuotaAsync(granted.Project.OwnerId, granted.Project.Id, used, cancellationToken),
            SystemStorageError s => new BillingStorageError(s.Message),
        };
        return quota switch
        {
            QuotaAvailable => await CreateAsync(granted, request, role, cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> CreateAsync(ProjectRoleGranted granted, InviteProjectMemberRequest request, ProjectRole role, CancellationToken cancellationToken)
    {
        var author = await authors.OfUserAsync(granted.Project.Id, granted.User.UserId, granted.User.Email, cancellationToken);
        return author switch
        {
            CredentialAuthor resolved => await CreateInviteAsync(granted, request, role, resolved, cancellationToken),
            NoCredentialAuthor => await CreateInviteAsync(granted, request, role, null, cancellationToken),
            CredentialAuthorDenied denied => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, MemberCredentialOffboarding.RemovalReason, denied.Message),
            SystemStorageError failure => RequestAuth.StorageErrorResult(failure.Message),
        };
    }

    private async ValueTask<IResult> CreateInviteAsync(ProjectRoleGranted granted, InviteProjectMemberRequest request, ProjectRole role, CredentialAuthor? invitedBy, CancellationToken cancellationToken)
    {
        var created = await team.CreateInviteAsync(granted.Project, request.Email, role, granted.Role, granted.User.Email, invitedBy, cancellationToken);
        return created switch
        {
            CreatedProjectInvite invite => await CompleteAsync(granted, invite, cancellationToken),
            InviteRoleForbidden forbidden => ProjectTeamHttp.InsufficientRole(forbidden.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(ProjectRoleGranted granted, CreatedProjectInvite created, CancellationToken cancellationToken)
    {
        await audit.RecordAsync(
            HttpContext,
            granted.Project.Id,
            AuditActions.MemberInvited,
            AuditTargets.Invite,
            created.Invite.Id,
            AuditStore.Details(("email", created.Invite.Email), ("role", created.Invite.Role)));
        var acceptUrl = $"{config.PublicUrl.TrimEnd('/')}/invites/accept?token={Uri.EscapeDataString(created.Token)}";
        var emailQueued = false;
        if (mailOutbox.IsConfigured)
        {
            var mail = await mailContent.ProjectInviteAsync(
                created.Invite.Email,
                granted.Project.Name,
                granted.User.Email,
                created.Invite.Role,
                acceptUrl,
                cancellationToken);
            emailQueued = await mailOutbox.EnqueueAsync(mail, cancellationToken) switch
            {
                MailEnqueued => true,
                MailQueueUnavailable => false,
            };
        }

        return ProjectTeamHttp.Json(new CreatedProjectInviteResponse(created.Invite, created.Token, acceptUrl, emailQueued), StatusCodes.Status201Created);
    }
}
