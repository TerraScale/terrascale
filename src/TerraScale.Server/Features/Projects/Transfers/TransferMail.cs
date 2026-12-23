using System.Globalization;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class TransferMail(
    ServerConfig config,
    IMailRenderer renderer,
    MailOutbox outbox,
    AuthStore authStore,
    TransferStore store,
    CryptoService crypto,
    ILogger<TransferMail> logger)
{
    public const string ReviewPath = "/transfers/";
    public const string AccessSuffix = "/access";
    public const string CancelPath = "/transfers/cancel";
    public const string BlockPath = "/transfers/block";
    public const string RegisterPath = "/register";
    public const string ProjectsPath = "/app/projects";

    private const string Footnote = "TerraScale never asks you to pay or share a password to receive a project. If you were not expecting this, you can ignore this mail.";

    public async ValueTask OfferedAsync(
        ProjectTransfer transfer,
        UserInfo sender,
        bool known,
        bool blocked,
        string cancelToken,
        string blockToken,
        CancellationToken cancellationToken)
    {
        if (transfer.Kind == TransferKinds.Admin)
        {
            await AdminOfferedAsync(transfer, sender, known, cancellationToken);
            return;
        }

        if (!blocked)
        {
            var paragraphs = known
                ? new[]
                {
                    $"{sender.Email} wants to give you the TerraScale project '{transfer.ProjectName}'.",
                    "Open the offer to see what the project contains, what it means for your plan, and to accept or decline. Nothing changes until you accept.",
                }
                : new[]
                {
                    $"{sender.Email} wants to give a TerraScale project to this address.",
                    $"To see the offer, create a TerraScale account with this address. The offer ends on {Day(transfer.ExpiresAt)}.",
                };
            await SendAsync(new TransferNoticeMail(
                transfer.ToEmail,
                known ? $"{sender.Email} wants to give you a TerraScale project" : "A TerraScale project was offered to you",
                known ? $"You were offered the project '{transfer.ProjectName}'" : "You were offered a TerraScale project",
                "Review the offer before it ends.",
                "Project offer",
                MailBannerTone.Brand,
                await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
                paragraphs,
                known ? [new("Project", transfer.ProjectName), new("From", sender.Email), new("Offer ends", Day(transfer.ExpiresAt))] : [new("From", sender.Email), new("Offer ends", Day(transfer.ExpiresAt))],
                transfer.Note,
                known ? "Review the offer" : "Create an account",
                known ? Url(ReviewPath + transfer.Id) : Url(RegisterPath),
                [new("Do not want offers to this address? Block all further offers:", Url(BlockPath, blockToken))],
                Footnote,
                MailPriority.Bulk,
                $"transfer:{transfer.Id}:offered"), cancellationToken);
        }

        await SendAsync(new TransferNoticeMail(
            sender.Email,
            $"You offered '{transfer.ProjectName}' to {transfer.ToEmail}",
            $"You offered '{transfer.ProjectName}'",
            "Nothing changes until the receiver accepts.",
            "Transfer started",
            MailBannerTone.Neutral,
            Name(sender),
            [
                $"You offered the project '{transfer.ProjectName}' to {transfer.ToEmail}. Nothing changes until they accept.",
                $"After they accept, the project moves {HoldText(transfer.HoldHours)}. You can cancel until then.",
            ],
            [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Offer ends", Day(transfer.ExpiresAt))],
            null,
            "View transfer",
            Url(ReviewPath + transfer.Id),
            [new("Did you not start this? Cancel it at once:", Url(CancelPath, cancelToken))],
            "If you did not start this transfer, cancel it with the link above and change your password.",
            MailPriority.High,
            $"transfer:{transfer.Id}:offered:sender"), cancellationToken);
    }

    public async ValueTask ReminderAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        if (transfer.ToUserId is not { Length: > 0 })
        {
            return;
        }

        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"The offer for '{transfer.ProjectName}' ends soon",
            $"The offer for '{transfer.ProjectName}' ends soon",
            $"The offer ends on {Day(transfer.ExpiresAt)}.",
            "Offer ends soon",
            MailBannerTone.Brand,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [$"{transfer.FromName} offered you the project '{transfer.ProjectName}'. The offer ends on {Day(transfer.ExpiresAt)}."],
            [new("Project", transfer.ProjectName), new("Offer ends", Day(transfer.ExpiresAt))],
            null,
            "Review the offer",
            Url(ReviewPath + transfer.Id),
            [],
            Footnote,
            MailPriority.Bulk,
            $"transfer:{transfer.Id}:reminder"), cancellationToken);
    }

    public async ValueTask ScheduledAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var switchAt = transfer.SwitchAt ?? transfer.AcceptedAt ?? transfer.CreatedAt;
        if (transfer.Kind == TransferKinds.Admin)
        {
            await AdminScheduledAsync(transfer, switchAt, cancellationToken);
            return;
        }

        var sender = await UserAsync(transfer.FromUserId, cancellationToken);
        var links = await CancelLinksAsync(transfer, cancellationToken);
        if (sender is { } from)
        {
            await SendAsync(new TransferNoticeMail(
                from.Email,
                $"{transfer.ToEmail} accepted '{transfer.ProjectName}'",
                $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
                "You can still cancel until the switch.",
                "Transfer accepted",
                MailBannerTone.Warning,
                Name(from),
                [
                    $"{transfer.ToEmail} accepted the project '{transfer.ProjectName}'. It moves to their account on {Moment(switchAt)}.",
                    "Until then you can use the project as before, except renaming or deleting it, and you can cancel at any time.",
                ],
                [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Switch", Moment(switchAt))],
                null,
                "View transfer",
                Url(ReviewPath + transfer.Id),
                links,
                "If you did not start this transfer, cancel it with the link above and change your password.",
                MailPriority.High,
                $"transfer:{transfer.Id}:scheduled:{transfer.Version}:sender"), cancellationToken);
        }

        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"'{transfer.ProjectName}' moves to your account on {Moment(switchAt)}",
            $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
            "You accepted the project.",
            "Transfer accepted",
            MailBannerTone.Success,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [$"You accepted the project '{transfer.NewName ?? transfer.ProjectName}'. It moves to your account on {Moment(switchAt)}. We will mail you when it is done."],
            [new("Project", transfer.NewName ?? transfer.ProjectName), new("Switch", Moment(switchAt))],
            null,
            "View transfer",
            Url(ReviewPath + transfer.Id),
            [],
            Footnote,
            MailPriority.Normal,
            $"transfer:{transfer.Id}:scheduled:{transfer.Version}"), cancellationToken);
    }

    public async ValueTask LateGraceAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var switchAt = transfer.SwitchAt ?? transfer.CreatedAt;
        if (await UserAsync(transfer.FromUserId, cancellationToken) is not { } from)
        {
            return;
        }

        await SendAsync(new TransferNoticeMail(
            from.Email,
            $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
            $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
            "You can still cancel until then.",
            "Switch delayed",
            MailBannerTone.Warning,
            Name(from),
            [
                $"Part of TerraScale was unavailable, so the switch of '{transfer.ProjectName}' to {transfer.ToEmail} did not happen at the planned time. A cancellation you made meanwhile was kept and applies before any switch.",
                $"The switch now happens on {Moment(switchAt)}. Until then you can cancel at any time with the link below.",
            ],
            [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Switch", Moment(switchAt))],
            null,
            "View transfer",
            Url(ReviewPath + transfer.Id),
            await CancelLinksAsync(transfer, cancellationToken),
            "If you did not start this transfer, cancel it with the link above and change your password.",
            MailPriority.High,
            $"transfer:{transfer.Id}:late:{transfer.Version}:sender"), cancellationToken);
    }

    public async ValueTask RescheduledAsync(ProjectTransfer transfer, bool notify, CancellationToken cancellationToken)
    {
        if (!notify)
        {
            return;
        }

        var switchAt = transfer.SwitchAt ?? transfer.CreatedAt;
        var paragraph = $"The switch of '{transfer.ProjectName}' waits until every TerraScale server confirms it. It is now planned for {Moment(switchAt)}. The project keeps working meanwhile.";
        foreach (var (email, userId) in await PartiesAsync(transfer, cancellationToken))
        {
            await SendAsync(new TransferNoticeMail(
                email,
                $"The switch of '{transfer.ProjectName}' was moved",
                $"The switch of '{transfer.ProjectName}' was moved",
                $"New time: {Moment(switchAt)}.",
                "Switch moved",
                MailBannerTone.Warning,
                await NameAsync(userId, email, cancellationToken),
                [paragraph],
                [new("Project", transfer.ProjectName), new("New time", Moment(switchAt)), new("Moves so far", transfer.Reschedules.ToString(CultureInfo.InvariantCulture))],
                null,
                "View transfer",
                Url(ReviewPath + transfer.Id),
                [],
                Footnote,
                MailPriority.Normal,
                $"transfer:{transfer.Id}:rescheduled:{transfer.Reschedules}:{userId}"), cancellationToken);
        }
    }

    public async ValueTask EndedAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var (heading, paragraph) = transfer.State == TransferStates.Declined
            ? ($"The offer for '{transfer.ProjectName}' was declined", $"{transfer.ToEmail} declined the project '{transfer.ProjectName}'. It stays in the sender's account.")
            : transfer.State == TransferStates.Expired
                ? ($"The offer for '{transfer.ProjectName}' ended", $"Nobody accepted the project '{transfer.ProjectName}' in time. It stays in the sender's account.")
                : transfer.RescheduleReason == TransferService.SenderDeletedReason
                    ? ($"The transfer of '{transfer.ProjectName}' was cancelled", $"The sender deleted their account, so the transfer of '{transfer.ProjectName}' was cancelled and the project was deleted with that account.")
                    : transfer.RescheduleReason?.StartsWith(TransferSwitch.NoRoomPrefix, StringComparison.Ordinal) == true
                        ? ($"The transfer of '{transfer.ProjectName}' was cancelled", $"The project '{transfer.ProjectName}' still did not fit the plan of {transfer.ToEmail} when time ran out, so the transfer was cancelled. It stays in the sender's account. You can offer it again once there is room.")
                    : transfer.RescheduleReason == TransferService.ReceiverDeletedReason
                        ? ($"The transfer of '{transfer.ProjectName}' was cancelled", $"The account the project '{transfer.ProjectName}' was offered to was deleted, so the transfer was cancelled. It stays in the sender's account.")
                        : ($"The transfer of '{transfer.ProjectName}' was cancelled", $"The transfer of '{transfer.ProjectName}' was cancelled. It stays in the sender's account.");
        var recipientKnown = transfer.ToUserId is { Length: > 0 } && !string.Equals(transfer.State, TransferStates.Declined, StringComparison.Ordinal);
        foreach (var (email, userId) in await PartiesAsync(transfer, cancellationToken))
        {
            if (userId != transfer.FromUserId && (!recipientKnown || string.Equals(transfer.Reminded, "suppressed", StringComparison.Ordinal)))
            {
                continue;
            }

            await SendAsync(new TransferNoticeMail(
                email,
                heading,
                heading,
                transfer.RescheduleReason == TransferService.SenderDeletedReason ? "The project was deleted." : "Nothing changed.",
                "Transfer ended",
                MailBannerTone.Neutral,
                await NameAsync(userId, email, cancellationToken),
                [paragraph],
                [new("Project", transfer.ProjectName)],
                null,
                "Open TerraScale",
                Url(ProjectsPath),
                [],
                Footnote,
                MailPriority.Normal,
                $"transfer:{transfer.Id}:ended:{userId}"), cancellationToken);
        }
    }

    public async ValueTask CompletedAsync(ProjectTransfer transfer, IReadOnlyList<string> memberEmails, CancellationToken cancellationToken)
    {
        var name = transfer.NewName ?? transfer.ProjectName;
        var sender = await UserAsync(transfer.FromUserId, cancellationToken);
        if (sender is { } from)
        {
            await SendAsync(new TransferNoticeMail(
                from.Email,
                $"'{transfer.ProjectName}' now belongs to {transfer.ToEmail}",
                $"'{transfer.ProjectName}' moved",
                "The transfer is done.",
                "Transfer done",
                MailBannerTone.Neutral,
                Name(from),
                [
                    $"The project '{transfer.ProjectName}' now belongs to {transfer.ToEmail}. Its usage from now on is billed to them.",
                    transfer.PreviousOwnerRole == PreviousOwnerRoles.Leave
                        ? "You no longer have access to it."
                        : $"You stay in the project as {transfer.PreviousOwnerRole}.",
                ],
                [new("Project", transfer.ProjectName), new("New owner", transfer.ToEmail)],
                null,
                "Open TerraScale",
                Url(ProjectsPath),
                [],
                "If you did not agree to this, contact support right away.",
                MailPriority.High,
                $"transfer:{transfer.Id}:completed:sender"), cancellationToken);
        }

        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"'{name}' is now yours",
            $"'{name}' is now yours",
            "Review the access that came with it.",
            "Transfer done",
            MailBannerTone.Success,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [
                $"The project '{name}' now belongs to your account and follows your plan.",
                "Keys, apps and sign-in settings made by the previous owner still work. Review them and replace what you do not want to keep.",
                .. LagParagraphs(transfer),
            ],
            [new("Project", name), new("Previous owner", transfer.FromName)],
            null,
            "Review inherited access",
            Url(ReviewPath + transfer.Id + AccessSuffix),
            [],
            Footnote,
            MailPriority.High,
            $"transfer:{transfer.Id}:completed"), cancellationToken);

        foreach (var email in memberEmails)
        {
            await SendAsync(new TransferNoticeMail(
                email,
                $"'{name}' has a new owner",
                $"'{name}' has a new owner",
                "Your access did not change.",
                "New owner",
                MailBannerTone.Neutral,
                email,
                [$"The project '{name}' you are a member of now belongs to {transfer.ToEmail}. Your role and keys did not change."],
                [new("Project", name), new("New owner", transfer.ToEmail)],
                null,
                "Open TerraScale",
                Url(ProjectsPath),
                [],
                Footnote,
                MailPriority.Bulk,
                $"transfer:{transfer.Id}:completed:member:{email}"), cancellationToken);
        }
    }

    public static string? LagNotice(ProjectTransfer transfer) =>
        transfer.LaggingRegions.Count == 0
            ? null
            : transfer.LaggingRegions.Count == 1
                ? $"The server in {transfer.LaggingRegions[0]} had not seen the switch yet. Until it does, the project's existing API keys can still read and write data there, also keys you revoke now. Nothing else works there: {transfer.FromName} is refused in the console, and nobody can change keys, members, databases, buckets or settings there. Data written there meanwhile is kept, and your revocations reach that server when it is back. Revoke inherited keys you do not trust now. We will email you when every server has the new owner."
                : $"The servers in {string.Join(", ", transfer.LaggingRegions)} had not seen the switch yet. Until they do, the project's existing API keys can still read and write data there, also keys you revoke now. Nothing else works there: {transfer.FromName} is refused in the console, and nobody can change keys, members, databases, buckets or settings there. Data written there meanwhile is kept, and your revocations reach those servers when they are back. Revoke inherited keys you do not trust now. We will email you when every server has the new owner.";

    private static string[] LagParagraphs(ProjectTransfer transfer) => LagNotice(transfer) is { } notice ? [notice] : [];

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    public async ValueTask CaughtUpAsync(ProjectTransfer transfer, IReadOnlyList<string> regions, CancellationToken cancellationToken)
    {
        var name = transfer.NewName ?? transfer.ProjectName;
        var when = Moment(transfer.CaughtUpAt ?? transfer.SwitchedAt ?? transfer.CreatedAt);
        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"Every server now has '{name}' under your account",
            $"Every server now has '{name}' under your account",
            "The switch is complete everywhere.",
            "Switch complete",
            MailBannerTone.Success,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [$"{Capitalize(TransferLag.Describe(regions))} confirmed the switch at {when}. From now on the previous owner's access and any keys you revoked stop working there too."],
            [new("Project", name), new("Confirmed", when)],
            null,
            "Review inherited access",
            Url(ReviewPath + transfer.Id + AccessSuffix),
            [],
            Footnote,
            MailPriority.Normal,
            $"transfer:{transfer.Id}:caught-up"), cancellationToken);
    }

    public async ValueTask AskAgainAsync(ProjectTransfer transfer, TransferWarning cost, CancellationToken cancellationToken)
    {
        var by = Moment(transfer.ExpiresAt);
        string[] toSender =
        [
            $"The project '{transfer.ProjectName}' grew during the hold, and taking it now costs {transfer.ToEmail} more than when they accepted. They have been told what changed.",
            $"Nothing moved: the project stays with you and keeps working. {transfer.ToEmail} can review the new numbers and accept again until {by}; the hold starts again from that moment. You can still cancel the transfer.",
            "If nobody accepts by then, the offer ends and the project stays with you.",
        ];
        string[] toReceiver =
        [
            $"The project '{transfer.ProjectName}' grew during the hold, and taking it now costs you more than when you accepted: {cost.Message}",
            $"Nothing moved: the project stays with {transfer.FromName} and keeps working. Review the new numbers and accept again until {by} if you still want it; the hold starts again from that moment.",
            "If you do not accept by then, the offer ends and the project stays with the sender.",
        ];
        var parties = await PartiesAsync(transfer, cancellationToken);
        for (var index = 0; index < parties.Count; index++)
        {
            var (email, userId) = parties[index];
            var receiver = index > 0;
            await SendAsync(new TransferNoticeMail(
                email,
                receiver ? $"'{transfer.ProjectName}' grew: accept again to take it" : $"'{transfer.ProjectName}' grew: {transfer.ToEmail} is asked again",
                receiver ? $"'{transfer.ProjectName}' grew: accept again to take it" : $"'{transfer.ProjectName}' grew: {transfer.ToEmail} is asked again",
                "The receiver is asked again before the switch.",
                "Accept again",
                MailBannerTone.Warning,
                await NameAsync(userId, email, cancellationToken),
                receiver ? toReceiver : toSender,
                receiver
                    ? [new("Project", transfer.ProjectName), new("What changed", cost.Message), new("Accept by", by)]
                    : [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Accept by", by)],
                null,
                receiver ? "Review the offer" : "View transfer",
                Url(ReviewPath + transfer.Id),
                [],
                Footnote,
                MailPriority.High,
                $"transfer:{transfer.Id}:grew:{cost.Code}:{transfer.Version}:{userId}"), cancellationToken);
        }
    }

    public async ValueTask NoRoomAsync(ProjectTransfer transfer, TransferBlocker blocker, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var by = Moment(deadline);
        string[] toSender =
        [
            $"The project '{transfer.ProjectName}' no longer fits the plan of {transfer.ToEmail}, for example because it grew during the hold. They have been told what is missing.",
            $"Nothing moved: the project stays with you and keeps working, and you can use and change it as before. TerraScale tries the switch again every few minutes until {by}. A larger plan for {transfer.ToEmail}, or removing what does not fit, lets it go ahead. The transfer page shows the numbers.",
            "If it still does not fit by then, the transfer is cancelled and the project stays with you. Either of you can cancel it before that.",
        ];
        string[] toReceiver =
        [
            $"The project '{transfer.ProjectName}' no longer fits your plan, for example because it grew during the hold. What is missing: {blocker.Message}",
            $"Nothing moved: the project stays with {transfer.FromName} and keeps working. TerraScale tries the switch again every few minutes until {by}. A larger plan, or the sender removing what does not fit, lets it go ahead.",
            "If it still does not fit by then, the transfer is cancelled and the project stays with the sender. Either of you can cancel it before that.",
        ];
        var parties = await PartiesAsync(transfer, cancellationToken);
        for (var index = 0; index < parties.Count; index++)
        {
            var (email, userId) = parties[index];
            var receiver = index > 0;
            await SendAsync(new TransferNoticeMail(
                email,
                $"The switch of '{transfer.ProjectName}' is waiting for room",
                $"The switch of '{transfer.ProjectName}' is waiting for room",
                receiver ? "It no longer fits your plan." : $"It no longer fits the plan of {transfer.ToEmail}.",
                "Switch waiting",
                MailBannerTone.Warning,
                await NameAsync(userId, email, cancellationToken),
                receiver ? toReceiver : toSender,
                receiver
                    ? [new("Project", transfer.ProjectName), new("Missing", blocker.Message), new("Deadline", by)]
                    : [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Deadline", by)],
                null,
                "View transfer",
                Url(ReviewPath + transfer.Id),
                [],
                Footnote,
                MailPriority.High,
                $"transfer:{transfer.Id}:no-room:{blocker.Code}:{userId}"), cancellationToken);
        }
    }

    public async ValueTask StuckAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var switchAt = transfer.SwitchAt ?? transfer.CreatedAt;
        foreach (var (email, userId) in await PartiesAsync(transfer, cancellationToken))
        {
            await SendAsync(new TransferNoticeMail(
                email,
                $"The switch of '{transfer.ProjectName}' is waiting",
                $"The switch of '{transfer.ProjectName}' is waiting",
                "A TerraScale server did not confirm the switch.",
                "Switch waiting",
                MailBannerTone.Warning,
                await NameAsync(userId, email, cancellationToken),
                [
                    $"The switch of '{transfer.ProjectName}' was moved {transfer.Reschedules} times because a TerraScale server did not confirm it. We try again every hour; the next try is at {Moment(switchAt)}.",
                    "The project keeps working meanwhile. Either side can cancel. If it does not finish by the last day of the offer, it is cancelled and nothing changes.",
                ],
                [new("Project", transfer.ProjectName), new("Next try", Moment(switchAt))],
                null,
                "View transfer",
                Url(ReviewPath + transfer.Id),
                [],
                Footnote,
                MailPriority.Normal,
                $"transfer:{transfer.Id}:stuck:{transfer.Reschedules}:{userId}"), cancellationToken);
        }
    }

    private async ValueTask<IReadOnlyList<(string Email, string UserId)>> PartiesAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        var sender = await UserAsync(transfer.FromUserId, cancellationToken);
        return
        [
            (sender?.Email ?? string.Empty, transfer.FromUserId),
            (transfer.ToEmail, transfer.ToUserId ?? string.Empty),
        ];
    }

    private async ValueTask<IReadOnlyList<TransferMailLink>> CancelLinksAsync(ProjectTransfer transfer, CancellationToken cancellationToken)
    {
        if (transfer.Kind == TransferKinds.Admin)
        {
            return [];
        }

        if (await store.CancelSecretAsync(transfer.Id, cancellationToken) is not { } sealedToken)
        {
            return [];
        }

        return crypto.DecryptSecret(sealedToken) switch
        {
            string token => [new TransferMailLink("Did you not start this? Cancel it at once:", Url(CancelPath, token))],
            SecretDecryptFailed => [],
        };
    }

    private async ValueTask SendAsync(TransferNoticeMail mail, CancellationToken cancellationToken)
    {
        var to = mail.To;
        if (to.Length == 0)
        {
            return;
        }

        if (!outbox.IsConfigured)
        {
            return;
        }

        var rendered = await renderer.RenderAsync(mail, cancellationToken);
        switch (await outbox.EnqueueAsync(rendered, cancellationToken))
        {
            case MailEnqueued:
                break;
            case MailQueueUnavailable unavailable:
                LogMailUnavailable(logger, unavailable.Reason);
                break;
        }
    }

    private async ValueTask<UserInfo?> UserAsync(string? userId, CancellationToken cancellationToken)
    {
        if (userId is not { Length: > 0 })
        {
            return null;
        }

        return await authStore.GetUserByIdAsync(userId, cancellationToken) switch
        {
            UserInfo user => user,
            UserNotFound => null,
            SystemStorageError => null,
        };
    }

    private async ValueTask<string> NameAsync(string? userId, string fallback, CancellationToken cancellationToken) =>
        await UserAsync(userId, cancellationToken) is { } user ? Name(user) : fallback;

    private static string Name(UserInfo user) => user.Name.Trim() is { Length: > 0 } name ? name : user.Email;

    private static string HoldText(int hours) => hours <= 0 ? "a minute later" : $"{hours} hours later";

    private static string Day(DateTimeOffset value) => value.UtcDateTime.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    private static string Moment(DateTimeOffset value) => value.UtcDateTime.ToString("d MMMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private string Url(string path) => $"{config.PublicUrl.TrimEnd('/')}{path}";

    private string Url(string path, string token) => $"{config.PublicUrl.TrimEnd('/')}{path}?token={Uri.EscapeDataString(token)}";

    [LoggerMessage(EventId = 8351, Level = LogLevel.Warning, Message = "Transfer mail was not queued: {Reason}")]
    private static partial void LogMailUnavailable(ILogger logger, string reason);
}
