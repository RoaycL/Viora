//! Line probing: timing, the session check, proxied lines and the pick.
mod common;

use common::{identity, serve};
use serde_json::json;
use viora_engine::lines::{best_line, probe_lines, LineProbe};
use viora_engine::models::ServerKind;
use viora_engine::store::ServerLine;

fn emby(reads: bool) -> String {
    serve(Box::new(move |s| {
        let path = s.target.split('?').next().unwrap();
        if path.ends_with("/System/Info/Public") {
            return (
                200,
                json!({"Id": "srv", "ServerName": "S", "Version": "4.8.0.0"}).to_string(),
            );
        }
        if reads {
            (200, json!({"Items": [], "TotalRecordCount": 0}).to_string())
        } else {
            (401, "{}".into())
        }
    }))
    .0
}

fn line(id: &str, url: &str, proxied: bool) -> ServerLine {
    ServerLine {
        id: id.into(),
        name: id.into(),
        url: url.into(),
        proxied,
        latency_ms: None,
    }
}

#[tokio::test]
async fn lines_that_cannot_read_with_the_session_count_as_down() {
    let good = emby(true);
    let login_page = emby(false);
    let proxy = emby(true);
    let probe = |user: Option<&str>| LineProbe {
        kind: ServerKind::Emby,
        username: "me".into(),
        lines: vec![
            line("good", &good, false),
            line("login-page", &login_page, false),
            line("dead", "http://127.0.0.1:9", false),
            line("via-proxy", "https://far.example:8443", true),
        ],
        proxy_base: format!("{proxy}/p"),
        user_id: user.map(str::to_owned),
        token: user.map(|_| "tok".to_owned()),
        timeout_ms: 5000,
    };
    let anonymous = probe_lines(probe(None), identity()).await;
    let up: Vec<bool> = anonymous.iter().map(|l| l.latency_ms.is_some()).collect();
    assert_eq!(up, vec![true, true, false, true]);
    let signed_in = probe_lines(probe(Some("u")), identity()).await;
    let up: Vec<bool> = signed_in.iter().map(|l| l.latency_ms.is_some()).collect();
    assert_eq!(up, vec![true, false, false, true]);
}

#[test]
fn pick_is_the_users_line_else_fastest_else_first() {
    let mut record = viora_engine::store::ServerRecord {
        id: "s".into(),
        kind: ServerKind::Emby,
        name: "S".into(),
        lines: vec![],
        active_line_id: None,
        username: "me".into(),
        user_id: None,
        user_agent: None,
        adult: false,
        aggregate: true,
        index_enabled: true,
        note: None,
        last_access_ms: None,
        movie_count: None,
        series_count: None,
    };
    let mut a = line("a", "http://a", false);
    let mut b = line("b", "http://b", false);
    record.lines = vec![a.clone(), b.clone()];
    assert_eq!(best_line(record.clone()).unwrap().id, "a");
    a.latency_ms = Some(90);
    b.latency_ms = Some(30);
    record.lines = vec![a, b];
    assert_eq!(best_line(record.clone()).unwrap().id, "b");
    record.active_line_id = Some("a".into());
    assert_eq!(best_line(record).unwrap().id, "a");
}
