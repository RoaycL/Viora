//! WebDAV sync against an in-memory DAV server on loopback: first upload,
//! no-op, merge from a second device, download, encryption and a write that
//! loses a race. No real server.
mod common;

use std::collections::HashSet;
use std::sync::{Arc, Mutex};

use common::{serve_raw, Seen};
use serde_json::{json, Value};
use viora_engine::store::Store;
use viora_engine::webdav::{webdav_sync, SyncAction, SyncHost, SyncMode, WebDavConfig};
use viora_engine::Error;

#[derive(Default)]
struct Dav {
    file: Option<(String, u32)>,
    dirs: HashSet<String>,
    /// Answer the next conditional PUT with 412, as if another device wrote first.
    lose_next_race: bool,
}

fn respond(status: u16, etag: Option<u32>, body: &str) -> Vec<u8> {
    let tag = etag
        .map(|t| format!("ETag: \"v{t}\"\r\n"))
        .unwrap_or_default();
    format!(
        "HTTP/1.1 {status} X\r\n{tag}Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
        body.len()
    )
    .into_bytes()
}

type Log = Arc<Mutex<Vec<Seen>>>;

fn dav_server() -> (String, Arc<Mutex<Dav>>, Log) {
    let dav = Arc::new(Mutex::new(Dav::default()));
    let state = dav.clone();
    let (base, log) = serve_raw(Box::new(move |seen| {
        let mut d = state.lock().unwrap();
        assert_eq!(seen.header("Authorization"), Some("Basic dTpw"));
        match seen.method.as_str() {
            "PROPFIND" => respond(207, None, ""),
            "MKCOL" => {
                d.dirs.insert(seen.target.clone());
                respond(201, None, "")
            }
            "GET" => match &d.file {
                Some((body, v)) => respond(200, Some(*v), body),
                None => respond(404, None, ""),
            },
            "PUT" => {
                if !d.dirs.contains("/dav/Viora/") {
                    return respond(409, None, "");
                }
                let current = d.file.as_ref().map(|(_, v)| format!("\"v{v}\""));
                let lost = match (seen.header("If-Match"), seen.header("If-None-Match")) {
                    (Some(tag), _) => d.lose_next_race || current.as_deref() != Some(tag),
                    (_, Some("*")) => current.is_some(),
                    _ => false,
                };
                if lost {
                    d.lose_next_race = false;
                    return respond(412, None, "");
                }
                let next = d.file.as_ref().map_or(1, |(_, v)| v + 1);
                d.file = Some((seen.body.clone(), next));
                respond(201, None, "")
            }
            _ => respond(405, None, ""),
        }
    }));
    (base, dav, log)
}

/// A device's settings: just a server list, merged by name.
struct Device(Mutex<Value>);

impl Device {
    fn new(servers: &[&str]) -> Arc<Self> {
        Arc::new(Self(Mutex::new(
            json!({"viora": 1, "from": "test", "servers": servers}),
        )))
    }
    fn servers(&self) -> Vec<String> {
        let v = self.0.lock().unwrap();
        let mut names: Vec<String> = v["servers"]
            .as_array()
            .unwrap()
            .iter()
            .map(|s| s.as_str().unwrap().to_owned())
            .collect();
        names.sort();
        names
    }
}

impl SyncHost for Device {
    fn payload(&self) -> String {
        self.0.lock().unwrap().to_string()
    }
    fn apply(&self, remote: String, replace_servers: bool) -> String {
        let remote: Value = serde_json::from_str(&remote).unwrap();
        let mut local = self.0.lock().unwrap();
        let mut names: Vec<Value> = if replace_servers {
            vec![]
        } else {
            local["servers"].as_array().unwrap().clone()
        };
        for s in remote["servers"].as_array().unwrap() {
            if !names.contains(s) {
                names.push(s.clone());
            }
        }
        local["servers"] = Value::Array(names);
        "ok".into()
    }
}

fn config(base: &str, passphrase: &str) -> WebDavConfig {
    WebDavConfig {
        url: format!("{base}/dav"),
        path: "Viora/config.json".into(),
        username: "u".into(),
        password: "p".into(),
        passphrase: passphrase.into(),
    }
}

#[tokio::test]
async fn two_devices_create_merge_and_download() {
    let (base, dav, log) = dav_server();
    let cfg = config(&base, "");
    let (tv, pc) = (Store::in_memory().unwrap(), Store::in_memory().unwrap());
    let (tv_host, pc_host) = (Device::new(&["home"]), Device::new(&["office"]));

    let first = webdav_sync(tv.clone(), cfg.clone(), tv_host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(first.action, SyncAction::Created);
    assert!(log
        .lock()
        .unwrap()
        .iter()
        .any(|s| s.method == "MKCOL" && s.target == "/dav/Viora/"));
    let again = webdav_sync(tv.clone(), cfg.clone(), tv_host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(again.action, SyncAction::Unchanged);

    // The PC has never synced and has its own server: merge, keep both.
    let merged = webdav_sync(pc.clone(), cfg.clone(), pc_host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(
        (merged.action, merged.from.as_deref()),
        (SyncAction::Merged, Some("test"))
    );
    assert_eq!(pc_host.servers(), ["home", "office"]);

    // The TV did not change: it takes the merged file as it is.
    let down = webdav_sync(tv.clone(), cfg.clone(), tv_host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(down.action, SyncAction::Downloaded);
    assert_eq!(tv_host.servers(), ["home", "office"]);

    // A local edit goes up with If-Match on the strong ETag.
    tv_host.0.lock().unwrap()["servers"] = json!(["home", "office", "cabin"]);
    let up = webdav_sync(tv.clone(), cfg.clone(), tv_host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(up.action, SyncAction::Uploaded);
    let put = log
        .lock()
        .unwrap()
        .iter()
        .rev()
        .find(|s| s.method == "PUT")
        .cloned()
        .unwrap();
    assert!(put.header("If-Match").is_some_and(|t| t.starts_with("\"v")));
    let cloud: Value = serde_json::from_str(&dav.lock().unwrap().file.as_ref().unwrap().0).unwrap();
    assert_eq!(cloud["servers"].as_array().unwrap().len(), 3);
    assert!(cloud["rev"].is_string() && cloud["updatedAt"].is_string());
}

#[tokio::test]
async fn a_write_that_loses_the_race_is_merged_again() {
    let (base, dav, log) = dav_server();
    let cfg = config(&base, "");
    let store = Store::in_memory().unwrap();
    let host = Device::new(&["home"]);
    webdav_sync(store.clone(), cfg.clone(), host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    host.0.lock().unwrap()["servers"] = json!(["home", "new"]);
    dav.lock().unwrap().lose_next_race = true;
    let outcome = webdav_sync(store.clone(), cfg.clone(), host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(outcome.action, SyncAction::Uploaded);
    let puts = log
        .lock()
        .unwrap()
        .iter()
        .filter(|s| s.method == "PUT")
        .count();
    assert_eq!(
        puts,
        1 + 1 + 1 + 1,
        "create (409, then after MKCOL), refused, retried"
    );
}

#[tokio::test]
async fn encrypted_file_hides_settings_and_needs_the_passphrase() {
    let (base, dav, _) = dav_server();
    let store = Store::in_memory().unwrap();
    let host = Device::new(&["家里的服务器"]);
    webdav_sync(
        store.clone(),
        config(&base, "口令"),
        host.clone(),
        SyncMode::Upload,
    )
    .await
    .unwrap();
    let body = dav.lock().unwrap().file.clone().unwrap().0;
    assert!(body.contains("AES-256-GCM") && !body.contains("家里的服务器"));

    let other = Store::in_memory().unwrap();
    let reader = Device::new(&[]);
    let wrong = webdav_sync(
        other.clone(),
        config(&base, "错"),
        reader.clone(),
        SyncMode::Download,
    )
    .await;
    assert!(matches!(wrong, Err(Error::AuthRejected(_))), "{wrong:?}");
    let missing = webdav_sync(
        other.clone(),
        config(&base, ""),
        reader.clone(),
        SyncMode::Download,
    )
    .await;
    assert!(
        matches!(missing, Err(Error::InvalidArgument(_))),
        "{missing:?}"
    );
    let ok = webdav_sync(
        other,
        config(&base, "口令"),
        reader.clone(),
        SyncMode::Download,
    )
    .await
    .unwrap();
    assert_eq!(ok.action, SyncAction::Downloaded);
    assert_eq!(reader.servers(), ["家里的服务器"]);
}

#[tokio::test]
async fn download_without_a_cloud_file_says_so() {
    let (base, _, _) = dav_server();
    let result = webdav_sync(
        Store::in_memory().unwrap(),
        config(&base, ""),
        Device::new(&[]),
        SyncMode::Download,
    )
    .await;
    assert!(
        matches!(result, Err(Error::ItemUnavailable(_))),
        "{result:?}"
    );
}

#[tokio::test]
async fn a_local_edit_during_get_is_merged_instead_of_silently_deleted() {
    let store = Store::in_memory().unwrap();
    let host = Device::new(&["home"]);
    let during_get = host.clone();
    let (base, log) = serve_raw(Box::new(move |seen| {
        if seen.method == "GET" {
            during_get.0.lock().unwrap()["servers"] = json!(["home", "local"]);
            respond(
                200,
                Some(2),
                r#"{"viora":1,"rev":"other","servers":["remote"]}"#,
            )
        } else {
            respond(201, None, "")
        }
    }));
    let cfg = config(&base, "");
    webdav_sync(store.clone(), cfg.clone(), host.clone(), SyncMode::Upload)
        .await
        .unwrap();
    let outcome = webdav_sync(store, cfg, host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(outcome.action, SyncAction::Merged);
    assert_eq!(host.servers(), ["home", "local", "remote"]);
    let requests = log.lock().unwrap();
    assert_eq!(requests.last().unwrap().header("If-Match"), Some("\"v2\""));
}

#[tokio::test]
async fn cloud_without_etag_or_revision_must_be_compared_before_upload() {
    let store = Store::in_memory().unwrap();
    let host = Device::new(&["local"]);
    let reads = std::sync::atomic::AtomicUsize::new(0);
    let (base, log) = serve_raw(Box::new(move |seen| {
        if seen.method != "GET" {
            return respond(201, None, "");
        }
        let version = reads.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        let files = if version == 0 {
            json!(["a"])
        } else {
            json!(["a", "b"])
        };
        respond(200, None, &json!({"viora":1,"servers":files}).to_string())
    }));
    webdav_sync(store, config(&base, ""), host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(host.servers(), ["a", "b", "local"]);
    let writes: Vec<_> = log
        .lock()
        .unwrap()
        .iter()
        .filter(|s| s.method == "PUT")
        .cloned()
        .collect();
    assert_eq!(writes.len(), 1);
    assert!(writes[0].body.contains("\"b\""));
}

#[tokio::test]
async fn a_failed_host_apply_cannot_acknowledge_or_upload_the_remote_file() {
    struct Broken;
    impl SyncHost for Broken {
        fn payload(&self) -> String {
            json!({"viora":1,"servers":["local"]}).to_string()
        }
        fn apply(&self, _: String, _: bool) -> String {
            panic!("simulated foreign callback failure")
        }
    }
    let (base, dav, log) = dav_server();
    dav.lock().unwrap().file = Some((
        json!({"viora":1,"servers":["remote"],"rev":"r1"}).to_string(),
        1,
    ));
    let cfg = config(&base, "");
    let store = Store::in_memory().unwrap();
    for mode in [SyncMode::Download, SyncMode::Auto] {
        let err = webdav_sync(store.clone(), cfg.clone(), Arc::new(Broken), mode)
            .await
            .unwrap_err();
        assert!(matches!(err, Error::Storage(_)));
        assert!(err.to_string().contains("stage=apply"));
    }
    assert!(log.lock().unwrap().iter().all(|r| r.method == "GET"));
    let host = Device::new(&["local"]);
    let next = webdav_sync(store, cfg, host.clone(), SyncMode::Auto)
        .await
        .unwrap();
    assert_eq!(next.action, SyncAction::Merged);
    assert_eq!(host.servers(), ["local", "remote"]);
}
