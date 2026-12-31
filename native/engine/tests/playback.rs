//! Real SQLite files and loopback HTTP. Never rely on a normal player teardown.
mod common;

use common::{identity, serve};
use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use viora_engine::ffi::ServerAccount;
use viora_engine::models::{MediaSource, ReportKind::*, ServerKind, UserData};
use viora_engine::net::{now_ms, random_hex};
use viora_engine::playback::{compatible_resume, PlaybackRun, ResumeCopy};
use viora_engine::store::{account_scope, Store};
use viora_engine::Error;

fn scope() -> String {
    account_scope(
        "s".into(),
        ServerKind::Jellyfin,
        "me".into(),
        Some("u".into()),
    )
}

async fn account(url: String) -> Arc<ServerAccount> {
    let a = ServerAccount::new(ServerKind::Jellyfin, url, "me".into(), identity()).unwrap();
    a.restore("u".into(), "secret-token".into()).await.unwrap();
    a
}

fn source() -> MediaSource {
    MediaSource {
        id: "edition".into(),
        item_id: "film".into(),
        container: "mkv".into(),
        runtime_ms: Some(80_000),
        name: None,
        size: None,
        bitrate: None,
        is_remote: false,
        stream_key: Some("/file?token=do-not-persist".into()),
        streams: vec![],
    }
}

fn open(store: &Arc<Store>, a: &Arc<ServerAccount>) -> Arc<PlaybackRun> {
    store
        .clone()
        .open_playback(
            "s".into(),
            scope(),
            Some(a.clone()),
            source(),
            Some("session".into()),
            None,
        )
        .unwrap()
}

#[tokio::test]
async fn only_stop_completes_at_ninety_percent_and_queues_the_full_duration() {
    let store = Store::in_memory().unwrap();
    let a = account("http://127.0.0.1:1".into()).await;
    let resume = || store.resume_position(scope(), "film".into(), None).unwrap();
    let pending = || store.pending_reports().unwrap()[0].position_ms;
    let run = open(&store, &a);
    run.record(Progress, 72_000, false, false).unwrap();
    assert_eq!(resume(), 72_000);
    run.record(Stopped, 71_999, false, false).unwrap();
    assert_eq!((resume(), pending()), (71_999, 71_999));
    open(&store, &a)
        .record(Stopped, 72_000, false, false)
        .unwrap();
    assert_eq!((resume(), pending()), (0, 80_000));
    open(&store, &a)
        .record_stop(90_000, false, Some(100_000))
        .unwrap();
    assert_eq!((resume(), pending()), (0, 100_000));
    let local = || {
        store
            .local_play(
                scope(),
                "film".into(),
                Some(UserData {
                    position_ms: 20_000,
                    favorite: true,
                    ..Default::default()
                }),
            )
            .unwrap()
            .unwrap()
    };
    assert!(local().played && local().favorite);
    store.remove_pending_report(scope(), "film".into()).unwrap();
    assert!(local().played);
    open(&store, &a).record(Stopped, 0, false, false).unwrap();
    assert!(!local().played);
}

#[tokio::test]
async fn leaving_an_ab_loop_at_the_credits_never_synthesizes_completion() {
    let store = Store::in_memory().unwrap();
    let a = account("http://127.0.0.1:1".into()).await;
    let run = open(&store, &a);
    run.record(Progress, 95_000, false, false).unwrap();
    run.record_loop_stop(97_000, Some(100_000)).unwrap();
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 97_000);
    assert_eq!(
        store.resume_position(scope(), "film".into(), None).unwrap(),
        97_000
    );
    let next = open(&store, &a);
    next.record_stop(97_000, false, Some(100_000)).unwrap();
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 100_000);
    assert_eq!(
        store.resume_position(scope(), "film".into(), None).unwrap(),
        0
    );
}

#[tokio::test]
async fn online_completion_marks_downloads_only_for_the_same_account_and_item() {
    let dir = std::env::temp_dir().join(format!("viora-plays-{}", random_hex(2)));
    std::fs::create_dir(&dir).unwrap();
    let path = dir.join("plays.sqlite");
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    let db = rusqlite::Connection::open(path).unwrap();
    let account_id = scope();
    for (owner, item) in [
        (account_id.as_str(), "film"),
        ("other", "film"),
        (account_id.as_str(), "film2"),
    ] {
        db.execute(
            "INSERT INTO downloads(id,server_id,account,item,source,path,state,received,total,position_ms,played,added_ms)
             VALUES(?1,'s',?2,json_object('id',?3),'{}','file','done',1,1,300,0,0)",
            rusqlite::params![format!("{owner}/{item}/edition"), owner,item],
        ).unwrap();
    }
    let a = account("http://127.0.0.1:1".into()).await;
    open(&store, &a)
        .record(Stopped, 72_000, false, false)
        .unwrap();
    let updated: Vec<String> = db
        .prepare("SELECT id FROM downloads WHERE played AND position_ms=0")
        .unwrap()
        .query_map([], |r| r.get(0))
        .unwrap()
        .collect::<Result<_, _>>()
        .unwrap();
    assert_eq!(updated, [format!("{account_id}/film/edition")]);
    drop(db);
    drop(store);
    std::fs::remove_dir_all(dir).unwrap();
}

fn remote() -> (u16, String) {
    (200, r#"{"Id":"film","Name":"Example","Type":"Movie","UserData":{"PlaybackPositionTicks":10000}}"#.into())
}

#[tokio::test]
async fn kill_after_throttled_sample_recovers_the_rewind_and_replays_exactly_once() {
    const CHILD: &str = "VIORA_CHECKPOINT_CHILD";
    if let Ok(path) = std::env::var(CHILD) {
        let store = Store::open(path).unwrap();
        let a = account("http://127.0.0.1:1".into()).await;
        let run = open(&store, &a);
        assert!(run.record(Start, 60_000, false, false).unwrap());
        assert!(!run.record(Progress, 12_345, false, false).unwrap());
        println!("COMMITTED");
        std::io::stdout().flush().unwrap();
        std::thread::sleep(Duration::from_secs(30));
        panic!("parent did not kill the player");
    }
    let dir = std::env::temp_dir().join(format!("viora-kill-{}", random_hex(1)));
    std::fs::create_dir(&dir).unwrap();
    let path = dir.join("store.db");
    let mut child = Command::new(std::env::current_exe().unwrap())
        .args([
            "--exact",
            "kill_after_throttled_sample_recovers_the_rewind_and_replays_exactly_once",
            "--nocapture",
        ])
        .env(CHILD, &path)
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let ready = BufReader::new(child.stdout.take().unwrap())
        .lines()
        .any(|line| line.unwrap().contains("COMMITTED"));
    if ready {
        child.kill().unwrap();
    }
    let status = child.wait().unwrap();
    assert!(
        ready && !status.success(),
        "player did not reach its durable checkpoint"
    );
    let store = Store::open(path.to_string_lossy().into()).unwrap();
    let other = Store::open(path.to_string_lossy().into()).unwrap();
    assert_eq!(
        store.resume_position(scope(), "film".into(), None).unwrap(),
        12_345
    );
    assert_eq!(
        store
            .resume_position("other".into(), "film".into(), None)
            .unwrap(),
        0
    );
    let (base, seen) = serve(Box::new(|r| {
        if r.method == "GET" {
            remote()
        } else {
            (204, String::new())
        }
    }));
    let a = account(base).await;
    let (x, y) = tokio::join!(
        store.replay_playback("s".into(), scope(), a.clone()),
        other.replay_playback("s".into(), scope(), a)
    );
    assert_eq!(x.unwrap() + y.unwrap(), 1);
    assert!(store.pending_reports().unwrap().is_empty());
    assert_eq!(
        store
            .resume_position(scope(), "film".into(), Some(UserData::default()))
            .unwrap(),
        12_345
    );
    let log = seen.lock().unwrap();
    assert_eq!(log.len(), 2);
    assert_eq!(log[1].target, "/Sessions/Playing/Stopped");
    let body: serde_json::Value = serde_json::from_str(&log[1].body).unwrap();
    assert_eq!(body["PositionTicks"], 123_450_000);
    assert_eq!(body["MediaSourceId"], "edition");
    assert_eq!(body["PlaySessionId"], "session");
    drop(other);
    drop(store);
    for file in std::fs::read_dir(&dir).unwrap() {
        let raw = std::fs::read(file.unwrap().path()).unwrap();
        let text = String::from_utf8_lossy(&raw);
        assert!(!text.contains("secret-token") && !text.contains("do-not-persist"));
    }
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn an_old_stop_ack_cannot_remove_a_new_session_even_when_rewound() {
    let (arrived, mut waiting) = tokio::sync::mpsc::channel(1);
    let (resume, blocked) = std::sync::mpsc::channel();
    let blocked = Mutex::new(blocked);
    let (base, _) = serve(Box::new(move |_| {
        arrived.blocking_send(()).unwrap();
        blocked
            .lock()
            .unwrap()
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
        (204, String::new())
    }));
    let store = Store::in_memory().unwrap();
    let a = account(base).await;
    let old = open(&store, &a);
    old.record(Stopped, 42_000, false, false).unwrap();
    let send = tokio::spawn({
        let old = old.clone();
        async move { old.flush().await }
    });
    tokio::time::timeout(Duration::from_secs(5), waiting.recv())
        .await
        .unwrap()
        .unwrap();
    let new = open(&store, &a);
    new.record(Start, 1_000, false, false).unwrap();
    assert!(matches!(
        old.record(Stopped, 79_000, false, false),
        Err(Error::Cancelled(_))
    ));
    resume.send(()).unwrap();
    send.await.unwrap().unwrap();
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 1_000);
    store.remove_pending_report(scope(), "film".into()).unwrap();
    assert_eq!(store.pending_reports().unwrap().len(), 1);
    assert_eq!(
        store.replay_playback("s".into(), scope(), a).await.unwrap(),
        0
    );
}

#[test]
fn timestamp_only_history_orders_remote_copies_without_overriding_their_positions() {
    let store = Store::in_memory().unwrap();
    store.record_played("a".into(), "film".into(), 200).unwrap();
    store.record_played("b".into(), "film".into(), 100).unwrap();
    let copy = |scope: &str, position_ms| ResumeCopy {
        account_scope: scope.into(),
        item_id: "film".into(),
        remote: Some(UserData {
            position_ms,
            ..Default::default()
        }),
        selected: scope == "b",
        runtime_ms: None,
    };
    assert_eq!(
        store
            .resume_across(vec![copy("b", 80_000), copy("a", 5_000)])
            .unwrap(),
        5_000
    );
    // No progress on a new copy is not a newer completion.
    assert_eq!(
        store
            .resume_across(vec![copy("b", 80_000), copy("a", 0)])
            .unwrap(),
        80_000
    );
}

#[test]
fn a_different_cut_cannot_move_or_clear_the_chosen_bookmark() {
    let store = Store::in_memory().unwrap();
    let copy = |selected, runtime_ms, position_ms, last_played_ms| ResumeCopy {
        account_scope: if selected { "a" } else { "b" }.into(),
        item_id: "episode".into(),
        selected,
        runtime_ms: Some(runtime_ms),
        remote: Some(UserData {
            position_ms,
            last_played_ms: Some(last_played_ms),
            played: position_ms == 0,
            ..Default::default()
        }),
    };
    let resume = |duration, position, time| {
        store
            .resume_across(vec![
                copy(false, duration, position, time),
                copy(true, 600_000, 30_000, 10),
            ])
            .unwrap()
    };
    assert_eq!(resume(630_001, 60_000, 11), 30_000);
    assert_eq!(resume(630_001, 0, 11), 30_000);
    assert_eq!(resume(630_000, 600_000, 11), 30_000);
    assert_eq!(resume(630_000, 60_000, 10), 30_000);
    assert_eq!(resume(630_000, 10_000, 11), 10_000);
    assert_eq!(resume(630_000, 0, 11), 0);
}

#[test]
fn switch_limits_survive_missing_metadata_and_extreme_durations() {
    assert!(compatible_resume(45_000, None, Some(60_000)));
    assert!(!compatible_resume(60_000, None, Some(60_000)));
    assert!(!compatible_resume(60_000, Some(60_000), Some(0)));
    assert!(compatible_resume(45_000, Some(7_200_000), Some(7_320_000)));
    assert!(!compatible_resume(45_000, Some(7_320_001), Some(7_200_000)));
    assert!(!compatible_resume(1, Some(i64::MAX), Some(2)));
    assert!(!compatible_resume(i64::MAX, None, None));
    assert!(!compatible_resume(-1, None, None));
}

#[tokio::test]
async fn pending_rewind_uses_the_actual_file_duration_even_for_the_same_server_item() {
    let store = Store::in_memory().unwrap();
    let a = account("http://127.0.0.1:1".into()).await;
    open(&store, &a)
        .record(Stopped, 30_000, false, false)
        .unwrap();
    let choice = |runtime_ms| ResumeCopy {
        account_scope: scope(),
        item_id: "film".into(),
        selected: true,
        runtime_ms: Some(runtime_ms),
        remote: None,
    };
    assert_eq!(store.resume_across(vec![choice(50_000)]).unwrap(), 0);
    assert_eq!(store.resume_across(vec![choice(80_000)]).unwrap(), 30_000);
}

#[tokio::test]
async fn newer_remote_completion_beats_a_pending_stop_and_older_cross_server_progress() {
    let (base, seen) = serve(Box::new(|_| {
        (200,r#"{"Id":"film","Type":"Movie","UserData":{"Played":true,"LastPlayedDate":"2099-01-02T00:00:00Z"}}"#.into())
    }));
    let store = Store::in_memory().unwrap();
    let a = account(base).await;
    open(&store, &a)
        .record(Stopped, 65_000, false, false)
        .unwrap();
    let remote = UserData {
        played: true,
        last_played_ms: Some(now_ms() + 100_000),
        ..Default::default()
    };
    let old = UserData {
        position_ms: 78_000,
        last_played_ms: Some(1000),
        ..Default::default()
    };
    let list = |latest| {
        vec![
            ResumeCopy {
                account_scope: "other".into(),
                item_id: "film".into(),
                remote: Some(old.clone()),
                selected: true,
                runtime_ms: None,
            },
            ResumeCopy {
                account_scope: scope(),
                item_id: "film".into(),
                remote: latest,
                selected: false,
                runtime_ms: None,
            },
        ]
    };
    assert_eq!(store.resume_across(list(None)).unwrap(), 65_000);
    assert_eq!(store.resume_across(list(Some(remote))).unwrap(), 0);
    assert_eq!(
        store.replay_playback("s".into(), scope(), a).await.unwrap(),
        0
    );
    assert!(store.pending_reports().unwrap().is_empty());
    assert_eq!(
        store.resume_position(scope(), "film".into(), None).unwrap(),
        0
    );
    assert_eq!(seen.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn account_switch_invalidates_live_and_replay_delivery_before_io() {
    let (base, seen) = serve(Box::new(|_| (204, String::new())));
    let store = Store::in_memory().unwrap();
    let a = account(base).await;
    let run = open(&store, &a);
    assert!(run.record(Progress, i64::MAX, false, false).is_err());
    assert!(run.record(Progress, 2, false, true).is_err());
    assert!(store.pending_reports().unwrap().is_empty());
    run.record(Stopped, 9_000, false, false).unwrap();
    a.restore("different".into(), "token".into()).await.unwrap();
    assert!(run.flush().await.is_err());
    assert!(store
        .replay_playback("s".into(), scope(), a.clone())
        .await
        .is_err());
    assert!(store
        .clone()
        .open_playback("s".into(), scope(), Some(a), source(), None, None)
        .is_err());
    assert!(seen.lock().unwrap().is_empty());
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 9_000);
}

#[tokio::test]
async fn failures_do_not_suppress_stop_and_end_does_not_resume_at_the_last_frame() {
    let (base, seen) = serve(Box::new(|r| {
        if r.target.ends_with("Stopped") {
            (204, String::new())
        } else {
            (503, "{}".into())
        }
    }));
    let store = Store::in_memory().unwrap();
    let a = account(base).await;
    let run = open(&store, &a);
    run.record(Start, 1, false, false).unwrap();
    assert!(run.record(Start, 1, false, false).is_err());
    for i in 2..102 {
        run.record(Progress, i, i % 2 == 0, false).unwrap();
    }
    run.record(Stopped, 0, false, true).unwrap();
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 80_000);
    assert_eq!(
        store.resume_position(scope(), "film".into(), None).unwrap(),
        0
    );
    let (first, second) = tokio::join!(run.flush(), run.flush());
    first.unwrap();
    second.unwrap();
    assert!(store.pending_reports().unwrap().is_empty());
    let log = seen.lock().unwrap();
    assert_eq!(log.len(), 3);
    assert_eq!(log[0].target, "/Sessions/Playing");
    assert_eq!(log[1].target, "/Sessions/Playing/Progress");
    assert_eq!(log[2].target, "/Sessions/Playing/Stopped");
}

#[tokio::test]
async fn rejected_stop_stays_durable_and_is_retried_on_reconnect() {
    let (base, seen) = serve(Box::new(|_| (503, "{}".into())));
    let store = Store::in_memory().unwrap();
    let run = open(&store, &account(base).await);
    run.record(Stopped, 5_000, false, false).unwrap();
    assert!(run.flush().await.is_err());
    assert_eq!(seen.lock().unwrap().len(), 1);
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 5_000);
    let (base, _) = serve(Box::new(|r| {
        if r.method == "GET" {
            remote()
        } else {
            (204, String::new())
        }
    }));
    let a = account(base).await;
    assert_eq!(
        store
            .replay_playback("s".into(), scope(), a.clone())
            .await
            .unwrap(),
        1
    );
    assert_eq!(
        store.replay_playback("s".into(), scope(), a).await.unwrap(),
        0
    );
}

#[tokio::test]
async fn replay_never_races_the_live_stop_waiting_for_its_host_task() {
    let (base, seen) = serve(Box::new(|_| (204, String::new())));
    let store = Store::in_memory().unwrap();
    let a = account(base).await;
    let run = open(&store, &a);
    assert!(run.record(Stopped, 12_000, false, false).unwrap());
    assert_eq!(
        store.replay_playback("s".into(), scope(), a).await.unwrap(),
        0
    );
    assert!(seen.lock().unwrap().is_empty());
    run.flush().await.unwrap();
    assert_eq!(seen.lock().unwrap().len(), 1);
}

#[tokio::test]
async fn failed_sql_write_rolls_back_the_bookmark_and_leaves_the_run_retryable() {
    let dir = std::env::temp_dir().join(format!("viora-rollback-{}", random_hex(1)));
    std::fs::create_dir(&dir).unwrap();
    let path = dir.join("store.db");
    let (base, seen) = serve(Box::new(|_| (204, String::new())));
    let a = account(base).await;
    {
        let store = Store::open(path.to_string_lossy().into()).unwrap();
        let run = open(&store, &a);
        let connection = rusqlite::Connection::open(&path).unwrap();
        connection
            .execute_batch(
                "CREATE TRIGGER refuse BEFORE INSERT ON pending_reports
            BEGIN SELECT RAISE(ABORT,'write unavailable'); END;",
            )
            .unwrap();
        assert!(matches!(
            run.record(Start, 8_000, false, false),
            Err(Error::Storage(_))
        ));
        assert_eq!(store.last_played(scope(), "film".into()).unwrap(), None);
        assert_eq!(
            store.resume_position(scope(), "film".into(), None).unwrap(),
            0
        );
        assert!(store.pending_reports().unwrap().is_empty());
        run.flush().await.unwrap();
        assert!(seen.lock().unwrap().is_empty());
        connection.execute_batch("DROP TRIGGER refuse").unwrap();
        assert!(run.record(Start, 8_000, false, false).unwrap());
        assert_eq!(store.pending_reports().unwrap()[0].position_ms, 8_000);
    }
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn migration_keeps_v8_pending_stops_and_never_sends_another_accounts_rows() {
    let dir = std::env::temp_dir().join(format!("viora-upgrade-{}", random_hex(1)));
    std::fs::create_dir(&dir).unwrap();
    let path = dir.join("store.db");
    {
        drop(Store::open(path.to_string_lossy().into()).unwrap());
        let connection = rusqlite::Connection::open(&path).unwrap();
        common::older_schema(&connection, 8);
        for account in [scope(), "other".into()] {
            connection
                .execute(
                    "INSERT INTO pending_reports VALUES (?1,'film','s','edition',48000,?2,NULL)",
                    rusqlite::params![account, now_ms()],
                )
                .unwrap();
        }
    }
    {
        let store = Store::open(path.to_string_lossy().into()).unwrap();
        assert_eq!(
            store.resume_position(scope(), "film".into(), None).unwrap(),
            48_000
        );
        let (base, seen) = serve(Box::new(|r| {
            if r.method == "GET" {
                remote()
            } else {
                (204, String::new())
            }
        }));
        assert_eq!(
            store
                .replay_playback("s".into(), scope(), account(base).await)
                .await
                .unwrap(),
            1
        );
        assert_eq!(seen.lock().unwrap().len(), 2);
        let left = store.pending_reports().unwrap();
        assert_eq!(left.len(), 1);
        assert_eq!(left[0].account, "other");
    }
    std::fs::remove_dir_all(dir).unwrap();
}

#[tokio::test]
async fn cancelling_a_stop_in_flight_does_not_make_the_next_flush_report_false_success() {
    let (arrived, mut waiting) = tokio::sync::mpsc::channel(1);
    let (resume, blocked) = std::sync::mpsc::channel();
    let blocked = Mutex::new(Some(blocked));
    let (base, seen) = serve(Box::new(move |_| {
        if let Some(first) = blocked.lock().unwrap().take() {
            arrived.blocking_send(()).unwrap();
            first.recv_timeout(Duration::from_secs(5)).unwrap();
        }
        (204, String::new())
    }));
    let store = Store::in_memory().unwrap();
    let run = open(&store, &account(base).await);
    run.record(Stopped, 9_000, false, false).unwrap();
    let task = tokio::spawn({
        let run = run.clone();
        async move { run.flush().await }
    });
    tokio::time::timeout(Duration::from_secs(5), waiting.recv())
        .await
        .unwrap()
        .unwrap();
    task.abort();
    assert!(task.await.unwrap_err().is_cancelled());
    assert_eq!(store.pending_reports().unwrap()[0].position_ms, 9_000);
    resume.send(()).unwrap();
    run.flush().await.unwrap();
    assert!(store.pending_reports().unwrap().is_empty());
    let requests = seen.lock().unwrap();
    assert_eq!(requests.len(), 2);
    assert_eq!(requests[0].body, requests[1].body);
}
