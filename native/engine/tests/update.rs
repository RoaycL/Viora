//! Update check and download against a loopback latest.json: newer-only,
//! proxy fallback, redirects followed through the proxy, SHA-256 checked.
mod common;

use common::{identity, serve_raw};
use sha2::{Digest, Sha256};
use viora_engine::update::{
    app_version_parse, update_check, update_download, UpdateConfig, UpdatePlatform,
};

const PACKAGE: &[u8] = b"pretend this is an installer";

fn reply(status: &str, extra: &str, body: &[u8]) -> Vec<u8> {
    let mut out = format!(
        "HTTP/1.1 {status}\r\n{extra}Content-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    )
    .into_bytes();
    out.extend_from_slice(body);
    out
}

#[tokio::test]
async fn direct_failure_falls_back_to_the_proxy_and_the_package_is_verified() {
    let sha: String = Sha256::digest(PACKAGE)
        .iter()
        .map(|b| format!("{b:02x}"))
        .collect();
    // The "real" host is unreachable; everything goes through the proxy at /p/http/<host>/<port>/...
    let origin = "http://127.0.0.1:9".to_owned();
    let sum = sha.clone();
    let (proxy, seen) = serve_raw(Box::new(move |req| {
        let path = req.target.split('?').next().unwrap();
        match path {
            "/p/http/127.0.0.1/9/latest.json" => reply("200 OK", "", serde_json::json!({
                "version": "0.20.0", "notes": "新版本",
                "assets": {"windows": {"url": "dl/setup.exe", "sha256": sum, "size": PACKAGE.len()}}
            }).to_string().as_bytes()),
            "/p/http/127.0.0.1/9/dl/setup.exe" => {
                reply("302 Found", "Location: http://127.0.0.1:9/blob/setup.exe\r\n", b"")
            }
            "/p/http/127.0.0.1/9/blob/setup.exe" => reply("200 OK", "", PACKAGE),
            _ => reply("404 Not Found", "", b""),
        }
    }));
    let config = UpdateConfig {
        github_owner: String::new(),
        github_repo: String::new(),
        manifest_url: format!("{origin}/latest.json"),
        include_prerelease: false,
        proxy_base: format!("{proxy}/p"),
        use_proxy: false,
    };
    let current = app_version_parse("0.19.9".into()).unwrap();
    let info = update_check(
        identity(),
        config.clone(),
        UpdatePlatform::Windows,
        None,
        current,
    )
    .await
    .unwrap()
    .expect("newer");
    assert!(info.via_proxy);
    assert_eq!(info.download_url, format!("{origin}/dl/setup.exe"));
    // Not newer: nothing.
    let same = app_version_parse("0.20.0".into()).unwrap();
    assert!(update_check(
        identity(),
        config.clone(),
        UpdatePlatform::Windows,
        None,
        same
    )
    .await
    .unwrap()
    .is_none());

    let dir = std::env::temp_dir().join(format!("viora-update-{}", std::process::id()));
    let path = update_download(
        identity(),
        info.clone(),
        config.proxy_base.clone(),
        dir.to_string_lossy().into_owned(),
        None,
    )
    .await
    .unwrap();
    assert!(path.ends_with("viora-update-setup.exe"));
    assert_eq!(std::fs::read(&path).unwrap(), PACKAGE);
    assert!(seen
        .lock()
        .unwrap()
        .iter()
        .any(|r| r.target == "/p/http/127.0.0.1/9/blob/setup.exe"));

    let mut tampered = info.clone();
    tampered.sha256 = Some("0".repeat(64));
    let err = update_download(
        identity(),
        tampered,
        config.proxy_base.clone(),
        dir.to_string_lossy().into_owned(),
        None,
    )
    .await
    .unwrap_err();
    assert!(err.to_string().contains("SHA-256"));
    let mut unsigned = info;
    unsigned.sha256 = None;
    assert!(update_download(
        identity(),
        unsigned,
        config.proxy_base,
        dir.to_string_lossy().into_owned(),
        None
    )
    .await
    .is_err());
    let _ = std::fs::remove_dir_all(dir);
}

#[tokio::test]
async fn malformed_feed_is_not_up_to_date_and_missing_flags_never_promote_a_beta() {
    use serde_json::json;
    for (body, malformed) in [
        (json!({"error":"temporary failure"}), true),
        (json!({"version":"1.0.0","assets":{"windows":{}}}), true),
        (
            json!({"version":"1.0.0","assets":{"android":{"url":"a.apk"}}}),
            false,
        ),
        (
            json!({"version":"1.0.0","assets":{"windows":{"url":"file:///setup.exe"}}}),
            true,
        ),
        (
            json!({"version":"1.0.0-beta2","assets":{"windows":{"url":"setup.exe"}}}),
            false,
        ),
    ] {
        let (base, _) = serve_raw(Box::new(move |_| {
            reply("200 OK", "", body.to_string().as_bytes())
        }));
        let config = UpdateConfig {
            github_owner: String::new(),
            github_repo: String::new(),
            manifest_url: format!("{base}/latest.json"),
            include_prerelease: false,
            proxy_base: String::new(),
            use_proxy: false,
        };
        let result = update_check(
            identity(),
            config,
            UpdatePlatform::Windows,
            None,
            app_version_parse("0.18.0".into()).unwrap(),
        )
        .await;
        if malformed {
            assert!(
                matches!(result, Err(viora_engine::Error::InvalidResponse(_))),
                "{result:?}"
            );
        } else {
            assert_eq!(result.unwrap(), None);
        }
    }
}

#[tokio::test]
async fn interrupted_update_preserves_the_last_good_file_and_unrelated_files() {
    let (base, _) = serve_raw(Box::new(|r| {
        if r.target.starts_with("/cut") {
            b"HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\nshort".to_vec()
        } else {
            reply("200 OK", "", PACKAGE)
        }
    }));
    let dir = std::env::temp_dir().join(viora_engine::net::random_hex(2));
    std::fs::create_dir(&dir).unwrap();
    let dest = dir.join("viora-update.apk");
    let other = dir.join("keep");
    std::fs::write(&dest, "old").unwrap();
    std::fs::write(&other, "keep").unwrap();
    let sha = format!("{:x}", Sha256::digest(PACKAGE));
    for request in ["cut.apk", "wrong.apk", "new.apk?download=1"] {
        let info = viora_engine::update::UpdateInfo {
            version: app_version_parse("1.0.0".into()).unwrap(),
            prerelease: false,
            label: String::new(),
            notes: String::new(),
            published_ms: None,
            via_proxy: false,
            download_url: format!("{base}/{request}"),
            size: None,
            sha256: Some(if request == "wrong.apk" {
                "0".repeat(64)
            } else {
                sha.clone()
            }),
        };
        let result = update_download(
            identity(),
            info,
            String::new(),
            dir.to_string_lossy().into_owned(),
            None,
        )
        .await;
        if request.starts_with("new") {
            assert_eq!(std::path::PathBuf::from(result.unwrap()), dest);
            assert_eq!(std::fs::read(&dest).unwrap(), PACKAGE);
        } else {
            assert!(result.is_err());
            assert_eq!(std::fs::read(&dest).unwrap(), b"old");
        }
        assert_eq!(std::fs::read(&other).unwrap(), b"keep");
        assert_eq!(std::fs::read_dir(&dir).unwrap().count(), 2);
    }
    std::fs::remove_dir_all(dir).unwrap();
}
