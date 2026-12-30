use crate::station::{allow, status, strongest_event};
use serde::{Deserialize, Serialize};
use terrascale_app::{
    apps,
    clients::{AppDescription, LocalizedLabel, MenuEntry, ToolEntry, ToolInput, ToolOutput},
    escape_html, log, Error, Live, PaymentConfirmInput, PaymentQuoteInput, PaymentQuoteOutput,
    Proxy, ProxyEvent, ProxyInput, ProxyOutput, RenderInput, RenderOutput, Request, Response,
    Result, Socket, SocketOutput, WsMessageInput,
};

#[derive(Deserialize)]
pub struct Empty {}
#[derive(Serialize)]
pub struct Peak {
    magnitude: f64,
    place: String,
    time: i64,
}
pub fn tool(_: ToolInput<Empty>) -> Result<ToolOutput<Peak>> {
    let e = strongest_event()?;
    Ok(ToolOutput::new(Peak {
        magnitude: e.mag,
        place: e.place,
        time: e.time,
    }))
}
pub fn describe() -> Result<AppDescription> {
    Ok(apps::describe()
        .menu(MenuEntry::new(
            "radar",
            "/",
            LocalizedLabel::new("Radar sísmico", "Earthquake radar"),
        ))
        .permission("read", "Read the strongest earthquake this week")
        .tool(
            ToolEntry::no_args(
                "strongest",
                "handle_tool",
                LocalizedLabel::new("Maior terremoto", "Strongest earthquake this week"),
            )
            .permission("read"),
        )
        .build())
}
#[derive(Serialize)]
struct Stamp {
    x: i32,
    y: i32,
    color: u8,
}
#[derive(Deserialize)]
struct Stamped {
    cells: usize,
}
pub fn stamp() -> Result<String> {
    let apps = apps::registry()?;
    let q = strongest_event()?;
    let mark = Stamp {
        x: ((q.lon + 180.) / 360. * 128.) as i32,
        y: ((90. - q.lat) / 180. * 80.) as i32,
        color: 7,
    };
    let payload = Stamp {
        x: mark.x.clamp(1, 126),
        y: mark.y.clamp(1, 78),
        ..mark
    };
    let text = match apps::call_with_payload::<Stamped, _>("wall", "handle_tool", &payload) {
        Ok(result) => format!("{} apps · {} pixels on Wall", apps.len(), result.cells),
        Err(error) => format!("{} apps · Wall unavailable ({})", apps.len(), error.code()),
    };
    status("apps", &text)?;
    Ok(text)
}
pub fn live(_: Request) -> Result<Response> {
    Live::new("render")
        .room("radar")
        .html("<span id='broadcast'>Listening for bulletins</span>")
        .into_response()
}
#[derive(Serialize)]
struct Bulletin {
    ready: bool,
}
pub fn update(input: RenderInput) -> Result<RenderOutput> {
    let event = input.message.map_or(input.event, |m| m.event);
    Ok(RenderOutput::new()
        .signals(&Bulletin {
            ready: event == "ready",
        })?
        .elements(
            format!(
                "<span id='broadcast'>Bulletin · {}</span>",
                escape_html(&event)
            ),
            None::<String>,
            None,
        ))
}
pub fn disconnect(_: terrascale_app::WsCloseInput) -> Result<SocketOutput> {
    terrascale_app::telemetry().count("radar.room_closed", 1., None);
    Ok(SocketOutput::new())
}
pub fn connect(r: Request) -> Result<Response> {
    if r.path != "/room" {
        return Ok(Response::text(404, "Unknown room"));
    }
    allow(&r, "room")?;
    Socket::new().room("radar").into_response()
}
pub fn message(input: WsMessageInput) -> Result<SocketOutput> {
    if input.binary || input.body != b"peak" {
        return Ok(SocketOutput::new().close(Some(1008), Some("Use peak")));
    }
    let e = strongest_event()?;
    Ok(SocketOutput::new()
        .send_text(None::<String>, format!("M{} · {}", e.mag, e.place))
        .close(Some(1000), Some("Peak sent")))
}
pub fn stream(r: Request) -> Result<Response> {
    allow(&r, "stream")?;
    Proxy::new("https://stream.wikimedia.org/v2/stream/recentchange")
        .header("Accept", "text/event-stream")
        .secret_header("User-Agent", "{{RADAR_AGENT}}")
        .idle_timeout_ms(10000)
        .transform("articles")
        .into_response()
}
pub fn articles(input: ProxyInput) -> Result<ProxyOutput> {
    let related = input
        .data
        .as_deref()
        .is_some_and(|d| d.to_lowercase().contains("earthquake"));
    let text = if related {
        "Earthquake reference"
    } else {
        "Other article"
    };
    Ok(ProxyOutput::new()
        .event(ProxyEvent::data(format!("{} · {text}", input.index + 1)))
        .done(input.index >= 19))
}
pub fn quote(input: PaymentQuoteInput) -> Result<PaymentQuoteOutput> {
    Ok(PaymentQuoteOutput::new(
        input.reference,
        100,
        "usd",
        "Radar tip",
    ))
}
pub fn confirm(input: PaymentConfirmInput) -> Result<()> {
    if input.receipt.is_empty()
        || input.amount != 100
        || input.currency != "usd"
        || input.reference.is_empty()
    {
        return Err(Error::invalid_request("Invalid tip receipt"));
    }
    log().info("Radar tip receipt validated")?;
    Ok(())
}
