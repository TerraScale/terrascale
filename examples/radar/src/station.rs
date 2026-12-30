use crate::model::Event;
use serde::{Deserialize, Serialize};
use std::{
    cell::RefCell,
    time::{SystemTime, UNIX_EPOCH},
};
use terrascale_app::{
    clients::{
        AggregateMetric, AggregateRequest, Filter, HmacAlg, QueryRequest, SearchRequest, SortSpec,
        UpdateOptions, VectorSearchRequest,
    },
    crypto, db_main, log, telemetry, Error, Request, Result, StartEvent, StopEvent,
};

pub fn now() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
}
pub fn hex(data: &[u8]) -> String {
    data.iter().map(|b| format!("{b:02x}")).collect()
}

#[derive(Serialize, Deserialize)]
pub struct Status {
    #[serde(default)]
    pub at: u64,
    pub text: String,
    pub until: u64,
}
pub fn status(key: &str, text: impl Into<String>) -> Result<()> {
    let until = if key == "stop" {
        u64::MAX / 2
    } else if matches!(key, "feed" | "cron" | "transaction" | "cache") {
        now() + 90000
    } else {
        now() + 840
    };
    telemetry().span("radar.status", || {
        db_main().collection::<Status>("radar_status").upsert(
            key,
            &Status {
                at: now(),
                text: text.into(),
                until,
            },
        )
    })?;
    Ok(())
}
pub fn digest(data: &str) -> Result<String> {
    Ok(hex(&crypto().hmac(
        "RADAR_KEY",
        HmacAlg::Sha256,
        data.as_bytes(),
    )?))
}

pub fn allow(r: &Request, action: &str) -> Result<()> {
    if r.method == "POST" && r.header("origin") != Some(format!("https://{}", r.host).as_str()) {
        return Err(Error::forbidden("Open Radar to use this action"));
    }
    let minute = now() / 60;
    let slot = crypto()
        .hmac(
            "RADAR_KEY",
            HmacAlg::Sha256,
            format!("{minute}:{}", r.ip).as_bytes(),
        )?
        .first()
        .copied()
        .ok_or_else(|| Error::internal("Missing limiter digest"))?
        % 32;
    let id = format!("{action}-{minute}-{slot}");
    let doc = Status {
        at: now(),
        text: action.to_owned(),
        until: now() + 120,
    };
    match telemetry().span("radar.limit", || {
        db_main()
            .collection::<Status>("radar_limits")
            .insert_with_id(&id, &doc)
    }) {
        Ok(_) => Ok(()),
        Err(e) if e.http_status() == 409 || e.code() == "conflict" => Err(Error::http(
            429,
            "This action is busy. Try again next minute.",
        )),
        Err(e) => Err(e),
    }
}

#[derive(Deserialize, Serialize)]
pub struct Candidate {
    batch: String,
    place: String,
    mag: f64,
    vector: [f64; 4],
    until: u64,
    #[serde(default)]
    selected: bool,
}
#[derive(Serialize)]
struct Selected {
    selected: bool,
}
#[derive(Deserialize)]
struct Total {
    n: u64,
}
pub fn similar() -> Result<String> {
    let batch = hex(&crypto().random(12)?);
    let events = db_main().collection::<Event>("events");
    let req = QueryRequest::new()
        .filter(Filter::gte("mag", 6))
        .order_by(SortSpec::desc("mag"))
        .limit(10)
        .total(false);
    let mut shortlist = Vec::new();
    let mut pages = events.pages(req);
    for _ in 0..3 {
        let Some(page) = telemetry().span("radar.cursor", || pages.next().transpose())? else {
            break;
        };
        for d in page.items {
            let e = d.data;
            let (a, b) = (e.lat.to_radians(), e.lon.to_radians());
            shortlist.push(Candidate {
                batch: batch.clone(),
                place: e.place,
                mag: e.mag,
                until: now() + 840,
                selected: false,
                vector: [
                    a.cos() * b.cos(),
                    a.cos() * b.sin(),
                    a.sin(),
                    (e.mag - 6.) * 0.5,
                ],
            });
        }
    }
    let target = shortlist
        .first()
        .ok_or_else(|| Error::not_found("No major events"))?;
    let vectors = db_main().collection::<Candidate>("radar_vectors");
    let inserted = telemetry().span("radar.shortlist", || vectors.bulk_insert(&shortlist))?;
    let filter = Filter::eq("batch", batch);
    let request = VectorSearchRequest::new("vector", target.vector)
        .filter(filter.clone())
        .limit(2);
    let hits = telemetry().span("radar.nearest", || vectors.vector_search_with(&request))?;
    let hit = hits
        .items
        .get(1)
        .ok_or_else(|| Error::not_found("No similar event"))?;
    let candidate = telemetry()
        .span("radar.match", || vectors.get(&hit.id))?
        .ok_or_else(|| Error::not_found("Match expired"))?;
    let selected = telemetry().span("radar.select", || {
        vectors.update_with(
            &hit.id,
            &Selected { selected: true },
            &UpdateOptions::new().expected_updated_at(&candidate.updated_at),
        )
    })?;
    let search = SearchRequest::new(&target.place).limit(1);
    let places = telemetry().span("radar.place", || events.search_with(&search))?;
    let count = telemetry().span("radar.count", || {
        vectors.aggregate_as::<Total>(
            &AggregateRequest::new()
                .filter(filter.clone())
                .metric(AggregateMetric::count("n")),
        )
    })?;
    let n = count
        .rows
        .first()
        .ok_or_else(|| Error::internal("Missing shortlist count"))?
        .n;
    let marked = telemetry().span("radar.mark", || {
        vectors.bulk_update(filter.clone().into(), &Selected { selected: false })
    })?;
    let removed = telemetry().span("radar.discard", || vectors.bulk_delete(filter.into()))?;
    status(
        "bulk",
        format!(
            "{} inserted, {} reset, {} removed",
            inserted.count, marked.count, removed.count
        ),
    )?;
    status(
        "match",
        format!(
            "{} to M{} {} · {:.3} cosine · {} text matches",
            target.place,
            selected.data.mag,
            selected.data.place,
            hit.score,
            places.total.unwrap_or(places.items.len() as u64)
        ),
    )?;
    status("edit", "Matched the stored version")?;
    status(
        "cursor",
        format!("{n} events across {} pages", n.div_ceil(10)),
    )?;
    Ok(format!(
        "M{} near {}",
        selected.data.mag, selected.data.place
    ))
}

pub fn strongest_event() -> Result<Event> {
    let req = QueryRequest::new()
        .filter(Filter::gte("time", now().saturating_sub(604800) * 1000))
        .order_by(SortSpec::desc("mag"))
        .limit(1)
        .total(false);
    telemetry()
        .span("radar.week", || {
            db_main().collection::<Event>("events").query(&req)
        })?
        .items
        .into_iter()
        .next()
        .map(|d| d.data)
        .ok_or_else(|| Error::not_found("No events in the last seven days"))
}

thread_local! {static LABEL:RefCell<String>=const {RefCell::new(String::new())};}
pub fn start(input: StartEvent) -> Result<()> {
    LABEL.with(|label| {
        label.replace(format!(
            "{}…",
            input.instance.id.chars().take(8).collect::<String>()
        ))
    });
    Ok(())
}
pub fn instance() -> String {
    let calls = terrascale_app::current_instance().map_or(0, |i| i.calls);
    LABEL.with(|id| {
        format!(
            "{} · {calls} call{}",
            id.borrow(),
            if calls == 1 { "" } else { "s" }
        )
    })
}
pub fn stop(input: StopEvent) -> Result<()> {
    log().info(&format!("Radar stopped: {}", input.reason.as_str()))?;
    status("stop", format!("Last stop · {}", input.reason.as_str()))?;
    LABEL.with(|label| label.borrow_mut().clear());
    Ok(())
}
pub fn cleanup() -> Result<()> {
    let mut removed = 0;
    for name in [
        "radar_limits",
        "radar_vectors",
        "radar_watches",
        "radar_status",
    ] {
        removed += telemetry()
            .span("radar.expire", || {
                db_main()
                    .collection::<Status>(name)
                    .bulk_delete(Filter::lte("until", now()).into())
            })?
            .count;
    }
    status("cleanup", format!("{removed} expired rows removed"))
}
