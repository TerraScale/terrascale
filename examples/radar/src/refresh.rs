use crate::model::{Event, Month, Sums};
use crate::station::{now, status};
use serde::Deserialize;
use terrascale_app::clients::{AggregateMetric, AggregateRequest, Filter};
use terrascale_app::{clients::FetchRequest, secrets, telemetry};
#[derive(Deserialize)]
struct Feed {
    features: Vec<Feature>,
}
#[derive(Deserialize)]
struct Feature {
    id: String,
    properties: Properties,
    geometry: Geometry,
}
#[derive(Deserialize)]
struct Geometry {
    coordinates: [f64; 3],
}
#[derive(Deserialize)]
struct Properties {
    time: i64,
    mag: Option<f64>,
    place: Option<String>,
    r#type: String,
}
#[derive(Deserialize)]
struct Group {
    region: String,
    month: i64,
    mag: f64,
    n: u64,
}
use terrascale_app::{clients::TransactionOp, db_main, http, realtime, CronEvent, Error, Result};

pub fn calendar(timestamp: i64) -> (i64, i64) {
    let mut days = timestamp / 86400000;
    let mut y = 1970;
    loop {
        let length = if y % 4 == 0 && (y % 100 != 0 || y % 400 == 0) {
            366
        } else {
            365
        };
        if days < length {
            let mut month = 1;
            for size in [31, length - 337, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31] {
                if days < size {
                    break;
                }
                days -= size;
                month += 1;
            }
            return (y, month);
        }
        days -= length;
        y += 1;
    }
}

fn summarize(year: i64) -> Result<()> {
    let request = AggregateRequest::new()
        .filter(Filter::eq("year", year))
        .group_by(["month", "region", "mag"])
        .metric(AggregateMetric::count("n"));
    let rows = telemetry()
        .span("radar.group", || {
            db_main()
                .collection::<Event>("events")
                .aggregate_as::<Group>(&request)
        })?
        .rows;
    let mut operations = Vec::new();
    for step in 45..=90 {
        let mut bins = std::collections::BTreeMap::<(&str, i64), (u64, f64)>::new();
        for row in &rows {
            let mag = row.mag;
            if mag < step as f64 / 10. {
                continue;
            }
            let key = (row.region.as_str(), row.month);
            let entry = bins.entry(key).or_default();
            entry.0 += row.n;
            entry.1 = entry.1.max(mag);
        }
        let values = bins
            .into_iter()
            .map(|((region, month), (n, peak))| Month(region.to_owned(), month, n, peak))
            .collect::<Vec<_>>();
        operations.push(TransactionOp::upsert(
            "sums",
            format!("y{year}m{step}"),
            &Sums { year, bins: values },
        )?);
    }
    telemetry().span("radar.summary", || db_main().transaction(operations, false))?;
    Ok(())
}

pub fn refresh(event: CronEvent) -> Result<()> {
    if event.name == "cleanup" {
        crate::station::cleanup()?;
        let n = crate::reports::expire()?;
        telemetry().count("radar.removed_files", n as f64, None);
        let ran = telemetry().span("radar.last_refresh", || {
            db_main()
                .collection::<crate::station::Status>("radar_status")
                .get("cron")
        })?;
        if ran.is_some_and(|d| d.data.until > now()) {
            return Ok(());
        }
    }
    let source = secrets().get("RADAR_AGENT")?;
    if source.is_empty() {
        return Err(Error::invalid_request("Missing public feed client name"));
    }
    let request = FetchRequest::new(
        "https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/4.5_week.geojson",
    )
    .method("GET")
    .secret_header("User-Agent", "{{RADAR_AGENT}}")
    .client_certificate("RADAR_CERT");

    let response = http().fetch(&request)?;
    status(
        "feed",
        format!(
            "USGS HTTP {} · {:.1} KB",
            response.status,
            response.body.len() as f64 / 1000.
        ),
    )?;
    if response.status != 200 {
        return Err(Error::internal("USGS feed unavailable"));
    }
    let feed: Feed = response.json()?;
    let mut ops = Vec::new();
    let mut years = std::collections::BTreeSet::new();
    for Feature {
        id,
        properties,
        geometry,
    } in feed.features
    {
        let Properties {
            time: ts,
            mag,
            place,
            r#type,
        } = properties;
        let (Some(mag), Some(place)) = (mag, place) else {
            continue;
        };
        let [x, y, _] = geometry.coordinates;
        if r#type != "earthquake" || mag < 4.5 || !(1609459200000..4102444800000).contains(&ts) {
            continue;
        }
        let hemisphere = if y >= 0. { "North" } else { "South" };
        let sector = if x.abs() >= 120. {
            "Pacific"
        } else if x < -30. {
            "America"
        } else if x < 30. {
            "Atlantic"
        } else if y >= 0. {
            "Asia"
        } else {
            "Indian"
        };
        let (year, month) = calendar(ts);
        years.insert(year);
        let event = Event {
            time: ts,
            year,
            month,
            mag,
            lon: x,
            lat: y,
            place: place.chars().take(60).collect(),
            region: format!("{hemisphere} {sector}"),
        };
        ops.push(TransactionOp::upsert("events", id, &event)?);
    }
    for batch in ops.chunks(100) {
        telemetry().span("radar.refresh", || {
            db_main().transaction(batch.to_vec(), false)
        })?;
    }
    let n = years.len();
    for year in years {
        summarize(year)?;
    }
    status(
        "transaction",
        format!("{} events · {} monthly summaries", ops.len(), n * 46),
    )?;
    let purge = realtime().purge_cache(&["radar"], &[])?;
    status(
        "cache",
        format!("{} entries purged · {}", purge.purged, purge.delivered),
    )?;
    realtime().publish("radar", "refresh", Some(&ops.len()), &[])?;
    status("cron", format!("Updated {} events", ops.len()))?;
    Ok(())
}
