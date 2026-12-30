use crate::{
    links, reports,
    station::{self, allow, digest, now, status, Status},
};
use std::{collections::BTreeMap, fmt::Write, time::Instant};
use terrascale_app::{
    auth, db_main, escape_html, files, log, sign_in_url, sign_out_url, telemetry, Cookie, Error,
    Request, Response, Result,
};
pub fn authorize(r: Request) -> Result<Response> {
    if !r.is_authenticated() {
        return Ok(Response::text(401, "Sign in to import a watch"));
    }
    allow(&r, "upload")?;
    Ok(Response::ok())
}
fn user(r: &Request) -> Result<String> {
    let id = &r
        .user
        .as_ref()
        .ok_or_else(|| Error::forbidden("Sign in first"))?
        .id;
    digest(id)
}
fn save(r: &Request, place: &str) -> Result<()> {
    if place.is_empty()
        || place.chars().count() > 60
        || !place
            .chars()
            .all(|c| c.is_alphanumeric() || " .,-'".contains(c))
    {
        return Err(Error::invalid_request(
            "Use a single place up to 60 characters",
        ));
    }
    let id = user(r)?;
    let doc = Status {
        at: now(),
        text: place.to_string(),
        until: now() + 840,
    };
    telemetry().span("radar.watch", || {
        db_main()
            .collection::<Status>("radar_watches")
            .upsert(&id, &doc)
    })?;
    Ok(())
}
pub fn watch(r: Request) -> Result<Response> {
    allow(&r, "watch")?;
    if r.form_value("action").as_deref() == Some("remove") {
        let id = user(&r)?;
        telemetry().span("radar.remove", || {
            db_main().collection::<Status>("radar_watches").delete(&id)
        })?;
        return panel(r, "Watch removed");
    }
    save(&r, &r.form_value("place").unwrap_or_default())?;
    panel(r, "Private watch saved")
}
pub fn upload(r: Request) -> Result<Response> {
    let [item] = r.uploads.as_slice() else {
        return Err(Error::invalid_request("Choose one text file"));
    };
    if item.size_bytes > 262144
        || item.content_type != "text/plain"
        || !item.file_name.to_lowercase().ends_with(".txt")
    {
        return Err(Error::invalid_request("Choose a .txt file"));
    }
    let bucket = files("radar");
    let (_, bytes) = bucket.get(&item.key, None)?;
    bucket.delete(&item.key)?;
    let place = std::str::from_utf8(&bytes)
        .map_err(|_| Error::invalid_request("Use UTF-8 text"))?
        .trim();
    save(&r, place)?;
    let size = format!("{:.3}", bytes.len() as f64 / 1000.);
    let id = format!("upload-{}", user(&r)?);
    status(&id, format!("{size} KB imported, source deleted"))?;
    panel(r, "Private watch imported")
}
pub fn show(r: Request) -> Result<Response> {
    panel(r, "")
}
pub fn action(r: Request) -> Result<Response> {
    let action = r.form_value("action").unwrap_or_default();
    if action == "walk" {
        let mut notices = Vec::new();
        for step in ["report", "similar", "cancel", "stamp", "diagnose"] {
            match perform(&r, step) {
                Ok(_) => (),
                Err(e) => {
                    telemetry().capture_error(&e);
                    notices.push(format!("{step} ({})", e.code()));
                }
            }
        }
        let notice = if notices.is_empty() {
            "Walkthrough started".into()
        } else {
            format!("Skipped {}. Retry next minute.", notices.join(", "))
        };
        return panel(r, &notice);
    }
    if !matches!(
        action.as_str(),
        "similar" | "report" | "review" | "cancel" | "stamp" | "diagnose"
    ) {
        return Err(Error::invalid_request("Unknown action"));
    }
    let outcome = perform(&r, &action);
    let text = match outcome {
        Ok(value) => value,
        Err(e) => {
            telemetry().capture_error(&e);
            if e.http_status() == 429 {
                "This action is busy. Try again next minute.".into()
            } else {
                format!("{} unavailable ({})", action, e.code())
            }
        }
    };
    panel(r, &text)
}
fn perform(r: &Request, action: &str) -> Result<String> {
    allow(r, action).and_then(|_| match action {
        "similar" => station::similar(),
        "report" => reports::request(),
        "review" => reports::review(),
        "cancel" => reports::cancel(),
        "stamp" => links::stamp(),
        _ => {
            let error = "missing"
                .parse::<f64>()
                .err()
                .ok_or_else(|| Error::internal("Expected missing magnitude"))?;
            let captured = telemetry().capture_error(&error);
            let text = format!(
                "Invalid magnitude caught · {}",
                captured.as_deref().unwrap_or("capture unavailable")
            );
            status("diagnostic", &text)?;
            Ok(text)
        }
    })
}
fn panel(r: Request, notice: &str) -> Result<Response> {
    let start = Instant::now();
    let session = auth().session()?;
    let signed = session.user.is_some();
    let flag = match auth().feature("radar-details") {
        Ok(f) => {
            if f.enabled {
                "enabled"
            } else {
                "disabled"
            }
        }
        Err(e) => {
            telemetry().capture_error(&e);
            "unavailable"
        }
    };
    let mut private = String::new();
    let mut import = if signed {
        "No active private import"
    } else {
        "Private · sign-in required"
    }
    .to_string();
    if signed {
        let id = user(&r)?;
        let watch = telemetry().span("radar.private", || {
            db_main().collection::<Status>("radar_watches").get(&id)
        })?;
        if let Some(d) = watch.filter(|d| d.data.until > now()) {
            let places = telemetry().span("radar.watch_search", || {
                db_main()
                    .collection::<crate::model::Event>("events")
                    .search_with(
                        &terrascale_app::clients::SearchRequest::new(&d.data.text).limit(1),
                    )
            })?;
            private = format!(
                "{} · {} earthquakes",
                escape_html(&d.data.text),
                places.total.unwrap_or(places.items.len() as u64)
            );
        }
        if let Some(d) = telemetry()
            .span("radar.import", || {
                db_main()
                    .collection::<Status>("radar_status")
                    .get(&format!("upload-{id}"))
            })?
            .filter(|d| d.data.until > now())
        {
            import = d.data.text;
        }
    }
    let keys = [
        "match",
        "bulk",
        "cursor",
        "edit",
        "queue",
        "consumer",
        "job",
        "cancel",
        "files",
        "crypto",
        "download",
        "cleanup",
        "feed",
        "cron",
        "apps",
        "diagnostic",
        "cache",
        "transaction",
        "stop",
    ];
    let docs = telemetry().span("radar.panel", || {
        db_main()
            .collection::<Status>("radar_status")
            .get_many(&keys)
    })?;
    let found = docs
        .into_iter()
        .flatten()
        .filter(|d| d.data.until > now())
        .map(|d| (d.id, d.data))
        .collect::<BTreeMap<_, _>>();
    let get = |id: &str| {
        found.get(id).map_or_else(
            || "No run recorded".to_string(),
            |d| {
                if d.at == 0 {
                    return d.text.clone();
                }
                let ago = match now().saturating_sub(d.at) {
                    0..=59 => "just now".into(),
                    t @ 60..=3599 => format!("{} min ago", t / 60),
                    t @ 3600..=86399 => format!("{} h ago", t / 3600),
                    t => format!("{} d ago", t / 86400),
                };
                format!("{} · {ago}", d.text)
            },
        )
    };
    let download = match found.get("download") {
        Some(d) => format!(
            "<a href='{}'>Download CSV</a> · <a href='{}'>Signed XML</a>",
            reports::link(d, "csv")?,
            reports::link(d, "xml")?
        ),
        None => String::new(),
    };
    let strongest = station::strongest_event()?;
    let week = format!("M{} · {}", strongest.mag, escape_html(&strongest.place));
    let extra = if flag == "enabled" {
        format!(" · {:.2}°, {:.2}°", strongest.lat, strongest.lon)
    } else {
        String::new()
    };
    let link = if signed {
        sign_out_url("/radar/lab")
    } else {
        sign_in_url("/radar/lab")
    };
    let label = if signed { "Sign out" } else { "Sign in" };
    let desc = links::describe()?;
    let tools = format!(
        "{} menu · {} permission · {}",
        desc.menu.len(),
        desc.permissions.len(),
        desc.tools.first().map_or("", |t| t.name.as_str())
    );
    let visits = r
        .cookie("radar_views")
        .and_then(|v| v.parse::<u16>().ok())
        .unwrap_or_default()
        .saturating_add(1);
    let cookie = Cookie::new("radar_views", visits.to_string())
        .path("/radar")
        .http_only(true)
        .same_site("Lax")
        .secure(true)
        .max_age(900);
    let logged = log().info("Opened earthquake bulletin")?;
    telemetry().event("radar.bulletin", None);
    telemetry().count("radar.bulletin_views", 1., None);
    let mut rows = String::new();
    let mut count = 0;
    let mut row = |name: &str, why: &str, result: String| {
        let complete = !result.contains("No run recorded");
        if complete {
            count += 1;
        }
        let _ = write!(
            rows,
            "<tr data-complete='{complete}'><th>{name}</th><td>{why}</td><td>{}</td></tr>",
            escape_html(&result)
        );
    };
    row(
        "HTTP routes",
        "Bulletin request",
        format!("{} {}", r.method, r.path),
    );
    row(
        "Cookies and forms",
        "Private visits in this browser",
        format!("{visits} view{}", if visits == 1 { "" } else { "s" }),
    );
    row(
        "HTML and assets",
        "Map outline",
        format!("{:.1} KB", include_bytes!("land.svg").len() as f64 / 1000.),
    );
    row(
        "Read",
        "Latest service results",
        format!("{} records", found.len()),
    );
    row(
        "Filter and cursor",
        "Page through the strongest quakes",
        get("cursor"),
    );
    row("Write", "Shortlist and expire records", get("bulk"));
    row(
        "Optimistic concurrency",
        "Select a match against its version",
        get("edit"),
    );
    row("Bulk", "Build and clear the shortlist", get("bulk"));
    row(
        "Transactions",
        "Commit the daily summaries",
        get("transaction"),
    );
    row(
        "Analytics and search",
        "Nearest epicentre and magnitude",
        get("match"),
    );
    row(
        "Tenancy",
        "Catalogue scope",
        session.tenant.map_or_else(
            || "Shared catalogue".to_string(),
            |_| "Tenant catalogue".into(),
        ),
    );
    row(
        "Auth",
        "Private watch and coordinate flag",
        format!("{label} available · coordinates {flag}"),
    );
    row(
        "Account links",
        "Return here after authentication",
        label.to_string(),
    );
    row("Files", "Public report and byte range", get("files"));
    row("Uploads", "One private place in a text file", import);
    row("Queue", "Review report publication", get("queue"));
    row("Queue consumer", "Dispatch the export job", get("consumer"));
    row(
        "Jobs",
        "Generate a file and cancel a delayed copy",
        format!("{} · {}", get("job"), get("cancel")),
    );
    row(
        "Cron",
        "Clean up and refresh the catalogue",
        format!("{} · {}", get("cleanup"), get("cron")),
    );
    row("Secrets and fetch", "USGS feed", get("feed"));
    row(
        "AI streaming",
        "Public Wikimedia edits, no paid model",
        "No run recorded".into(),
    );
    row("Crypto", "Check and sign report digests", get("crypto"));
    row(
        "Live and Datastar",
        "Receive new bulletins",
        "No run recorded".into(),
    );
    row(
        "Rooms and sockets",
        "Ask the room for the weekly peak",
        "No run recorded".into(),
    );
    row("Page cache", "Purge cached map after refresh", get("cache"));
    row(
        "App calls and discovery",
        "Mark this epicentre on Wall",
        get("apps"),
    );
    row(
        "Menu, permissions and tools",
        "Expose the weekly peak",
        tools,
    );
    row(
        "Payments",
        "Optional tip",
        "off, no payment account connected".into(),
    );
    row(
        "Log and telemetry",
        "Bulletin log, view count and diagnostics",
        format!("Log accepted: {} · {}", logged.accepted, get("diagnostic")),
    );
    row(
        "Instances",
        "Warm instance and request count",
        format!(
            "{} · {}",
            station::instance(),
            if found.contains_key("stop") {
                get("stop")
            } else {
                "No stops recorded".into()
            }
        ),
    );
    row(
        "Custom trace spans",
        "Bulletin read and render",
        format!(
            "{} ms",
            crate::duration(start.elapsed().as_secs_f64() * 1000.)
        ),
    );
    let asset = r
        .shared_asset("datastar", "datastar.js")
        .unwrap_or_else(|| "/radar/datastar.js".into());
    let html = include_str!("lab.html")
        .replace("DATASTAR_URL", &escape_html(&asset))
        .replace("COUNT", &count.to_string())
        .replace("POINT_X", &format!("{:.1}", (strongest.lon + 180.) * 3.))
        .replace("POINT_Y", &format!("{:.1}", (90. - strongest.lat) * 3.))
        .replace("ROWS", &rows)
        .replace("REPORT", &download)
        .replace("PEAK", &format!("{week}{extra}"))
        .replace("LOGIN", &format!("<a href='{link}'>{label}</a>"))
        .replace(
            "PRIVATE",
            if signed {
                include_str!("watch.html")
            } else {
                ""
            },
        )
        .replace("SAVED", &private)
        .replace("NOTICE", &escape_html(notice));
    Ok(Response::html(200, html)
        .cookie(cookie)
        .header("Cache-Control", "private, no-store"))
}
