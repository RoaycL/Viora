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
