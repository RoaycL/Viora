//! The five places most likely to be quietly wrong in production: each
//! case here is a past or plausible incident, not coverage padding.
mod common;

use common::{identity, serve};
use serde_json::json;
use viora_engine::fnos::FnosClient;
use viora_engine::index::{group_titles, same_title, ServerItem};
use viora_engine::models::{ItemKind, MediaItem, ServerKind};
use viora_engine::store::account_scope;

fn title(id: &str, name: &str, kind: ItemKind, year: Option<i32>, tmdb: Option<&str>) -> MediaItem {
    MediaItem {
        id: id.into(),
        name: name.into(),
        original_title: None,
        kind,
        year,
        genres: vec![],
        overview: None,
        tmdb_id: tmdb.map(Into::into),
        imdb_id: None,
        tvdb_id: None,
        added_ms: None,
        runtime_ms: None,
        community_rating: None,
        official_rating: None,
        primary_image_tag: None,
        backdrop_image_tag: None,
        user_data: None,
        series_id: None,
        series_name: None,
        season_id: None,
        season_number: None,
        episode_number: None,
        child_count: None,
        premiere_ms: None,
        logo_image_tag: None,
    }
}

/// Case 1: Titles made only of symbols ("???", "!!!") all normalize to "" and
/// would be merged into one card, hiding every copy but the first.
#[test]
fn symbol_only_titles_are_never_the_same_title() {
    let a = title("1", "???", ItemKind::Movie, Some(2020), None);
    let b = title("2", "！！！", ItemKind::Movie, Some(2020), None);
    assert!(!same_title(a.clone(), b.clone()));
    let groups = group_titles(vec![
        ServerItem {
            server_id: "s".into(),
            item: a,
        },
        ServerItem {
            server_id: "t".into(),
            item: b,
        },
    ]);
    assert_eq!(groups.len(), 2);
}

/// Case 2: Matching edges: a remake two years apart, a film and a series with
/// one name, and ids that disagree must stay apart; a release-year slip
/// across servers (±1) and simplified/traditional names must merge.
#[test]
fn same_title_edges() {
    let m = |name: &str, year, tmdb| title("x", name, ItemKind::Movie, year, tmdb);
    assert!(same_title(
        m("沙丘", Some(2021), None),
        m("沙丘", Some(2022), None)
    ));
    assert!(!same_title(
        m("沙丘", Some(2021), None),
        m("沙丘", Some(2023), None)
    ));
    assert!(same_title(
        m("時光代理人", None, None),
        m("时光代理人", Some(2021), None)
    ));
    assert!(!same_title(
        m("Dune", Some(2021), Some("438631")),
        m("Dune", Some(2021), Some("841"))
    ));
    // Ids win over names: a localized title still matches.
    assert!(same_title(
        m("Dune", Some(2021), Some("438631")),
        m("沙丘", Some(2021), Some("438631"))
    ));
    let series = title("y", "沙丘", ItemKind::Series, Some(2021), None);
    assert!(!same_title(m("沙丘", Some(2021), None), series));
}

/// Case 3: The account scope keys local history and the index. If it differs
/// from the stable app's by one byte, every imported play time is orphaned.
/// Expected values: sha256 of Dart's jsonEncode output.
#[test]
fn account_scope_escaping_matches_dart() {
    assert_eq!(
        account_scope("s\"1".into(), ServerKind::Emby, "a\\b\tc".into(), None),
        "d01a3ef7f503ec8e24ccf0b4dbe5119b6eb8b8aefc41886ea7bf42a23fe2dd7d"
    );
    assert_eq!(
        account_scope(
            "s".into(),
            ServerKind::Jellyfin,
            "🎬 名".into(),
            Some(String::new())
        ),
        "4fc51ac5540e32cb8a849935460204147625eeaf88399f8895ae234d2ffec0e9"
    );
    assert_eq!(
        account_scope("s".into(), ServerKind::Plex, String::new(), None),
        "d3ecade9ce2f20a648c035dd911e3f33e65fc38e211c3d28347024f92a99f44e"
    );
}

/// Case 4: Progress units: Emby ticks (100 ns), Plex ms, fnOS seconds. Off by
/// a unit means resuming 10 000× too far, or at the start.
#[test]
fn progress_units_round_down_and_never_wrap() {
    let t = viora_core::report_times(123_456).unwrap();
    assert_eq!(
        (t.emby_jellyfin_ticks, t.plex_ms.as_str(), t.fnos_seconds),
        (1_234_560_000, "123456", 123)
    );
    let t = viora_core::report_times(999).unwrap();
    assert_eq!(
        (t.emby_jellyfin_ticks, t.plex_ms.as_str(), t.fnos_seconds),
        (9_990_000, "999", 0)
    );
    assert!(
        viora_core::report_times(u64::MAX).is_err(),
        "ticks would overflow"
    );
}

/// Case 5: fnOS sends flags as 1, "1" or true depending on the endpoint. Reading
/// only the number 1 showed watched episodes as half-watched in Continue
/// Watching.
#[tokio::test]
async fn fnos_watched_flag_in_any_form_hides_it_from_resume() {
    let (base, _) = serve(Box::new(|seen| {
        let path = seen.target.split('?').next().unwrap();
        let data = match path {
            "/v/api/v1/play/list" => json!([
                {"guid": "a", "type": "Movie", "title": "A", "ts": 60, "watched": 1},
                {"guid": "b", "type": "Movie", "title": "B", "ts": 60, "watched": "1"},
                {"guid": "c", "type": "Movie", "title": "C", "ts": 60, "watched": true},
                {"guid": "d", "type": "Movie", "title": "D", "ts": 60, "watched": 0},
                {"guid": "e", "type": "Movie", "title": "E", "ts": "60"}
            ]),
            _ => json!([]),
        };
        (200, json!({"code": 0, "data": data}).to_string())
    }));
    let client = FnosClient::new(&base, "me", identity())
        .unwrap()
        .with_session("g", "tok");
    let ids: Vec<String> = client
        .resume(10)
        .await
        .unwrap()
        .into_iter()
        .map(|i| i.id)
        .collect();
    assert_eq!(ids, ["d", "e"]);
}
