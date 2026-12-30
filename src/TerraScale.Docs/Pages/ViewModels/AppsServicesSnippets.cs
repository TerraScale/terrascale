namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsServicesSnippets
{
    public const string DbGo = """
        type Order struct {
            Status string `json:"status"`
            Total  int    `json:"total"`
        }

        orders := ts.CollectionOf[Order]("orders")
        doc, err := orders.Insert(Order{Status: "open", Total: 2500})
        if err != nil {
            return ts.ErrorResponse(err)
        }
        page, err := orders.Query().WhereEq("status", "open").Sort("createdAt", ts.Desc).Limit(20).Run()
        if err != nil {
            return ts.ErrorResponse(err)
        }
        return ts.JSON(200, map[string]any{"created": doc.ID, "openCount": len(page.Items)})
        """;

    public const string DbTypeScript = """
        type Order = { status: string; total: number };

        const orders = c.env.db.collection<Order>("orders");
        const created = orders.insert({ status: "open", total: 2500 });
        if (!created.ok) return c.json({ error: created.error.code }, 400);

        const page = orders.query({
          where: { op: "Eq", field: "status", value: "open" },
          sort: [{ field: "createdAt", direction: "desc" }],
          limit: 20,
        });
        if (!page.ok) return c.json({ error: page.error.code }, 400);

        return c.json({ created: created.data.id, openCount: page.data.items.length });
        """;

    public const string DbRust = """
        let orders = db_main().collection::<Order>("orders");
        let doc = orders.insert(&Order { status: "open".to_owned(), total: 2500 })?;
        let query = QueryRequest::new()
            .where_filter(json!({ "op": "Eq", "field": "status", "value": "open" }))
            .limit(20);
        let page = orders.query(&query)?;
        Response::json(200, &json!({ "created": doc.id, "openCount": page.items.len() }))
        """;

    public const string FilesGo = """
        bucket := ts.Files("files")
        obj, err := bucket.Put("in/receipt.pdf", data, "application/pdf")
        if err != nil {
            return ts.ErrorResponse(err)
        }
        meta, bytes, err := bucket.Get(obj.Key)
        if err != nil {
            return ts.ErrorResponse(err)
        }
        return ts.Bytes(200, meta.ContentType, bytes)
        """;

    public const string FilesTypeScript = """
        const bucket = c.env.files.bucket("files");
        const put = bucket.put("in/receipt.pdf", data, { contentType: "application/pdf" });
        if (!put.ok) return c.json({ error: put.error.code }, 400);

        const got = bucket.get(put.data.key);
        if (!got.ok) return c.json({ error: got.error.code }, 404);
        return c.bytes(got.data.body, got.data.meta.contentType);
        """;

    public const string FilesRust = """
        let bucket = files("files");
        let obj = bucket.put("in/receipt.pdf", data, &PutOptions::new().content_type("application/pdf"))?;
        let (meta, bytes) = bucket.get(&obj.key, None)?;
        Ok(Response::bytes(200, &meta.content_type, bytes))
        """;

    public const string QueuesGo = """
        sent, err := ts.Queues.Send("orders", map[string]any{"orderId": orderID}, &ts.QueueSendOptions{
            DedupeKey: "order:" + orderID,
        })
        if err != nil {
            return ts.ErrorResponse(err)
        }

        //go:wasmexport on_queue_message
        func onQueueMessage() int32 {
            return ts.HandleQueue(func(ev *ts.QueueEvent[map[string]any]) error {
                return processOrderIdempotently(ev.ID, ev.Payload)
            })
        }
        """;

    public const string QueuesTypeScript = """
        import { ok } from "@terrascale/guest";

        const sent = c.env.queues
          .queue<{ orderId: string }>("orders")
          .send({ orderId }, { dedupeKey: `order:${orderId}` });

        app.queue<{ orderId: string }>("orders", (msg, env) => {
          processOrderIdempotently(msg.id, msg.payload.orderId, env);
          return ok(undefined);
        });
        """;

    public const string QueuesRust = """
        let sent = queues("orders").send_with(
            &json!({ "orderId": order_id }),
            &QueueSendOptions::new().dedupe_key(format!("order:{order_id}")),
        )?;

        fn handle_queue(ev: QueueEvent<OrderPayload>) -> Result<()> {
            process_order_idempotently(&ev.id, &ev.payload)
        }

        export_queue!(handle_queue);
        """;

    public const string JobsGo = """
        _, err := ts.Jobs.ScheduleAfter("send_reminder", map[string]any{"orderId": orderID}, 900, "remind:"+orderID)
        if err != nil {
            return ts.ErrorResponse(err)
        }

        //go:wasmexport on_cron
        func onCron() int32 {
            return ts.HandleCron(func(ev *ts.CronEvent) error {
                return runOnceForSlot(ev.Name, ev.ScheduledAt)
            })
        }
        """;

    public const string JobsTypeScript = """
        import { ok } from "@terrascale/guest";

        c.env.jobs.schedule("send_reminder", { orderId }, {
          delaySeconds: 900,
          dedupeKey: `remind:${orderId}`,
        });

        app.cron("nightly", (ev, env) => {
          runOnceForSlot(ev.name, ev.scheduledAt, env);
          return ok(undefined);
        });
        """;

    public const string JobsRust = """
        jobs().schedule(
            "send_reminder",
            &json!({ "orderId": order_id }),
            JobSchedule::DelaySeconds(900.0),
            Some(&format!("remind:{order_id}")),
            None,
        )?;

        fn handle_cron(ev: CronEvent) -> Result<()> {
            run_once_for_slot(&ev.name, &ev.scheduled_at)
        }

        export_cron!(handle_cron);
        """;

    public const string SecretsCli = """
        ts app secrets set API_TOKEN --kind text --file ./token.txt
        ts app secrets list my-app
        ts app secrets delete API_TOKEN my-app --yes
        """;

    public const string NfeManifest = """
        {
          "abi": 2,
          "name": "nfe-emitter",
          "component": "dist/app.wasm",
          "databases": { "main": { "name": "fiscal", "access": "write" } },
          "fetch": { "allow": ["nfe.sefaz.gov.br", "*.sefaz.gov.br"] }
        }
        """;

    public const string NfeSecretCli = """
        ts app secrets set SEFAZ_A1 nfe-emitter --kind pkcs12 --file ./cert-a1.pfx --password-file ./cert-pass.txt
        """;

    public const string NfeGo = """
        signed, err := ts.Crypto.SignXML("SEFAZ_A1", "NFe"+id, "rsa-sha256", unsignedXML)
        if err != nil {
            return ts.ErrorResponse(err)
        }
        resp, err := ts.Fetch.Do(ts.FetchRequest{
            URL:               "https://nfe.sefaz.gov.br/ws/NFeAutorizacao4",
            Method:            "POST",
            Headers:           []ts.Header{{"content-type", "application/xml; charset=utf-8"}},
            ClientCertificate: "SEFAZ_A1",
            TimeoutMs:         10000,
            Body:              signed.SignedXML,
        })
        if err != nil {
            return ts.ErrorResponse(err)
        }
        return ts.JSON(200, map[string]any{
            "status":              resp.Status,
            "certificateNotAfter": signed.CertificateNotAfter,
        })
        """;

    public const string NfeTypeScript = """
        const xmlBytes = new TextEncoder().encode(unsignedXml);
        const signed = c.env.crypto.signXml("SEFAZ_A1", `NFe${id}`, "rsa-sha256", xmlBytes);
        if (!signed.ok) return c.json({ error: signed.error.code }, 400);

        const resp = c.env.http.fetch("https://nfe.sefaz.gov.br/ws/NFeAutorizacao4", {
          method: "POST",
          headers: { "content-type": "application/xml; charset=utf-8" },
          clientCertificate: "SEFAZ_A1",
          timeoutMs: 10_000,
          body: signed.data.xml,
        });
        if (!resp.ok) return c.json({ error: resp.error.code }, 502);

        return c.json({
          status: resp.data.status,
          certificateNotAfter: signed.data.certificateNotAfter,
        });
        """;

    public const string NfeRust = """
        let reference_id = format!("NFe{}", input.id);
        let signed = crypto().sign_xml(
            "SEFAZ_A1",
            &reference_id,
            XmlSignAlg::RsaSha256,
            unsigned_xml.as_bytes(),
        )?;
        let fetch_req = FetchRequest::new("https://nfe.sefaz.gov.br/ws/NFeAutorizacao4")
            .method("POST")
            .header("content-type", "application/xml; charset=utf-8")
            .client_certificate("SEFAZ_A1")
            .timeout_ms(10_000)
            .body(signed.xml.clone());
        let tax_resp = http().fetch(&fetch_req)?;
        Response::json(200, &json!({
            "status": tax_resp.status,
            "certificateNotAfter": signed.certificate_not_after,
        }))
        """;
}
