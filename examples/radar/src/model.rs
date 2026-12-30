use serde::{Deserialize, Serialize};

#[derive(Deserialize, Serialize)]
pub struct Event {
    pub time: i64,
    pub year: i64,
    pub month: i64,
    pub mag: f64,
    pub place: String,
    pub region: String,
    pub lon: f64,
    pub lat: f64,
}

#[derive(Deserialize, Serialize)]
pub struct Month(pub String, pub i64, pub u64, pub f64);

#[derive(Deserialize, Serialize)]
pub struct Sums {
    pub year: i64,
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
