use std::collections::hash_map::RandomState;
use std::hash::{BuildHasher, Hasher};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

const CROCKFORD: &[u8; 32] = b"0123456789ABCDEFGHJKMNPQRSTVWXYZ";

static COUNTER: AtomicU64 = AtomicU64::new(0);
static LAST: Mutex<(u64, [u8; 16])> = Mutex::new((u64::MAX, [0; 16]));

pub(crate) fn random_u64() -> u64 {
    let mut hasher = RandomState::new().build_hasher();
    hasher.write_u64(COUNTER.fetch_add(1, Ordering::Relaxed));
    hasher.write_u128(SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_nanos()));
    hasher.finish()
}

fn now_millis() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_or(0, |d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX))
}

pub fn ulid() -> String {
    ulid_at(now_millis())
}

pub fn ulid_at(millis: u64) -> String {
    let time = millis.min((1u64 << 48) - 1);
    let mut last = LAST.lock().unwrap_or_else(PoisonError::into_inner);
    if last.0 == time {
        let mut index = 16;
        while index > 0 {
            index -= 1;
            if let Some(digit) = last.1.get_mut(index) {
                if *digit == 31 {
                    *digit = 0;
                } else {
                    *digit += 1;
                    break;
                }
            }
        }
    } else {
        last.0 = time;
        let words = [random_u64(), random_u64()];
        for (index, digit) in last.1.iter_mut().enumerate() {
            let word = words.get(index / 8).copied().unwrap_or(0);
            *digit = ((word >> ((index % 8) * 5)) & 31) as u8;
        }
    }
    let mut out = String::with_capacity(26);
    for shift in (0..10).rev() {
        out.push(char::from(CROCKFORD.get(((time >> (shift * 5)) & 31) as usize).copied().unwrap_or(b'0')));
    }
    for digit in last.1 {
        out.push(char::from(CROCKFORD.get(usize::from(digit & 31)).copied().unwrap_or(b'0')));
    }
    out
}

pub(crate) fn civil_from_days(days: i64) -> (i64, u32, u32) {
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = yoe + era * 400 + i64::from(month <= 2);
    (year, u32::try_from(month).unwrap_or(1), u32::try_from(day).unwrap_or(1))
}

pub fn format_iso_millis(millis: u64) -> String {
    let total = i64::try_from(millis).unwrap_or(i64::MAX);
    let days = total.div_euclid(86_400_000);
    let rest = total.rem_euclid(86_400_000);
    let (year, month, day) = civil_from_days(days);
    let hours = rest / 3_600_000;
    let minutes = rest / 60_000 % 60;
    let seconds = rest / 1000 % 60;
    let ms = rest % 1000;
    format!("{year:04}-{month:02}-{day:02}T{hours:02}:{minutes:02}:{seconds:02}.{ms:03}Z")
}

pub fn iso_now() -> String {
    format_iso_millis(now_millis())
}
