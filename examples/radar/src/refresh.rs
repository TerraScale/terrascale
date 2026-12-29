use serde_json::{json, Value};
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
    let result = db_main().collection::<Value>("events").aggregate(json!({
        "where":{"op":"Eq","field":"year","value":year},
        "groupBy":["month","region","mag"],"metrics":[{"function":"Count","as":"n"}]
    }))?;
    let rows = result["rows"]
        .as_array()
        .ok_or_else(|| Error::internal("Invalid monthly counts"))?;
    let mut operations = Vec::new();
    for step in 45..=90 {
        let mut bins = std::collections::BTreeMap::<(&str, u64), (u64, f64)>::new();
        for row in rows {
            let mag = row["mag"].as_f64().unwrap_or_default();
            if mag < step as f64 / 10. {
                continue;
            }
            let key = (
                row["region"].as_str().unwrap_or_default(),
                row["month"].as_u64().unwrap_or_default(),
            );
            let entry = bins.entry(key).or_default();
            entry.0 += row["n"].as_u64().unwrap_or_default();
            entry.1 = entry.1.max(mag);
        }
        let values = bins
            .into_iter()
            .map(|((region, month), (n, peak))| (region, month, n, peak))
            .collect::<Vec<_>>();
        operations.push(TransactionOp::upsert(
            "sums",
            format!("y{year}m{step}"),
            &json!({"year":year,"bins":values}),
        )?);
    }
    db_main().transaction(operations, false)?;
    Ok(())
}

pub fn refresh(_: CronEvent) -> Result<()> {
    let response =
        http().get("https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/4.5_week.geojson")?;
    if response.status != 200 {
        return Err(Error::internal("USGS feed unavailable"));
    }
    let feed: Value = response.json()?;
    let mut ops = Vec::new();
    let mut years = std::collections::BTreeSet::new();
    for feature in feed["features"]
        .as_array()
        .ok_or_else(|| Error::internal("Missing features"))?
    {
        let p = &feature["properties"];
        let c = &feature["geometry"]["coordinates"];
        let (Some(id), Some(ts), Some(mag), Some(x), Some(y), Some(place)) = (
            feature["id"].as_str(),
            p["time"].as_i64(),
            p["mag"].as_f64(),
            c[0].as_f64(),
            c[1].as_f64(),
            p["place"].as_str(),
        ) else {
            continue;
        };
        if p["type"] != "earthquake" || mag < 4.5 || !(1609459200000..4102444800000).contains(&ts) {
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
        ops.push(TransactionOp::upsert("events",id,&json!({"year":year,"month":month,"mag":mag,"lon":x,"lat":y,"place":place.chars().take(60).collect::<String>(),"region":format!("{hemisphere} {sector}")}))?);
    }
    for batch in ops.chunks(100) {
        db_main().transaction(batch.to_vec(), false)?;
    }
    for year in years {
        summarize(year)?;
    }
    realtime().purge_cache(&["radar"], &[])?;
    Ok(())
}
