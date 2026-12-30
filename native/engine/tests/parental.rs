//! Kids mode applied by the engine to server lists and the local index.
//! Own test binary: kids mode is process-wide.
mod common;

use common::{identity, serve};
use serde_json::json;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::ServerKind;
use viora_engine::parental::{set_parental, ParentalConfig};
use viora_engine::store::Store;

fn emby_item(id: &str, kind: &str, rating: Option<&str>) -> serde_json::Value {
    let mut v = json!({"Id": id, "Name": format!("T{id}"), "Type": kind, "SeriesId": "s1"});
    if let Some(r) = rating {
        v["OfficialRating"] = json!(r);
    }
    v
}

#[tokio::test]
async fn kids_mode_filters_lists_episodes_and_index_but_not_the_sync() {
    let (base, _) = serve(Box::new(|s| {
        let path = s.target.split('?').next().unwrap();
        if common::query(&s.target, "Ids").is_some() {
            return (
                200,
                json!({"Items": [
                    {"Id":"m1","Type":"Movie","OfficialRating":"PG","MediaSources":[{"Id":"ok"}]},
                    {"Id":"m2","Type":"Movie","OfficialRating":"R","MediaSources":[{"Id":"blocked"}]},
                    {"Id":"e1","Type":"Episode","SeriesId":"s1","MediaSources":[{"Id":"inherited"}]}
                ]}).to_string(),
            );
        }
        if path.ends_with("/Items/Resume") {
            return (
                200,
                json!({"Items": [
                    emby_item("m3", "Movie", Some("R")),
                    emby_item("m1", "Movie", Some("G")),
                ], "TotalRecordCount": 2})
                .to_string(),
            );
        }
        if path.starts_with("/emby/Shows/s1/Episodes") {
            return (
                200,
                json!({"Items": [emby_item("e1", "Episode", None)], "TotalRecordCount": 1})
                    .to_string(),
            );
        }
        (
            200,
            json!({"Items": [
                emby_item("m1", "Movie", Some("PG")),
                emby_item("m2", "Movie", Some("R")),
                emby_item("m3", "Movie", None),
                emby_item("s1", "Series", Some("TV-MA")),
            ], "TotalRecordCount": 4})
            .to_string(),
        )
    }));
    let account = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let all = account.library_items("lib".into()).await.unwrap();
    assert_eq!(all.len(), 4, "off: everything");

    set_parental(ParentalConfig {
        enabled: true,
        max_age: 12,
        pin_hash: String::new(),
        block_unrated: false,
    });
    let kids: Vec<String> = account
        .library_items("lib".into())
        .await
        .unwrap()
        .into_iter()
        .map(|i| i.id)
        .collect();
    assert_eq!(kids, vec!["m1", "m3"]);
    let versions = account
        .versions_of(vec!["m1".into(), "m2".into(), "e1".into()])
        .await
        .unwrap();
    assert_eq!(versions.len(), 1);
    assert_eq!(versions[0].id, "ok");
    // Visible resume wins for m1. A blocked resume must not hide the allowed
    // copy of m3 in Recently Played, or leak the blocked copy into history.
    let history = account.watch_history(10).await.unwrap();
    assert_eq!(
        history
            .iter()
            .map(|i| (i.id.as_str(), i.official_rating.as_deref()))
            .collect::<Vec<_>>(),
        [("m1", Some("G")), ("m3", None)]
    );
    // The unrated episode inherits the series' TV-MA seen in the list above.
    assert!(account
        .episodes("s1".into(), None)
        .await
        .unwrap()
        .is_empty());

    // Token rotation alone must not discard the known rating.
    account
        .restore("u".into(), "new-token".into())
        .await
        .unwrap();
    assert!(account
        .episodes("s1".into(), None)
        .await
        .unwrap()
        .is_empty());

    // Same object and server, different user: s1 has no known rating for them.
    account
        .restore("other".into(), "other-session".into())
        .await
        .unwrap();
    assert_eq!(account.episodes("s1".into(), None).await.unwrap().len(), 1);

    // A large page must filter its own episodes before bounding cross-page
    // memory. Both series precede the cut in different response orders.
    let mut batch = vec![all[3].clone(); 4_001];
    for (n, series) in batch.iter_mut().enumerate() {
        series.id = format!("s{n}");
    }
    let mut episode = all[3].clone();
    episode.kind = viora_engine::models::ItemKind::Episode;
    episode.official_rating = None;
    episode.series_id = Some("s0".into());
    batch.push(episode.clone());
    episode.series_id = Some("s4000".into());
    episode.official_rating = Some(" ".into());
    batch.insert(0, episode.clone());
    assert!(viora_engine::parental::filter("batch", batch).is_empty());
    // The retention boundary must not erase the complete history.
    assert!(!viora_engine::parental::keep("batch", &episode));
    episode.official_rating = Some("G".into());
    assert!(viora_engine::parental::keep("batch", &episode));

    let store = Store::in_memory().unwrap();
    store
        .bind_index_accounts(std::collections::HashMap::from([(
            "srv".into(),
            "acc".into(),
        )]))
        .unwrap();
    viora_engine::index::replace_for_test(&store, "srv", "acc", &all);
    let found = store.search_index("t".into(), 10).unwrap();
    let ids: Vec<&str> = found
        .iter()
        .flat_map(|t| t.copies.iter().map(|c| c.item.id.as_str()))
        .collect();
    assert!(
        ids.contains(&"m1") && !ids.contains(&"m2") && !ids.contains(&"s1"),
        "{ids:?}"
    );

    set_parental(ParentalConfig {
        enabled: false,
        max_age: 12,
        pin_hash: String::new(),
        block_unrated: false,
    });
    assert_eq!(
        store
            .search_index("t".into(), 10)
            .unwrap()
            .iter()
            .map(|t| t.copies.len())
            .sum::<usize>(),
        4
    );
}
