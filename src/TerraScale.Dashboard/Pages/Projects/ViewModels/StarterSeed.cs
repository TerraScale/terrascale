using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.ViewModels;

public static class StarterSeed
{
    private const string DatabaseName = StarterSeedNames.Database;
    private const string Customers = StarterSeedNames.Customers;
    private const string Orders = StarterSeedNames.Orders;
    private const string Events = StarterSeedNames.Events;
    private const string CustomerRelation = StarterSeedNames.CustomerRelation;

    private readonly record struct Step(bool Ok, bool Created, ApiFailure? Failure);

    private sealed record SampleCustomer(string FullName, string Email, IReadOnlyList<(string Number, double Total, string Channel)> Orders);

    private static readonly SampleCustomer[] Samples =
    [
        new("Ada Lovelace", "ada@starter.terrascale.dev", [("SO-1001", 129.5d, "web"), ("SO-1002", 42d, "mobile")]),
        new("Grace Hopper", "grace@starter.terrascale.dev", [("SO-1003", 310.25d, "web")]),
        new("Alan Turing", "alan@starter.terrascale.dev", [("SO-1004", 18.75d, "partner"), ("SO-1005", 0d, "web")]),
    ];

    public static async Task<StarterSeedOutcome> RunAsync(TerraScaleClient client, string projectId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var created = new List<string>();

        var database = Classify(await client.Projects.CreateDatabaseAsync(projectId, DatabaseName, cancellationToken));
        if (database.Failure is { } databaseFailure)
        {
            return new StarterSeedFailed("create database 'starter'", databaseFailure);
        }

        Track(created, database, $"database {DatabaseName}");
        var db = client.Database(projectId, DatabaseName);

        var customers = Classify(await db.CreateCollectionAsync(Customers, CustomerSchema(), cancellationToken));
        if (customers.Failure is { } customersFailure)
        {
            return new StarterSeedFailed("create the 'customers' collection", customersFailure);
        }

        Track(created, customers, "customers collection");
        var orders = Classify(await db.CreateCollectionAsync(Orders, OrderSchema(), cancellationToken));
        if (orders.Failure is { } ordersFailure)
        {
            return new StarterSeedFailed("create hybrid 'orders'", ordersFailure);
        }

        Track(created, orders, "hybrid orders");
        var relation = await EnsureRelationAsync(db, cancellationToken);
        if (relation.Failure is { } relationFailure)
        {
            return new StarterSeedFailed("add relation orders.customer", relationFailure);
        }

        Track(created, relation, "relation orders.customer → customers");
        var events = Classify(await db.CreateCollectionAsync(Events, CollectionMode.Schemaless, cancellationToken));
        if (events.Failure is { } eventsFailure)
        {
            return new StarterSeedFailed("create schemaless 'events'", eventsFailure);
        }

        Track(created, events, "schemaless events");
        return await SeedDocumentsAsync(db, events.Created, created, cancellationToken);
    }

    public static CollectionSchemaBuilder CustomerSchema() =>
        new CollectionSchemaBuilder()
            .Schema()
            .Text("full_name", required: true, searchable: true, minLength: 1, maxLength: 120)
            .Text("email_address", required: true, unique: true, maxLength: 254);

    public static CollectionSchemaBuilder OrderSchema() =>
        new CollectionSchemaBuilder()
            .Hybrid()
            .Text("order_number", required: true, unique: true, maxLength: 32)
            .Ref("customer_id", Customers, OnDeleteAction.Cascade, required: true)
            .Real("total_amount", required: true, min: 0d)
            .Index("by_customer", "customer_id");

    private static async Task<StarterSeedOutcome> SeedDocumentsAsync(
        DatabaseClient db,
        bool seedEvents,
        List<string> created,
        CancellationToken cancellationToken)
    {
        var customerCount = 0;
        var orderCount = 0;
        var eventCount = 0;
        foreach (var sample in Samples)
        {
            var (customer, customerCreated) = await EnsureCustomerAsync(db.Collection(Customers), sample, cancellationToken);
            var (customerId, customerFailure) = customer switch
            {
                StoredDocument document => (document.Id, (ApiFailure?)null),
                ApiFailure failure => (string.Empty, failure),
            };
            if (customerFailure is { } failed)
            {
                return new StarterSeedFailed($"insert customer {sample.Email}", failed);
            }

            customerCount += customerCreated ? 1 : 0;
            foreach (var (number, total, channel) in sample.Orders)
            {
                var order = Classify(await db.Collection(Orders).InsertAsync(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["order_number"] = number,
                        ["customer_id"] = customerId,
                        ["total_amount"] = total,
                        ["channel"] = channel,
                        ["tags"] = new[] { "starter", channel },
                    },
                    cancellationToken));
                if (order.Failure is { } orderFailure)
                {
                    return new StarterSeedFailed($"insert order {number}", orderFailure);
                }

                orderCount += order.Created ? 1 : 0;
            }

            if (seedEvents)
            {
                var signal = Classify(await db.Collection(Events).InsertAsync(
                    new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["type"] = "customer.signup",
                        ["customer_email"] = sample.Email,
                        ["source"] = "dashboard-starter",
                        ["context"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["orders"] = sample.Orders.Count,
                            ["vip"] = sample.Orders.Sum(static o => o.Total) > 100d,
                        },
                    },
                    cancellationToken));
                if (signal.Failure is { } signalFailure)
                {
                    return new StarterSeedFailed("insert schemaless event", signalFailure);
                }

                eventCount += signal.Created ? 1 : 0;
            }
        }

        return new StarterSeedReport(DatabaseName, customerCount, orderCount, eventCount, created);
    }

    private static async Task<(InsertDocumentOutcome Outcome, bool Created)> EnsureCustomerAsync(CollectionClient customers, SampleCustomer sample, CancellationToken cancellationToken)
    {
        var inserted = await customers.InsertAsync(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["full_name"] = sample.FullName,
                ["email_address"] = sample.Email,
            },
            cancellationToken);
        return inserted switch
        {
            StoredDocument => (inserted, true),
            ApiFailure failure => (WorkspaceResponses.IsConflict(failure) ? await FindCustomerAsync(customers, sample.Email, failure, cancellationToken) : failure, false),
        };
    }

    private static async Task<InsertDocumentOutcome> FindCustomerAsync(
        CollectionClient customers,
        string email,
        ApiFailure original,
        CancellationToken cancellationToken)
    {
        var found = await customers.Query().Where("email_address", email).Limit(1).RunAsync(cancellationToken);
        return found switch
        {
            QueryResponse page => page.Items.Count > 0 ? page.Items[0] : original,
            ApiFailure failure => failure,
        };
    }

    private static async Task<Step> EnsureRelationAsync(DatabaseClient db, CancellationToken cancellationToken)
    {
        var definition = await db.GetCollectionAsync(Orders, cancellationToken);
        return definition switch
        {
            CollectionDefinition collection => collection.Relations.Any(static r => string.Equals(r.Name, CustomerRelation, StringComparison.Ordinal))
                ? new Step(true, false, null)
                : Classify(await db.Collection(Orders).AddRelationAsync(CustomerRelation, Customers, "customer_id", cancellationToken: cancellationToken)),
            ApiFailure failure => new Step(false, false, failure),
        };
    }

    private static void Track(List<string> created, Step step, string label)
    {
        if (step.Created)
        {
            created.Add(label);
        }
    }

    private static Step Classify(CreateDatabaseOutcome outcome) => outcome switch
    {
        DatabaseInfo => new Step(true, true, null),
        ApiFailure failure => FromFailure(failure),
    };

    private static Step Classify(CreateCollectionOutcome outcome) => outcome switch
    {
        CollectionDefinition => new Step(true, true, null),
        ApiFailure failure => FromFailure(failure),
    };

    private static Step Classify(AddRelationOutcome outcome) => outcome switch
    {
        CollectionDefinition => new Step(true, true, null),
        ApiFailure failure => FromFailure(failure),
    };

    private static Step Classify(InsertDocumentOutcome outcome) => outcome switch
    {
        StoredDocument => new Step(true, true, null),
        ApiFailure failure => FromFailure(failure),
    };

    private static Step FromFailure(ApiFailure failure) =>
        WorkspaceResponses.IsConflict(failure) ? new Step(true, false, null) : new Step(false, false, failure);
}
