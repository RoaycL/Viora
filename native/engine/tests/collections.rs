//! 收藏 and 最近看过 lists: complete favorites or an error, and the
//! recently-played queries per provider.
mod common;

use common::{identity, query, serve};
use serde_json::json;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::ServerKind;

fn item(id: &str) -> serde_json::Value {
    json!({"Id": id, "Name": id, "Type": "Movie"})
}

async fn emby(base: String) -> std::sync::Arc<ServerAccount> {
    let a = ServerAccount::new(ServerKind::Emby, base, "me".into(), identity()).unwrap();
    a.restore("u".into(), "tok".into()).await.unwrap();
    a
}

#[tokio::test]
async fn emby_favorites_read_every_page() {
    let (base, seen) = serve(Box::new(|s| {
        let start: usize = query(&s.target, "StartIndex").unwrap().parse().unwrap();
        let rows: Vec<_> = ["a", "b", "c"]
            .iter()
            .skip(start)
            .take(2)
            .map(|i| item(i))
            .collect();
        (
            200,
            json!({"Items": rows, "TotalRecordCount": 3}).to_string(),
        )
    }));
    let ids: Vec<String> = emby(base)
        .await
        .favorites()
        .await
        .unwrap()
        .into_iter()
        .map(|i| i.id)
        .collect();
    assert_eq!(ids, vec!["a", "b", "c"]);
    let seen = seen.lock().unwrap();
    assert_eq!(
        query(&seen[0].target, "Filters").as_deref(),
        Some("IsFavorite")
    );
}

#[tokio::test]
async fn emby_favorites_cut_short_are_an_error() {
    let (base, _) = serve(Box::new(|s| {
        let start: usize = query(&s.target, "StartIndex").unwrap().parse().unwrap();
        // The second page repeats the first: the server ignored StartIndex.
        let _ = start;
        (
            200,
            json!({"Items": [item("a"), item("b")], "TotalRecordCount": 3}).to_string(),
        )
    }));
    assert!(emby(base).await.favorites().await.is_err());
}

#[tokio::test]
async fn emby_recently_played_asks_for_played_by_date() {
    let (base, seen) = serve(Box::new(|_| {
        (
            200,
            json!({"Items": [item("m")], "TotalRecordCount": 1}).to_string(),
        )
    }));
    let list = emby(base).await.recently_played(60).await.unwrap();
    assert_eq!(list.len(), 1);
    let seen = seen.lock().unwrap();
    assert_eq!(
        query(&seen[0].target, "SortBy").as_deref(),
        Some("DatePlayed")
    );
    assert_eq!(
        query(&seen[0].target, "IncludeItemTypes").as_deref(),
        Some("Movie,Episode")
    );
}

#[tokio::test]
async fn plex_recently_played_merges_sections_by_last_view() {
    let (base, _) = serve(Box::new(|s| {
        let path = s.target.split('?').next().unwrap();
        let c = |v: serde_json::Value| (200, json!({ "MediaContainer": v }).to_string());
        match path {
            "/library/sections" => c(json!({"Directory": [
                {"key": "1", "type": "movie", "title": "M"}, {"key": "2", "type": "show", "title": "S"}]})),
            "/library/sections/1/all" => c(json!({"totalSize": 1, "Metadata": [
                {"ratingKey": "10", "type": "movie", "title": "Old", "lastViewedAt": 100}]})),
            "/library/sections/2/all" => c(json!({"totalSize": 1, "Metadata": [
                {"ratingKey": "20", "type": "episode", "title": "New", "lastViewedAt": 200,
                 "grandparentRatingKey": "5", "grandparentTitle": "Show", "parentIndex": 1, "index": 2}]})),
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Plex, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let ids: Vec<String> = account
        .recently_played(10)
        .await
        .unwrap()
        .into_iter()
        .map(|i| i.id)
        .collect();
    assert_eq!(ids, vec!["20", "10"]);
    assert!(account.favorites().await.unwrap().is_empty());
}

#[tokio::test]
async fn emby_search_asks_the_server_for_films_and_series() {
    let (base, seen) = serve(Box::new(|_| {
        (
            200,
            json!({"Items": [item("m")], "TotalRecordCount": 1}).to_string(),
        )
    }));
    let account = emby(base).await;
    assert_eq!(account.search(" 流浪 ".into(), 20).await.unwrap().len(), 1);
    assert!(account.search("  ".into(), 20).await.unwrap().is_empty());
    let seen = seen.lock().unwrap();
    assert_eq!(seen.len(), 1);
    assert_eq!(query(&seen[0].target, "Limit").as_deref(), Some("20"));
    assert_eq!(
        query(&seen[0].target, "IncludeItemTypes").as_deref(),
        Some("Movie,Series")
    );
    assert!(query(&seen[0].target, "SearchTerm").is_some());
}

#[tokio::test]
async fn plex_search_reads_every_section_by_title() {
    let (base, seen) = serve(Box::new(|s| {
        let c = |v: serde_json::Value| (200, json!({ "MediaContainer": v }).to_string());
        match s.target.split('?').next().unwrap() {
            "/library/sections" => c(json!({"Directory": [
                {"key": "1", "type": "movie", "title": "M"}, {"key": "2", "type": "show", "title": "S"}]})),
            "/library/sections/1/all" => c(json!({"Metadata": [
                {"ratingKey": "10", "type": "movie", "title": "Film"}]})),
            "/library/sections/2/all" => c(json!({"Metadata": [
                {"ratingKey": "20", "type": "show", "title": "Show"}]})),
            _ => (404, "{}".into()),
        }
    }));
    let account = ServerAccount::new(ServerKind::Plex, base, "me".into(), identity()).unwrap();
    account.restore("u".into(), "tok".into()).await.unwrap();
    let found = account.search("o".into(), 20).await.unwrap();
    assert_eq!(
        found.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(),
        ["10", "20"]
    );
    let seen = seen.lock().unwrap();
    assert_eq!(query(&seen[1].target, "title").as_deref(), Some("o"));
    assert_eq!(query(&seen[2].target, "type").as_deref(), Some("2"));
}

#[tokio::test]
async fn favorites_cannot_accept_more_items_than_the_reported_total() {
    let (base, _) = serve(Box::new(|_| {
        (
            200,
            json!({
                "Items": [item("a"), item("b")], "TotalRecordCount": 1
            })
            .to_string(),
        )
    }));
    assert!(matches!(
        emby(base).await.favorites().await,
        Err(viora_engine::Error::InvalidResponse(_))
    ));
}

#[tokio::test]
async fn favorites_without_a_total_still_follow_short_pages_to_empty() {
    let (base, requests) = serve(Box::new(|s| {
        let rows = match query(&s.target, "StartIndex").as_deref() {
            Some("0") => vec![item("a")],
            Some("1") => vec![item("b")],
            _ => vec![],
        };
        (200, json!({"Items": rows}).to_string())
    }));
    let items = emby(base).await.favorites().await.unwrap();
    assert_eq!(
        items.iter().map(|i| i.id.as_str()).collect::<Vec<_>>(),
        ["a", "b"]
    );
    assert_eq!(requests.lock().unwrap().len(), 3);
}
