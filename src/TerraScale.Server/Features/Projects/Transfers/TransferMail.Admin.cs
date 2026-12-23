using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed partial class TransferMail
{
    private const string SupportFootnote = "If you think this is wrong, reply to this email or write to support@terrascale.tech before the move.";

    private async ValueTask AdminOfferedAsync(ProjectTransfer transfer, UserInfo owner, bool known, CancellationToken cancellationToken)
    {
        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"TerraScale support is moving '{transfer.ProjectName}' to you",
            known ? $"'{transfer.ProjectName}' can move to your account" : "A TerraScale project can move to this address",
            "Review and accept the project.",
            "Support transfer",
            MailBannerTone.Brand,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [
                $"TerraScale support started moving the project '{transfer.ProjectName}' to this address, as you requested.",
                known
                    ? "Open it to see what it contains and how it fits your plan, then accept. After you accept, it moves 72 hours later; you can decline until then."
                    : "Create a TerraScale account with this address to accept it. After you accept, it moves 72 hours later.",
            ],
            [new("Project", transfer.ProjectName), new("Offer ends", Day(transfer.ExpiresAt))],
            null,
            known ? "Review the project" : "Create an account",
            known ? Url(ReviewPath + transfer.Id) : Url(RegisterPath),
            [],
            Footnote,
            MailPriority.High,
            $"transfer:{transfer.Id}:offered"), cancellationToken);

        await SendAsync(new TransferNoticeMail(
            owner.Email,
            $"TerraScale support is moving '{transfer.ProjectName}' to another account",
            $"'{transfer.ProjectName}' may move to {transfer.ToEmail}",
            "Support started an ownership transfer.",
            "Support transfer",
            MailBannerTone.Warning,
            Name(owner),
            [
                $"TerraScale support started moving your project '{transfer.ProjectName}' to {transfer.ToEmail}, based on a verified request.",
                $"Reason given: {transfer.AdminReason}",
                "From now on you can read the project, but changes to it are paused until it moves or support cancels the transfer. If they accept, the project moves 72 hours later. Only support can cancel it.",
            ],
            [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Offer ends", Day(transfer.ExpiresAt))],
            null,
            "View transfer",
            Url(ReviewPath + transfer.Id),
            [],
            SupportFootnote,
            MailPriority.High,
            $"transfer:{transfer.Id}:offered:sender"), cancellationToken);
    }

    private async ValueTask AdminScheduledAsync(ProjectTransfer transfer, DateTimeOffset switchAt, CancellationToken cancellationToken)
    {
        if (await UserAsync(transfer.FromUserId, cancellationToken) is { } owner)
        {
            await SendAsync(new TransferNoticeMail(
                owner.Email,
                $"'{transfer.ProjectName}' moves to {transfer.ToEmail} on {Moment(switchAt)}",
                $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
                "Support transfer accepted.",
                "Support transfer",
                MailBannerTone.Warning,
                Name(owner),
                [
                    $"{transfer.ToEmail} accepted the project '{transfer.ProjectName}', which TerraScale support is moving. It moves on {Moment(switchAt)}.",
                    $"Reason given: {transfer.AdminReason}",
                ],
                [new("Project", transfer.ProjectName), new("To", transfer.ToEmail), new("Switch", Moment(switchAt))],
                null,
                "View transfer",
                Url(ReviewPath + transfer.Id),
                [],
                SupportFootnote,
                MailPriority.High,
                $"transfer:{transfer.Id}:scheduled:{transfer.Version}:sender"), cancellationToken);
        }

        await SendAsync(new TransferNoticeMail(
            transfer.ToEmail,
            $"'{transfer.ProjectName}' moves to you on {Moment(switchAt)}",
            $"'{transfer.ProjectName}' moves on {Moment(switchAt)}",
            "You accepted the project.",
            "Transfer accepted",
            MailBannerTone.Brand,
            await NameAsync(transfer.ToUserId, transfer.ToEmail, cancellationToken),
            [$"You accepted the project '{transfer.ProjectName}'. It moves to your account on {Moment(switchAt)}. You can still decline on the transfer page until then. After the move the project is yours and only you can give it back."],
            [new("Project", transfer.ProjectName), new("Switch", Moment(switchAt))],
            null,
            "View transfer",
            Url(ReviewPath + transfer.Id),
            [],
            Footnote,
            MailPriority.Normal,
            $"transfer:{transfer.Id}:scheduled:{transfer.Version}"), cancellationToken);
    }
}
