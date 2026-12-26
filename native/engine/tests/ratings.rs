//! External ratings against a synthetic loopback OMDb / MDBList / Trakt:
//! cache, quota back-off, stale copies, Trakt id mapping, and that a key
//! never reaches the log.
mod common;

use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};

use common::{identity, query, serve};
use serde_json::json;
use viora_engine::log::{set_logger, EngineLogger, Level};
use viora_engine::ratings::{
    RatingKind, RatingProviderConfig, RatingProviderId, RatingQuery, RatingsConfig, RatingsResolver,
};
use viora_engine::store::Store;

const KEY: &str = "secret-key-77";

struct Collect(Mutex<Vec<String>>);
impl EngineLogger for Collect {
    fn log(&self, _level: Level, message: String) {
        self.0.lock().unwrap().push(message);
    }
}

fn config(base: &str, ids: &[RatingProviderId]) -> RatingsConfig {
    RatingsConfig {
        providers: ids
            .iter()
            .map(|id| RatingProviderConfig {
                id: *id,
                enabled: true,
                base_url: format!("{base}/{id:?}"),
                api_key: KEY.into(),
            })
            .collect(),
        proxy_base: String::new(),
    }
}

fn q(kind: RatingKind) -> RatingQuery {
    RatingQuery {
        kind,
        imdb_id: None,
        tmdb_id: None,
        series_imdb_id: None,
        series_tmdb_id: None,
        season: None,
        episode: None,
    }
}

#[tokio::test]
async fn omdb_is_cached_and_quota_backs_off_with_the_old_copy() {
    let logs = Arc::new(Collect(Mutex::new(Vec::new())));
    set_logger(logs.clone());
    let calls = Arc::new(AtomicUsize::new(0));
    let c = calls.clone();
    let (base, seen) = serve(Box::new(move |s| {
        let n = c.fetch_add(1, Ordering::SeqCst);
        let id = query(&s.target, "i").unwrap();
        if n == 0 {
            (200, json!({"Response": "True", "Type": "movie", "imdbID": id, "imdbRating": "7.0", "imdbVotes": "9"}).to_string())
        } else {
            (429, "{}".into())
        }
    }));
    let store = Store::in_memory().unwrap();
    let r = RatingsResolver::new(
        store.clone(),
        identity(),
        config(&base, &[RatingProviderId::Omdb]),
    )
    .unwrap();
    let mut movie = q(RatingKind::Movie);
    movie.imdb_id = Some("tt1".into());
    let first = r.resolve(RatingProviderId::Omdb, movie.clone()).await;
    assert_eq!(first.data.ratings[0].short, "7.0");
    // Cached: no second request.
    let again = r.resolve(RatingProviderId::Omdb, movie.clone()).await;
    assert!(again.error.is_none() && !again.stale);
    assert_eq!(calls.load(Ordering::SeqCst), 1);
    // Another title hits the quota; the provider then backs off without asking.
    let mut other = movie.clone();
    other.imdb_id = Some("tt2".into());
    let limited = r.resolve(RatingProviderId::Omdb, other.clone()).await;
    assert!(limited.error.unwrap().contains("额度"));
    let skipped = r.resolve(RatingProviderId::Omdb, other).await;
    assert!(skipped.error.is_some());
    assert_eq!(calls.load(Ordering::SeqCst), 2);
    assert_eq!(
        query(&seen.lock().unwrap()[0].target, "apikey").as_deref(),
        Some(KEY)
    );
    assert!(!logs.0.lock().unwrap().iter().any(|l| l.contains(KEY)));
}

#[tokio::test]
async fn missing_ids_are_unsupported_not_errors() {
    let r = RatingsResolver::new(
        Store::in_memory().unwrap(),
        identity(),
        config(
            "http://127.0.0.1:1",
            &[RatingProviderId::Omdb, RatingProviderId::Mdblist],
        ),
    )
    .unwrap();
    let mut ep = q(RatingKind::Episode);
    ep.series_tmdb_id = Some(5);
    ep.season = Some(1);
    ep.episode = Some(2);
    let res = r.resolve(RatingProviderId::Mdblist, ep).await;
    assert!(res.unsupported);
    let res = r
        .resolve(RatingProviderId::Trakt, q(RatingKind::Movie))
        .await;
    assert!(
        !res.unsupported && res.error.is_none(),
        "disabled provider is silent"
    );
}

#[tokio::test]
async fn trakt_maps_tmdb_once_and_reads_episode_ratings() {
    let (base, seen) = serve(Box::new(|s| {
        let path = s.target.split('?').next().unwrap().to_owned();
        match path.as_str() {
            "/Trakt/search/tmdb/42" => (
                200,
                json!([{"type": "show", "show": {"ids": {"tmdb": 42, "trakt": 7}}}]).to_string(),
            ),
            "/Trakt/shows/7/seasons/1/episodes/3/ratings"
            | "/Trakt/shows/7/seasons/1/episodes/4/ratings" => {
                (200, json!({"rating": 8.25, "votes": 40}).to_string())
            }
            _ => (404, "{}".into()),
        }
    }));
    let r = RatingsResolver::new(
        Store::in_memory().unwrap(),
        identity(),
        config(&base, &[RatingProviderId::Trakt]),
    )
    .unwrap();
    for n in [3, 4] {
        let mut ep = q(RatingKind::Episode);
        ep.series_tmdb_id = Some(42);
        ep.season = Some(1);
        ep.episode = Some(n);
        let res = r.resolve(RatingProviderId::Trakt, ep).await;
        assert_eq!(res.data.ratings[0].entity_id, format!("7/1/{n}"));
    }
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 3, "the mapping is asked once");
    assert_eq!(seen[0].header("trakt-api-key"), Some(KEY));
    assert_eq!(seen[0].header("trakt-api-version"), Some("2"));
}

#[test]
fn plain_http_addresses_are_refused() {
    let mut cfg = config("http://example.com", &[RatingProviderId::Mdblist]);
    assert!(RatingsResolver::new(Store::in_memory().unwrap(), identity(), cfg.clone()).is_err());
    cfg.providers[0].enabled = false;
    assert!(RatingsResolver::new(Store::in_memory().unwrap(), identity(), cfg).is_ok());
}
