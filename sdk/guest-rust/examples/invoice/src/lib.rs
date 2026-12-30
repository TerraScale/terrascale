use serde::{Deserialize, Serialize};
use serde_json::json;
use terrascale_app::clients::{crypto, db_main, http, log, FetchRequest, XmlSignAlg};
use terrascale_app::directives::{Live, LiveMode, RenderOutput, Socket, SocketOutput};
use terrascale_app::error::Result;
use terrascale_app::router::Router;
use terrascale_app::types::{
    CronEvent, JobEvent, PaymentConfirmInput, PaymentQuoteInput, PaymentQuoteOutput, QueueEvent,
    RenderInput, Request, Response, WsCloseInput, WsMessageInput,
};
use terrascale_app::{
    export_cron, export_handle, export_job, export_payment_confirm, export_payment_quote,
    export_queue, export_render, export_upload, export_ws_close, export_ws_connect,
    export_ws_message,
};

const CERT_SECRET: &str = "nfe-cert";
const TAX_ENDPOINT: &str = "https://nfe.sefaz.gov.br/ws/NFeAutorizacao4";

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct InvoiceRequest {
    id: String,
    issuer_cnpj: String,
    recipient_cnpj: String,
    amount_cents: u64,
    series: u32,
    number: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
struct InvoiceRecord {
    issuer_cnpj: String,
    recipient_cnpj: String,
    amount_cents: u64,
    reference_id: String,
    certificate_not_after: String,
    tax_status: u16,
    tax_response: String,
    signed_xml: String,
    status: String,
}

fn xml_escape(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    for ch in input.chars() {
        match ch {
            '&' => out.push_str("&amp;"),
            '<' => out.push_str("&lt;"),
            '>' => out.push_str("&gt;"),
            '"' => out.push_str("&quot;"),
            '\'' => out.push_str("&apos;"),
            c => out.push(c),
        }
    }
    out
}

fn build_nfe_xml(input: &InvoiceRequest, reference_id: &str) -> String {
    let total = format!("{}.{:02}", input.amount_cents / 100, input.amount_cents % 100);
    format!(
        "<NFe xmlns=\"http://www.portalfiscal.inf.br/nfe\"><infNFe Id=\"{}\" versao=\"4.00\"><ide><serie>{}</serie><nNF>{}</nNF></ide><emit><CNPJ>{}</CNPJ></emit><dest><CNPJ>{}</CNPJ></dest><total><ICMSTot><vNF>{}</vNF></ICMSTot></total></infNFe></NFe>",
        xml_escape(reference_id),
        input.series,
        input.number,
        xml_escape(&input.issuer_cnpj),
        xml_escape(&input.recipient_cnpj),
        total
    )
}

fn issue_invoice(input: &InvoiceRequest) -> Result<InvoiceRecord> {
    let reference_id = format!("NFe{}", input.id);
    let unsigned_xml = build_nfe_xml(input, &reference_id);
    let signed = crypto().sign_xml(
        CERT_SECRET,
        &reference_id,
        XmlSignAlg::RsaSha256,
        unsigned_xml.as_bytes(),
    )?;

    let fetch_req = FetchRequest::new(TAX_ENDPOINT)
        .method("POST")
        .header("content-type", "application/xml; charset=utf-8")
        .client_certificate(CERT_SECRET)
        .timeout_ms(10_000)
        .body(signed.xml.clone());
    let tax_resp = http().fetch(&fetch_req)?;
    let tax_response = String::from_utf8_lossy(&tax_resp.body).into_owned();
    let signed_xml = String::from_utf8(signed.xml)?;

    let status = if (200..300).contains(&tax_resp.status) {
        "authorized".to_owned()
    } else {
        "rejected".to_owned()
    };

    let record = InvoiceRecord {
        issuer_cnpj: input.issuer_cnpj.clone(),
        recipient_cnpj: input.recipient_cnpj.clone(),
        amount_cents: input.amount_cents,
        reference_id,
        certificate_not_after: signed.certificate_not_after,
        tax_status: tax_resp.status,
        tax_response,
        signed_xml,
        status,
    };

    let invoices = db_main().collection::<InvoiceRecord>("invoices");
    let _ = invoices.upsert(&input.id, &record)?;
    let _ = log().info(&format!("invoice {} stored with status {}", input.id, record.status));
    Ok(record)
}

fn router() -> Router {
    Router::new()
        .layer(|req, next| {
            let mut resp = next.run(req)?;
            resp.set_header("x-app", "invoice");
            Ok(resp)
        })
        .get("/health", |_req| Response::json(200, &json!({ "ok": true })))
        .post("/invoices", |req| {
            let input: InvoiceRequest = req.json()?;
            let record = issue_invoice(&input)?;
            Response::json(201, &json!({ "id": input.id, "invoice": record }))
        })
        .get("/invoices/:id", |req| {
            let id = req.param("id").unwrap_or("");
            let invoices = db_main().collection::<InvoiceRecord>("invoices");
            match invoices.get(id)? {
                Some(doc) => Response::json(200, &doc),
                None => Response::json(404, &json!({ "error": "not_found" })),
            }
        })
        .get("/invoices/:id/live", |req| {
            let id = req.param("id").unwrap_or("");
            Live::new("render_invoice")
                .watch_collection("invoices")
                .room(format!("invoice:{}", id))
                .signals(&json!({ "invoiceId": id }))?
                .html(format!("<div id=\"invoice-status\">{}</div>", xml_escape(id)))
                .selector("#invoice-status")
                .into_response()
        })
}

fn handle_request(req: Request) -> Result<Response> {
    router().dispatch(req)
}

fn handle_queue(event: QueueEvent<InvoiceRequest>) -> Result<()> {
    let record = issue_invoice(&event.payload)?;
    let _ = log().info(&format!(
        "queue {} message {} attempt {} -> {}",
        event.queue, event.id, event.attempt, record.status
    ));
    Ok(())
}

fn handle_cron(event: CronEvent) -> Result<()> {
    let _ = log().info(&format!("cron {} at {}", event.name, event.scheduled_at));
    Ok(())
}

fn handle_job(event: JobEvent<InvoiceRequest>) -> Result<()> {
    let _ = issue_invoice(&event.payload)?;
    let _ = log().info(&format!("job {} completed", event.id));
    Ok(())
}

fn handle_payment_quote(input: PaymentQuoteInput) -> Result<PaymentQuoteOutput> {
    Ok(PaymentQuoteOutput::new(
        input.reference,
        4250,
        "brl",
        "Invoice settlement",
    )
    .language("pt-BR"))
}

fn handle_payment_confirm(input: PaymentConfirmInput) -> Result<()> {
    let _ = log().info(&format!(
        "payment confirmed reference={} receipt={} amount={} {}",
        input.reference, input.receipt, input.amount, input.currency
    ));
    Ok(())
}

fn handle_upload(req: Request) -> Result<Response> {
    if req.user.is_none() {
        return Response::json(401, &json!({ "error": "unauthorized" }));
    }
    Response::json(200, &json!({ "allowed": true }))
}

fn handle_render(input: RenderInput) -> Result<RenderOutput> {
    let count = input.changes.len();
    RenderOutput::new()
        .elements(
            format!("<div id=\"invoice-status\">updates: {}</div>", count),
            Some("#invoice-status"),
            Some(LiveMode::Outer),
        )
        .signals(&json!({ "updates": count }))
}

fn handle_ws_connect(_req: Request) -> Result<Response> {
    Socket::new().room("invoices").into_response()
}

fn handle_ws_message(input: WsMessageInput) -> Result<SocketOutput> {
    let text = String::from_utf8_lossy(&input.body).into_owned();
    Ok(SocketOutput::new().send_text(None::<&str>, text))
}

fn handle_ws_close(_input: WsCloseInput) -> Result<SocketOutput> {
    Ok(SocketOutput::new())
}

export_handle!(handle_request);
export_queue!(handle_queue);
export_cron!(handle_cron);
export_job!(handle_job);
export_payment_quote!(handle_payment_quote);
export_payment_confirm!(handle_payment_confirm);
export_upload!(handle_upload);
export_render!(render_invoice, handle_render);
export_ws_connect!(handle_ws_connect);
export_ws_message!(handle_ws_message);
export_ws_close!(handle_ws_close);
