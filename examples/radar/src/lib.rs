mod model;
mod refresh;
use model::{Event, Filters, Month, Region, Sums};
use std::{
    collections::BTreeMap,
    fmt::Write,
    time::{Instant, SystemTime, UNIX_EPOCH},
};
use terrascale_app::{
    clients::{Filter, QueryRequest, SearchRequest, SortSpec},
    db_main, escape_html, export_cron, export_handle, Request, Response, Result, Router,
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
fn page(request: Request) -> Result<Response> {
    Router::new()
        .get("/lab", panel::show)
        .post("/lab", panel::action)
        .post("/watch", terrascale_app::require_user(panel::watch))
        .post("/import", terrascale_app::require_user(panel::upload))
        .get("/download/*key", reports::download)
        .get("/bulletins", links::live)
        .get("/articles", links::stream)
        .get("/", |_| render_map(Filters::default(), true))
        .get("/filter", |r| {
            render_map(r.datastar_signals()?.unwrap_or_default(), false)
        })
        .get("/land.svg", |_| {
            Ok(
                Response::bytes(200, "image/svg+xml", include_bytes!("land.svg").to_vec())
                    .cache_public(86400, &[]),
            )
        })
        .get("/datastar.js", |_| {
            Ok(Response::bytes(
                200,
                "text/javascript",
                include_bytes!("../../../src/TerraScale.Ui/wwwroot/vendor/datastar/datastar.js")
                    .to_vec(),
            )
            .cache_public(86400, &[]))
        })
        .dispatch(request)
}

fn render_map(args: Filters, first: bool) -> Result<Response> {
    let start = Instant::now();
    let now = refresh::calendar(
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis() as i64,
    )
    .0;
    let a = args.from.unwrap_or(2021).clamp(2021, now);
    let b = args.to.unwrap_or(now).clamp(2021, now);
    let step = (args.mag.unwrap_or(4.5).clamp(4.5, 9.) * 10.).round() as u64;
    let mag = step as f64 / 10.;
    let place = args
        .place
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
    let filter = Filter::and([
        Filter::gte("year", a.min(b)),
        Filter::lte("year", a.max(b)),
        Filter::gte("mag", mag),
    ]);
    let events = db_main().collection::<Event>("events");
    let (mut years, mut regions) = (Groups::new(), Groups::new());
    let mut calls = 0;
    let mut database = std::time::Duration::ZERO;
    let mut dots = Vec::new();
    if query.is_empty() {
        let ids = (a.min(b)..=a.max(b))
            .map(|year| format!("y{year}m{step}"))
            .collect::<Vec<_>>();
        let keys = ids.iter().map(String::as_str).collect::<Vec<_>>();
        let summaries = db_main().collection::<Sums>("sums");
        let req = QueryRequest::new()
            .filter(filter)
            .limit(100)
            .total(false)
            .select(Event::MAPPED)
            .order_by(SortSpec::desc("mag"))
            .order_by(SortSpec::desc("year"));
        let t = Instant::now();
        let (summaries, page) = terrascale_app::telemetry().span("radar.map", || {
            Ok::<_, terrascale_app::Error>((summaries.get_many(&keys)?, events.query(&req)?))
        })?;
        database += t.elapsed();
        calls += 2;
        for summary in summaries.iter().flatten() {
            let year = summary.data.year.to_string();
            for Region(region, n, peak) in &summary.data.regions {
                add(&mut years, &year, *n, *peak);
                add(&mut regions, region, *n, *peak);
            }
            for Month(region, _, n, peak) in &summary.data.bins {
                add(&mut years, &year, *n, *peak);
                add(&mut regions, region, *n, *peak);
            }
        }
        dots.extend(page.items.into_iter().map(|d| d.data));
    } else {
        let mut request = SearchRequest::new(&query)
            .filter(filter)
            .limit(200)
            .total(false);
        let mut offset = 0;
        loop {
            request = request.offset(offset);
            let t = Instant::now();
            let page = terrascale_app::telemetry()
                .span("radar.places", || events.search_with(&request))?;
            database += t.elapsed();
            calls += 1;
            let count = page.items.len();
            for d in page.items {
                add(&mut years, &d.data.year.to_string(), 1, d.data.mag);
                add(&mut regions, &d.data.region, 1, d.data.mag);
                dots.push(d.data);
            }
            if count < 200 {
                break;
            }
            offset += 200;
        }
        dots.sort_unstable_by(|a, b| b.mag.total_cmp(&a.mag));
        dots.truncate(100);
    }
    terrascale_app::telemetry().distribution(
        "radar.database_ms",
        database.as_secs_f64() * 1000.,
        None,
    );
    let total = years.values().map(|x| x.0).sum::<u64>();
    let mut points = String::new();
    for d in dots.iter().rev() {
        let x = 540. + 3. * d.lon;
        let y = 270. - 3. * d.lat;
        let m = d.mag;
        let rad = 3. + (m - 4.5).powi(2) * 0.76;
        let date = d.year * 100 + d.month;
        let place = escape_html(&d.place);
        let _=write!(points,"<g data-date='{date}' data-time='{3}' role='button' tabindex='-1' transform='translate({x:.1} {y:.1})' class='m{}'><title>M{m} · {place} · {}/{}</title><circle r='{rad:.1}'/><circle r='2.5'/></g>",m as u8,d.month,d.year,d.time);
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
                d.mag,
                escape_html(&d.place),
                d.month,
                d.year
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
    let body=format!("<section id='result' data-total='{total}'><article><div class='readout'><div><h2>{} earthquakes</h2><p>{caption}</p></div>{play}</div><svg viewBox='0 0 1080 540' aria-label='Epicentres sized by magnitude'><defs><mask id='coast'><image href='/radar/land.svg' width='1080' height='540'/></mask></defs><rect width='1080' height='540' mask='url(#coast)' fill='#20354a'/><path d='M0 270H1080M540 0V540' stroke='#7094a3' stroke-opacity='.5' stroke-dasharray='5 6'/>{points}</svg>{peak}</article><aside>{}{}</aside>",number_text(total),table("Year",years),table("Region",regions));
    let ms = database.as_secs_f64() * 1000.;
    let wasm = start.elapsed().as_secs_f64() * 1000. - ms;
    let times = if first {
        String::new()
    } else {
        let suffix = if calls == 1 { "" } else { "s" };
        format!("<span data-calls='{calls} database call{suffix}' data-db='{} ms' data-app='{} ms'></span>",duration(ms),duration(wasm))
    };
    let result = format!(
        "{body}<div id='network' hidden data-mode='{mode}'>{times}</div></section>"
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

mod links;
mod panel;
mod reports;
mod station;
terrascale_app::export_on_start!(station::start);
terrascale_app::export_on_stop!(station::stop);
terrascale_app::export_queue!(reports::consume);
terrascale_app::export_job!(reports::generate);
terrascale_app::export_tool!(handle_tool, links::tool);
terrascale_app::export_describe_manifest!(links::describe);
terrascale_app::export_ws_connect!(links::connect);
terrascale_app::export_ws_close!(links::disconnect);
terrascale_app::export_ws_message!(links::message);
terrascale_app::export_render!(links::update);
terrascale_app::export_proxy_transform!(articles, links::articles);
terrascale_app::export_payment_quote!(links::quote);
terrascale_app::export_payment_confirm!(links::confirm);
terrascale_app::export_upload!(panel::authorize);
