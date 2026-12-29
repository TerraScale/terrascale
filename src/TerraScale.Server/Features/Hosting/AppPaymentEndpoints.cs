using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal static class AppPaymentAccess
{
    internal const string Route = "/projects/{projectId}/apps/{app}/payments";

    internal static async ValueTask<IResult> WithOwnerAsync(HttpContext context, RequestAuth auth, SystemStore system,
        Func<AppKey, ValueTask<IResult>> action, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "private, no-store";
        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var name = DatabaseAccess.RouteValue(context, "app");
        if (!AppOrigins.IsValidName(name))
        {
            return AppEndpointSupport.Error(HostingError.Invalid("Invalid application name."));
        }

        return await OwnerSessionAccess.AuthorizeAsync(auth, system, context, projectId, ct) switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await action(new AppKey(granted.Project.Id, name)),
        };
    }
}

public sealed record AppPaymentSummary(string Reference, string Receipt, string? TenantId, string UserId,
    int Amount, string Currency, string Status, string? Reason, DateTimeOffset Created);

public sealed record AppPaymentPage(IReadOnlyList<AppPaymentSummary> Items, string? NextCursor);

public sealed class ListAppPaymentsEndpoint(RequestAuth auth, SystemStore system, DocumentEngine engine, HostingDatabase? database = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppPaymentAccess.Route);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List application orders and payment confirmation status");
        Description("Lists the orders of one hosted app, newest first, with amount, currency, payment status and whether the app confirmed the payment. Pass the returned cursor to read the next page. Requires the session of a project owner.");
        Produces<AppPaymentPage>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppPaymentAccess.WithOwnerAsync(HttpContext, auth, system, async key =>
        {
            if (database is null)
            {
                return AppEndpointSupport.Disabled();
            }

            var query = new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", JsonSerializer.SerializeToElement(key.ProjectId, HostingJson.Options)),
                    new FilterNode(FilterOperator.Eq, "app_id", JsonSerializer.SerializeToElement(key.Id, HostingJson.Options)),
                ]),
                Sort: [new SortSpec("id", SortDirection.Desc)],
                Limit: 100,
                Cursor: HttpContext.Request.Query["cursor"].FirstOrDefault(),
                IncludeTotal: false);
            return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Payments, query, cancellationToken) switch
            {
                QueryResponse page => Results.Json(new AppPaymentPage([.. page.Items.Select(SummaryFor)], page.NextCursor), HostingJson.Options),
                EngineValidationFailure => AppEndpointSupport.Error(HostingError.Invalid("Invalid payments cursor.")),
                CollectionNotFound or StorageFailure => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }, cancellationToken);

    private static AppPaymentSummary SummaryFor(StoredDocument document)
    {
        var order = document.Data["payment"].Deserialize<CheckoutOrder>(HostingJson.Options)!;
        var payment = order.Payment;
        return new AppPaymentSummary(payment.Reference, payment.Receipt, order.TenantId, order.UserId,
            payment.Amount, payment.Currency, order.Applied ? "confirmed" : order.Confirmed ? "paid, needs attention" : "unpaid",
            order.Applied || !order.Confirmed ? null : order.AttentionReason ?? "The application has not confirmed this receipt.", order.Created);
    }
}

public sealed class RetryAppPaymentEndpoint(RequestAuth auth, SystemStore system, AppPayments? payments = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(AppPaymentAccess.Route + "/{reference}/retry");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Retry application confirmation of a paid order");
        Description("Asks the app again to confirm an order that is paid but not confirmed yet. It never charges the buyer again. Requires the session of a project owner.");
        Produces(StatusCodes.Status204NoContent);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppPaymentAccess.WithOwnerAsync(HttpContext, auth, system, async key =>
        {
            if (payments is null)
            {
                return AppEndpointSupport.Disabled();
            }

            var reference = DatabaseAccess.RouteValue(HttpContext, "reference");
            return await payments.RetryAsync(key, reference, cancellationToken) switch
            {
                HostingSuccess => Results.NoContent(),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
}
