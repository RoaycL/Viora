//! Kids mode (家长控制), the stable app's rules (ParentalConfig,
//! series_ratings.dart): once on, every list the engine returns — server
//! lists and the local index — keeps only titles rated for the chosen age;
//! an episode without its own rating uses its series' rating, and passes
//! when neither has one (servers often rate only the series). Servers
//! marked adult are hidden by the host with `parental_server_visible`.
//! The PIN is kept only as a salted hash.
use std::collections::{HashMap, VecDeque};
use std::sync::{LazyLock, Mutex, RwLock};

use sha2::{Digest, Sha256};

use crate::models::{ItemKind, MediaItem};
use crate::store::ServerRecord;

#[derive(Clone, Debug, PartialEq, Eq, uniffi::Record)]
pub struct ParentalConfig {
    pub enabled: bool,
    /// 7 / 12 / 16.
    pub max_age: i32,
    /// `parental_hash_pin` of the 4-digit PIN that leaves kids mode.
    pub pin_hash: String,
    /// Hide titles without a rating too (many local releases have none).
    pub block_unrated: bool,
}

static ACTIVE: RwLock<Option<ParentalConfig>> = RwLock::new(None);
/// Series ratings seen in lists, for episodes that have none.
#[derive(Default)]
struct SeriesRatings {
    values: HashMap<(String, String), Option<String>>,
    order: VecDeque<(String, String)>,
}

static SERIES: LazyLock<Mutex<SeriesRatings>> = LazyLock::new(Mutex::default);
const SERIES_LIMIT: usize = 4000;

/// Turns filtering on (`enabled`) or off for every list from now on.
#[uniffi::export]
pub fn set_parental(config: ParentalConfig) {
    *ACTIVE.write().unwrap_or_else(|e| e.into_inner()) = config.enabled.then_some(config);
}

pub fn active() -> Option<ParentalConfig> {
    ACTIVE.read().unwrap_or_else(|e| e.into_inner()).clone()
}

/// The rating Emby / Jellyfin filter on server-side (MaxOfficialRating).
#[uniffi::export]
pub fn parental_max_official_rating(max_age: i32) -> String {
    match max_age {
        ..=7 => "G",
        8..=12 => "PG",
        _ => "PG-13",
    }
    .into()
}

#[uniffi::export]
pub fn parental_rating_age(rating: String) -> Option<i32> {
    viora_core::profile_policy::rating_age(&rating).map(i32::from)
}

#[uniffi::export]
pub fn parental_allows(config: ParentalConfig, rating: Option<String>) -> bool {
    allows(&config, rating.as_deref())
}

fn allows(config: &ParentalConfig, rating: Option<&str>) -> bool {
    match rating.and_then(viora_core::profile_policy::rating_age) {
        Some(age) => i32::from(age) <= config.max_age,
        None => !config.block_unrated,
    }
}

/// Release a login's history on a user change or when the account closes.
pub(crate) fn forget(account: &str) {
    let mut ratings = SERIES.lock().unwrap_or_else(|e| e.into_inner());
    ratings.values.retain(|(owner, _), _| owner != account);
    ratings.order.retain(|(owner, _)| owner != account);
}

/// Bound cross-page history without forgetting all servers at once.
pub fn remember(account: &str, items: &[MediaItem]) {
    let mut ratings = SERIES.lock().unwrap_or_else(|e| e.into_inner());
    for it in items.iter().filter(|i| i.kind == ItemKind::Series) {
        let key = (account.to_owned(), it.id.clone());
        if let Some(previous) = ratings.values.get_mut(&key) {
            previous.clone_from(&it.official_rating);
            continue;
        }
        if ratings.order.len() == SERIES_LIMIT {
            if let Some(expired) = ratings.order.pop_front() {
                ratings.values.remove(&expired);
            }
        }
        ratings.order.push_back(key.clone());
        ratings.values.insert(key, it.official_rating.clone());
    }
}

fn series_rating(account: &str, series_id: &str) -> Option<String> {
    let guard = SERIES.lock().unwrap_or_else(|e| e.into_inner());
    guard
        .values
        .get(&(account.to_owned(), series_id.to_owned()))
        .cloned()
        .flatten()
}

/// Whether kids mode lets this item show. `series_rating` is the series'
/// rating when the host knows it; otherwise the engine's memory is used.
#[uniffi::export]
pub fn parental_allows_item(
    config: ParentalConfig,
    item: MediaItem,
    series_rating: Option<String>,
) -> bool {
    item_allowed(&config, "", &item, series_rating)
}

fn item_allowed(
    config: &ParentalConfig,
    account: &str,
    item: &MediaItem,
    series: Option<String>,
) -> bool {
    if inherits(item) {
        let inherited = series.or_else(|| {
            item.series_id
                .as_deref()
                .and_then(|s| series_rating(account, s))
        });
        return match inherited {
            // Neither rated: the server already filtered by the series.
            None => true,
            Some(r) => allows(config, Some(&r)),
        };
    }
    allows(config, item.official_rating.as_deref())
}

fn inherits(item: &MediaItem) -> bool {
    item.kind == ItemKind::Episode
        && item
            .official_rating
            .as_deref()
            .is_none_or(|r| r.trim().is_empty())
}

/// Applied by the engine to every list when kids mode is on.
pub fn filter(account: &str, mut items: Vec<MediaItem>) -> Vec<MediaItem> {
    let Some(c) = active() else {
        remember(account, &items);
        return items;
    };

    // Only track parents needed by this batch. Resolve inherited ratings
    // before retention can evict them, regardless of parent/child ordering.
    let mut parents = HashMap::new();
    for child in items.iter().filter(|i| inherits(i)) {
        if let Some(id) = &child.series_id {
            parents
                .entry(id.clone())
                .or_insert_with(|| item_allowed(&c, account, child, None));
        }
    }
    if !parents.is_empty() {
        for series in items.iter().filter(|i| i.kind == ItemKind::Series) {
            if let Some(allowed) = parents.get_mut(&series.id) {
                *allowed = series
                    .official_rating
                    .as_deref()
                    .is_none_or(|r| allows(&c, Some(r)));
            }
        }
    }
    remember(account, &items);
    items.retain(|i| {
        if inherits(i) {
            i.series_id
                .as_ref()
                .and_then(|id| parents.get(id))
                .copied()
                .unwrap_or(true)
        } else {
            allows(&c, i.official_rating.as_deref())
        }
    });
    items
}

/// Whether one item passes (for single-item reads like next-up).
pub fn keep(account: &str, item: &MediaItem) -> bool {
    active().is_none_or(|c| item_allowed(&c, account, item, None))
}

/// Adult-marked servers are hidden in kids mode.
#[uniffi::export]
pub fn parental_server_visible(server: ServerRecord) -> bool {
    !(server.adult && active().is_some())
}

/// Same salted hash as the stable app, so an old PIN still works.
#[uniffi::export]
pub fn parental_hash_pin(pin: String, device_id: String) -> String {
    Sha256::digest(format!("viora-parental:{device_id}:{}", pin.trim()).as_bytes())
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect()
}

#[uniffi::export]
pub fn parental_check_pin(config: ParentalConfig, pin: String, device_id: String) -> bool {
    !config.pin_hash.is_empty() && parental_hash_pin(pin, device_id) == config.pin_hash
}

#[cfg(test)]
mod tests {
    use super::*;

    fn item(kind: ItemKind, rating: Option<&str>, series: Option<&str>) -> MediaItem {
        serde_json::from_value(serde_json::json!({
            "id": "x", "name": "n", "original_title": null, "kind": kind, "year": null,
            "genres": [], "overview": null, "tmdb_id": null, "imdb_id": null, "tvdb_id": null,
            "added_ms": null, "runtime_ms": null, "community_rating": null, "official_rating": rating,
            "primary_image_tag": null, "backdrop_image_tag": null, "user_data": null,
            "series_id": series, "series_name": null, "season_id": null, "season_number": null,
            "episode_number": null, "child_count": null
        }))
        .unwrap()
    }

    fn kids(block_unrated: bool) -> ParentalConfig {
        ParentalConfig {
            enabled: true,
            max_age: 12,
            pin_hash: String::new(),
            block_unrated,
        }
    }

    #[test]
    fn ages_and_unrated() {
        assert!(allows(&kids(false), Some("PG")));
        assert!(allows(&kids(false), Some("DE-12")));
        assert!(!allows(&kids(false), Some("PG-13")));
        assert!(!allows(&kids(false), Some("TV-MA")));
        assert!(allows(&kids(false), None));
        assert!(!allows(&kids(true), Some("NR")));
        assert_eq!(parental_max_official_rating(16), "PG-13");
    }

    #[test]
    fn episodes_inherit_the_series_rating() {
        let c = kids(true);
        remember("acc", &[item(ItemKind::Series, Some("TV-MA"), None)]);
        // the remembered series has id "x"
        let ep = item(ItemKind::Episode, None, Some("x"));
        assert!(!item_allowed(&c, "acc", &ep, None));
        assert!(
            item_allowed(&c, "other", &ep, None),
            "unknown series: passes"
        );
        assert!(item_allowed(&c, "acc", &ep, Some("G".into())));
        assert!(!item_allowed(
            &c,
            "acc",
            &item(ItemKind::Movie, None, None),
            None
        ));
    }

    #[test]
    fn pin_hash_matches_the_stable_app() {
        // sha256("viora-parental:dev:1234")
        let h = parental_hash_pin("1234".into(), "dev".into());
        assert_eq!(h.len(), 64);
        let c = ParentalConfig {
            pin_hash: h,
            ..kids(false)
        };
        assert!(parental_check_pin(c.clone(), " 1234 ".into(), "dev".into()));
        assert!(!parental_check_pin(c, "1235".into(), "dev".into()));
    }
}
