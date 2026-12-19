use std::cell::Cell;
use std::collections::hash_map::RandomState;
use std::hash::{BuildHasher, Hasher};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Mutex, PoisonError};
use std::time::{SystemTime, UNIX_EPOCH};

const CROCKFORD: &[u8; 32] = b"0123456789ABCDEFGHJKMNPQRSTVWXYZ";

static COUNTER: AtomicU64 = AtomicU64::new(0);
static LAST: Mutex<(u64, [u8; 16])> = Mutex::new((u64::MAX, [0; 16]));

fn seed_u64() -> u64 {
    let mut hasher = RandomState::new().build_hasher();
    hasher.write_u64(COUNTER.fetch_add(1, Ordering::Relaxed));
    hasher.write_u128(SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_nanos()));
    hasher.finish()
}

thread_local! {
    static RNG_STATE: Cell<u64> = Cell::new(seed_u64());
}

pub(crate) fn random_u64() -> u64 {
    RNG_STATE.with(|cell| {
        let mut z = cell.get().wrapping_add(0x9E37_79B9_7F4A_7C15);
        cell.set(z);
        z = (z ^ (z >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
        z = (z ^ (z >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
        z ^ (z >> 31)
    })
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
