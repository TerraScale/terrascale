use crate::station::{digest, hex, now, status, strongest_event, Status};
use serde::{Deserialize, Serialize};
use terrascale_app::{
    clients::{ByteRange, HashAlg, JobSchedule, PutOptions, SignAlg, XmlSignAlg},
    crypto, db_main, files, jobs, queues, realtime, telemetry, Error, JobEvent, QueueEvent,
    Request, Response, Result,
};

#[derive(Serialize, Deserialize, Clone)]
pub struct Report {
    id: String,
    until: u64,
}

pub fn request() -> Result<String> {
    let report = Report {
        id: hex(&crypto().random(12)?),
        until: now() + 840,
    };
    let sent = queues("radar_exports").send(&report)?;
    status(
        "queue",
        format!(
            "Queued report {}",
            sent.id.chars().take(8).collect::<String>()
        ),
    )?;
    Ok("Report queued. Refresh for the download.".into())
}

pub fn consume(event: QueueEvent<Report>) -> Result<()> {
    let report = event.payload;
    if report.until <= now() {
        return Ok(());
    }
    let job = jobs().schedule(
        "on_job",
        &report,
        JobSchedule::Immediate,
        Some(&report.id),
        Some(3),
    )?;
    let record = jobs().get::<Report>(&job.id)?;
    status(
        "consumer",
        format!("Attempt {} · job {}", event.attempt, record.state),
    )?;
    Ok(())
}

pub fn generate(event: JobEvent<Report>) -> Result<()> {
    let report = event.payload;
    if report.until <= now() {
        return Ok(());
    }
    let peak = strongest_event()?;
    let csv = format!(
        "year,month,magnitude,latitude,longitude\r\n{},{},{},{},{}\r\n",
        peak.year, peak.month, peak.mag, peak.lat, peak.lon
    );
    let data = csv.as_bytes();
    let hash = hex(&crypto().hash(HashAlg::Sha256, data)?);
    let name = format!("{}-{}", report.id, &hash[..12]);
    let signature = crypto().sign("RADAR_CERT", SignAlg::RsaPkcs1Sha256, data)?;
    if !crypto().verify("RADAR_CERT", SignAlg::RsaPkcs1Sha256, data, &signature)? {
        return Err(Error::internal("Report signature mismatch"));
    }
    let certificate = crypto().certificate("RADAR_CERT")?;
    let xml = format!("<report><digest Id=\"digest\">{hash}</digest></report>");
    let signed = crypto().sign_xml(
        "RADAR_CERT",
        "digest",
        XmlSignAlg::RsaSha256,
        xml.as_bytes(),
    )?;
    let bucket = files("radar");
    let prefix = format!("reports/{}/{name}", report.until);
    bucket.put(
        &format!("{prefix}.csv"),
        data,
        &PutOptions::new().content_type("text/csv"),
    )?;
    bucket.put(
        &format!("{prefix}.xml"),
        &signed.xml,
        &PutOptions::new().content_type("application/xml"),
    )?;
    let index = bucket.list(Some(&prefix), Some(3), None)?;
    let key = format!("{prefix}.csv");
    let size = bucket
        .head(&key)?
        .ok_or_else(|| Error::not_found("Report missing"))?
        .size_bytes;
    let (_, header) = bucket.get(&key, Some(ByteRange::new(0, 4)))?;
    if header != b"year" {
        return Err(Error::internal("Invalid report header"));
    }
    let link = Status {
        at: now(),
        text: prefix,
        until: report.until,
    };
    telemetry().span("radar.download", || {
        db_main()
            .collection::<Status>("radar_status")
            .upsert("download", &link)
    })?;
    status(
        "crypto",
        format!(
            "Verified · {:.2} KB XML · certificate expires {}",
            signed.xml.len() as f64 / 1000.,
            certificate.not_after.split('T').next().unwrap_or_default()
        ),
    )?;
    status(
        "files",
        format!(
            "{} files · {:.3} KB CSV · header verified",
            index.items.len(),
            size as f64 / 1000.
        ),
    )?;
    status(
        "job",
        format!("CSV and XML generated on attempt {}", event.attempt),
    )?;
    queues("radar_review").send(&report)?;
    realtime().publish("radar", "ready", Some(&size), &[])?;
    Ok(())
}

pub fn review() -> Result<String> {
    let q = queues("radar_review");
    let mut results: Vec<String> = Vec::new();
    for m in q.receive::<Report>(Some(4), Some(30.))? {
        let lease = q.extend(&m.id, &m.lease, 60.)?;
        let result = if m.payload.until <= now() {
            let dead = q.dead_letter(&m.id, &lease.lease, Some("Publication window closed"))?;
            if dead.dead_lettered {
                "Expired report moved to dead letters".into()
            } else {
                "Expired report pending".into()
            }
        } else if m.attempt <= 1 {
            let retry = q.retry(
                &m.id,
                &lease.lease,
                Some(0.),
                Some("Second review required"),
            )?;
            if retry.retried {
                "First review complete · awaiting approval".into()
            } else {
                "Retry declined".into()
            }
        } else {
            let ack = q.ack(&m.id, &lease.lease)?;
            if ack.acked {
                "Approved".into()
            } else {
                "Approval declined".into()
            }
        };
        results.push(result);
    }
    let text = if results.is_empty() {
        "No report awaiting review".into()
    } else {
        format!("Lease extended · {}", results.join(", "))
    };
    status("queue", &text)?;
    Ok(text)
}

pub fn cancel() -> Result<String> {
    let payload = Report {
        id: hex(&crypto().random(12)?),
        until: now() + 840,
    };
    let job = jobs().schedule(
        "on_job",
        &payload,
        JobSchedule::DelaySeconds(300.),
        None,
        Some(1),
    )?;
    jobs().cancel(&job.id)?;
    let state = jobs().get::<Report>(&job.id)?.state;
    let text = format!("Delayed copy · {state}");
    status("cancel", &text)?;
    Ok(text)
}

pub fn link(doc: &Status, extension: &str) -> Result<String> {
    let key = format!("{}.{}", doc.text, extension);
    Ok(format!("/radar/download/{key}?signature={}", digest(&key)?))
}
pub fn download(r: Request) -> Result<Response> {
    let key = r.param("key").unwrap_or_default();
    let expiry = key
        .split('/')
        .nth(1)
        .and_then(|t| t.parse::<u64>().ok())
        .unwrap_or_default();
    let supplied = r.query_param("signature").unwrap_or_default();
    let expected = digest(key)?;
    if !key.starts_with("reports/")
        || expiry <= now()
        || supplied.len() != expected.len()
        || supplied
            .bytes()
            .zip(expected.bytes())
            .fold(0u8, |sum, (a, b)| sum | (a ^ b))
            != 0
    {
        return Err(Error::forbidden("Expired or invalid report link"));
    }
    let bucket = files("radar");
    let meta = bucket
        .head(key)?
        .ok_or_else(|| Error::not_found("Report missing"))?;
    let mut response = Response::new(200)
        .header("Content-Disposition", "attachment")
        .header("Cache-Control", "no-store")
        .header("Accept-Ranges", "bytes")
        .header("Content-Type", meta.content_type);
    if r.method == "HEAD" {
        return Ok(response.header("Content-Length", meta.size_bytes.to_string()));
    }
    let range = if let Some(raw) = r.header("range") {
        let (a, b) = raw
            .strip_prefix("bytes=")
            .and_then(|p| p.split_once('-'))
            .ok_or_else(|| Error::http(416, "Invalid range"))?;
        let start = a
            .parse::<u64>()
            .map_err(|_| Error::http(416, "Invalid offset"))?;
        let end = if b.is_empty() {
            meta.size_bytes - 1
        } else {
            b.parse::<u64>()
                .map_err(|_| Error::http(416, "Invalid range"))?
                .min(meta.size_bytes - 1)
        };
        if start > end {
            return Err(Error::http(416, "Invalid range"));
        }
        response.status = 206;
        response.set_header(
            "Content-Range",
            format!("bytes {start}-{end}/{}", meta.size_bytes),
        );
        Some(ByteRange::new(start, end - start + 1))
    } else {
        None
    };
    let (_, bytes) = bucket.get(key, range)?;
    Ok(response.body(bytes))
}

pub fn expire() -> Result<usize> {
    let bucket = files("radar");
    let mut removed = 0;
    let mut cursor = None;
    loop {
        let page = bucket.list(Some("reports/"), Some(100), cursor.as_deref())?;
        for file in page.items {
            if file
                .key
                .split('/')
                .nth(1)
                .and_then(|t| t.parse::<u64>().ok())
                .is_some_and(|t| t <= now())
                && bucket.delete(&file.key)?
            {
                removed += 1
            }
        }
        cursor = page.next_cursor;
        if cursor.is_none() {
            break;
        }
    }
    Ok(removed)
}
