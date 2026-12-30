using TerraScale.Ui.Runtime;

namespace TerraScale.Docs.Pages.ViewModels;

internal static class TransactionCheckSnippets
{
    public const string Request = """
        {
          "operations": [
            { "op": "Check", "collection": "prices", "id": "basic", "ifUpdatedAt": "2026-12-30T11:00:00.1234567Z" },
            { "op": "Create", "collection": "orders", "data": { "plan": "basic", "total": 90 } }
          ]
        }
        """;

    public static readonly DocsCodeTab[] Tabs =
    [
        new("TypeScript", "TypeScript", """
            const price = unwrap(await db.collection('prices').get('basic'))
            const saved = await db.transaction((t) => {
              t.check('prices', 'basic', price.updatedAt).create('orders', { plan: 'basic', total: price.data.amount })
            })
            if (!saved.ok && saved.error.code === 'precondition_failed') {
              console.log('the price changed: nothing was saved')
            }
            """),
        new(".NET", "C#", """
            var outcome = await db.Transaction()
                .Check("prices", "basic", price.UpdatedAt)
                .Create("orders", new JsonObject { ["plan"] = "basic", ["total"] = 90 })
                .CommitAsync();

            Console.WriteLine(outcome switch
            {
                TransactionResponse => "order saved",
                ApiFailure { StatusCode: 412 } => "the price changed: nothing was saved",
                ApiFailure failure => failure.Message,
            });
            """),
        new("Go", "Go", """
            tx := db.BeginTransaction().
                Check("prices", "basic", price.UpdatedAt).
                Create("orders", map[string]any{"plan": "basic", "total": 90}, nil)
            if _, err := tx.Commit(ctx); terrascale.ErrorCode(err) == terrascale.CodePreconditionFailed {
                fmt.Println("the price changed: nothing was saved")
            } else if err != nil {
                return err
            }
            """),
        new("Rust", "Rust", """
            let saved = db
                .begin_transaction()
                .check("prices", "basic", &price.updated_at)
                .create("orders", &json!({ "plan": "basic", "total": 90 }), None)
                .commit(None)
                .await;
            match saved {
                Ok(_) => {}
                Err(error) if error.code == "precondition_failed" => println!("the price changed: nothing was saved"),
                Err(error) => return Err(error.into()),
            }
            """),
        new("Python", "Python", """
            tx = db.begin_transaction()
            tx.check("prices", "basic", price.updated_at)
            tx.create("orders", {"plan": "basic", "total": 90})
            try:
                tx.commit()
            except TerraScaleError as error:
                if error.code != "precondition_failed":
                    raise
                print("the price changed: nothing was saved")
            """),
        new("Kotlin", "Kotlin", """
            import kotlinx.serialization.json.buildJsonObject
            import kotlinx.serialization.json.put
            import tech.terrascale.sdk.TerraScaleError
            import tech.terrascale.sdk.TransactionOpKind
            import tech.terrascale.sdk.TransactionOperation

            val db = client.db("main")
            val price = db.collection("prices").get("basic")
            try {
                db.transaction(
                    listOf(
                        TransactionOperation.check("prices", "basic", price.updatedAt),
                        TransactionOperation(
                            op = TransactionOpKind.CREATE,
                            collection = "orders",
                            data = buildJsonObject { put("plan", "basic") },
                        ),
                    ),
                )
            } catch (error: TerraScaleError) {
                if (error.code != "precondition_failed") throw error
                println("the price changed: nothing was saved")
            }
            """),
        new("Dart", "Dart", """
            final db = client.db('main');
            final price = await db.collection('prices').get('basic');
            try {
              await db.transaction([
                TransactionOperation.check(collection: 'prices', id: 'basic', ifUpdatedAt: price.updatedAt),
                TransactionOperation(
                  op: TransactionOpKind.create,
                  collection: 'orders',
                  data: <String, Object?>{'plan': 'basic'},
                ),
              ]);
            } on TerraScaleError catch (error) {
              if (error.code != 'precondition_failed') rethrow;
              print('the price changed: nothing was saved');
            }
            """),
        new("Swift", "Swift", """
            let db = client.db("main")
            let price = try await db.collection("prices").get("basic")
            do {
                _ = try await db.transaction([
                    .check(collection: "prices", id: "basic", ifUpdatedAt: price.updatedAt),
                    TransactionOperation(op: .create, collection: "orders", data: .object(["plan": .string("basic")])),
                ])
            } catch let error as TerraScaleError where error.code == "precondition_failed" {
                print("the price changed: nothing was saved")
            }
            """),
        new("Blood", "Blood", """
            let tx = db.transaction()
            tx.check("prices", "basic", price.updated_at)?
            tx.create("orders", Order { plan: "basic", total: 90 })?
            let _ = tx.commit()?
            """),
    ];
}
