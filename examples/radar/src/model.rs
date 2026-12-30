use serde::{Deserialize, Serialize};

#[derive(Deserialize, Serialize)]
pub struct Event {
    pub time: i64,
    pub year: i64,
    pub month: i64,
    pub mag: f64,
    pub place: String,
    #[serde(default)]
    pub region: String,
    pub lon: f64,
    pub lat: f64,
}

impl Event {
    pub const MAPPED: [&str; 7] = ["time", "year", "month", "mag", "place", "lon", "lat"];
}

#[derive(Deserialize, Serialize)]
pub struct Region(pub String, pub u64, pub f64);

#[derive(Deserialize)]
pub struct Month(pub String, pub serde::de::IgnoredAny, pub u64, pub f64);

#[derive(Deserialize, Serialize)]
pub struct Sums {
    pub year: i64,
    #[serde(default)]
    pub regions: Vec<Region>,
    #[serde(default, skip_serializing)]
    pub bins: Vec<Month>,
}

#[derive(Default, Deserialize)]
#[serde(default)]
pub struct Filters {
    pub from: Option<i64>,
    pub to: Option<i64>,
    pub mag: Option<f64>,
    pub place: String,
}
