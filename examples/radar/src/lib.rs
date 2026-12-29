mod refresh;
use serde_json::{json, Value};
use std::{
    collections::BTreeMap,
    fmt::Write,
    time::{Instant, SystemTime, UNIX_EPOCH},
};
use terrascale_app::{
    clients::QueryRequest, db_main, escape_html, export_cron, export_handle, Request, Response,
    Result,
};

type Groups = BTreeMap<String, (u64, f64)>;
fn add(groups: &mut Groups, key: &str, n: u64, mag: f64) {
    let entry = groups.entry(key.to_owned()).or_default();
    entry.0 += n;
    entry.1 = entry.1.max(mag);
}
fn duration(ms: f64) -> String {
    if ms >= 10. {
        format!("{ms:.0}")
    } else {
        format!("{ms:.2}")
    }
}
fn number_text(n: u64) -> String {
    if n < 1000 {
        return n.to_string();
    }
    format!("{},{:03}", number_text(n / 1000), n % 1000)
}
fn table(name: &str, groups: Groups) -> String {
    let largest = groups.values().map(|x| x.0).max().unwrap_or(1);
    let mut html = format!(
        "<table><thead><tr><th>{name}</th><th>Events</th><th>Max M</th></tr></thead><tbody>"
    );
    for (label, (n, peak)) in groups {
        let _ = write!(
            html,
            "<tr><td style='--w:{}%'>{}</td><td>{}</td><td>{peak}</td></tr>",
            100 * n / largest,
            escape_html(&label),
            number_text(n)
        );
    }
    html + "</tbody></table>"
}
fn page(r: Request) -> Result<Response> {
    let start = Instant::now();
    if r.method != "GET" {
        return Ok(Response::text(405, "Read only"));
    }
    let path = r.path.strip_prefix("/radar").unwrap_or(&r.path);
    let first = matches!(path, "" | "/");
    match path {
        "/land.svg" => {
            return Ok(
                Response::bytes(200, "image/svg+xml", include_bytes!("land.svg").to_vec())
                    .cache_public(86400, &[]),
            )
        }
        "/datastar.js" => {
            return Ok(Response::bytes(
                200,
                "text/javascript",
                include_bytes!(env!("DATASTAR")).to_vec(),
            )
            .cache_public(86400, &[]))
        }
        "" | "/" | "/filter" => (),
        _ => return Ok(Response::text(404, "Unknown page")),
    }
    let now = refresh::calendar(
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis() as i64,
    )
    .0;
    let args: Value = if first {
        Value::Null
    } else {
        serde_json::from_str(&r.query_param("datastar").unwrap_or_default()).unwrap_or_default()
    };
    let number = |key: &str, d: f64| {
        args[key]
            .as_f64()
            .or_else(|| args[key].as_str()?.parse().ok())
            .filter(|v| v.is_finite())
            .unwrap_or(d)
    };
    let a = (number("from", 2021.) as i64).clamp(2021, now);
    let b = (number("to", now as f64) as i64).clamp(2021, now);
    let step = (number("mag", 4.5).clamp(4.5, 9.) * 10.).round() as u64;
    let mag = step as f64 / 10.;
    let place = args["place"]
        .as_str()
        .unwrap_or("")
        .chars()
        .take(60)
        .map(|c| if c.is_alphanumeric() { c } else { ' ' })
        .collect::<String>();
    let query = place
        .split_whitespace()
        .filter(|word| !matches!(word.to_lowercase().as_str(), "of" | "km"))
        .map(|w| format!("\"{w}\""))
        .collect::<Vec<_>>()
        .join(" ");
    let filter = json!({"op":"And","children":[{"field":"year","op":"Gte","value":a.min(b)},{"field":"year","op":"Lte","value":a.max(b)},{"field":"mag","op":"Gte","value":mag}]});
    let events = db_main().collection::<Value>("events");
    let (mut years, mut regions) = (Groups::new(), Groups::new());
    let mut calls = 0;
    let mut database = std::time::Duration::ZERO;
    let mut dots = Vec::new();
    if query.is_empty() {
        let ids = (a.min(b)..=a.max(b))
            .map(|year| format!("y{year}m{step}"))
            .collect::<Vec<_>>();
        let keys = ids.iter().map(String::as_str).collect::<Vec<_>>();
        let summaries = db_main().collection::<Value>("sums");
        let req = QueryRequest::new()
            .where_filter(filter)
            .limit(100)
            .total(false)
            .sort(json!([{"field":"mag","direction":"Desc"}]));
        let t = Instant::now();
        let summaries = summaries.get_many(&keys)?;
        let page = events.query(&req)?;
        database += t.elapsed();
        calls += 2;
        for summary in summaries.iter().flatten() {
            let year = summary.data["year"].to_string();
            for row in summary.data["bins"].as_array().into_iter().flatten() {
                let n = row[2].as_u64().unwrap_or_default();
                let peak = row[3].as_f64().unwrap_or_default();
                add(&mut years, &year, n, peak);
                add(&mut regions, row[0].as_str().unwrap_or_default(), n, peak);
            }
        }
        dots.extend(page.items.into_iter().map(|d| d.data));
    } else {
        let mut offset = 0;
        loop {
            let body = json!({"query":query,"where":filter,"limit":200,"offset":offset,"includeTotal":false});
            let t = Instant::now();
            let page = events.search(body)?;
            database += t.elapsed();
            calls += 1;
            let count = page.items.len();
            for d in page.items {
                let peak = d.data["mag"].as_f64().unwrap_or_default();
                add(&mut years, &d.data["year"].to_string(), 1, peak);
                add(
                    &mut regions,
                    d.data["region"].as_str().unwrap_or_default(),
                    1,
                    peak,
                );
                dots.push(d.data);
            }
            offset += count;
            if count < 200 {
                break;
            }
        }
        dots.sort_unstable_by(|a, b| {
            b["mag"]
                .as_f64()
                .partial_cmp(&a["mag"].as_f64())
                .unwrap_or(std::cmp::Ordering::Equal)
        });
        dots.truncate(100);
    }
    let total = years.values().map(|x| x.0).sum::<u64>();
    let mut points = String::new();
    for d in dots.iter().rev() {
        let x = 540. + 3. * d["lon"].as_f64().unwrap_or_default();
        let y = 270. - 3. * d["lat"].as_f64().unwrap_or_default();
        let m = d["mag"].as_f64().unwrap_or_default();
        let rad = 3. + (m - 4.5).powi(2) * 0.76;
        let date =
            d["year"].as_u64().unwrap_or_default() * 100 + d["month"].as_u64().unwrap_or_default();
        let place = escape_html(d["place"].as_str().unwrap_or(""));
        let _=write!(points,"<g data-date='{date}' transform='translate({x:.1} {y:.1})' class='m{}'><title>M{m} · {place} · {}/{}</title><circle r='{rad:.1}'/><circle r='2.5'/></g>",m as u8,d["month"],d["year"]);
    }
    let caption = if total == 0 {
        "Try a wider range".into()
    } else {
        format!("{} strongest mapped", dots.len())
    };
    let peak = dots
        .first()
        .map(|d| {
            format!(
                "<div class='peak'><strong>M{}</strong> {} · {}/{}</div>",
                d["mag"],
                escape_html(d["place"].as_str().unwrap_or("")),
                d["month"],
                d["year"]
            )
        })
        .unwrap_or_default();
    let play = if dots.len() > 1 {
        "<button type='button' id='play'>▶ Play timeline</button>"
    } else {
        ""
    };
    let mode = if query.is_empty() {
        "Daily totals"
    } else {
        "Place matches"
    };
    let body=format!("<section id='result'><article><div class='readout'><div><h2>{} earthquakes</h2><p>{caption}</p></div>{play}</div><svg viewBox='0 0 1080 540' aria-label='Epicentres sized by magnitude'><defs><mask id='coast'><image href='/radar/land.svg' width='1080' height='540'/></mask></defs><rect width='1080' height='540' mask='url(#coast)' fill='#254254'/><path d='M0 270H1080M540 0V540' stroke='#7094a3' stroke-opacity='.5' stroke-dasharray='5 6'/>{points}</svg>{peak}</article><aside>{}{}</aside>",number_text(total),table("Year",years),table("Region",regions));
    let ms = database.as_secs_f64() * 1000.;
    let wasm = start.elapsed().as_secs_f64() * 1000. - ms;
    let times = if first {
        String::new()
    } else {
        let suffix = if calls == 1 { "" } else { "s" };
        format!("<span>{calls} database call{suffix}</span><span>{} ms in database calls</span><span>{} ms in Wasm</span>",duration(ms),duration(wasm))
    };
    let result = format!(
        "{body}<footer><strong>{mode}</strong>{times}<span id='network'></span></footer></section>"
    );
    if first {
        Ok(Response::html(
            200,
            include_str!("page.html")
                .replace("LASTYEAR", &now.to_string())
                .replace("RESULTS", &result),
        )
        .cache_public(3600, &["radar"]))
    } else {
        Ok(Response::html(200, result).header("Cache-Control", "no-store"))
    }
}
export_handle!(page);
export_cron!(refresh::refresh);
