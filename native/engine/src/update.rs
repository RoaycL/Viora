//! In-app update check and download, the stable app's rules
//! (lib/features/update): GitHub Releases (or a self-hosted latest.json),
//! betas only when asked, the package for this platform and CPU, falling
//! back to the reverse proxy when GitHub can't be reached directly (every
//! redirect hop through it too), and a package is only handed over when its
//! SHA-256 matches. Installing stays with the host (it differs per OS).
use std::io::Write;
use std::sync::Arc;
use std::time::{Duration, Instant};

use serde_json::Value;
use sha2::{Digest, Sha256};
use url::Url;

use crate::log::{self, Level};
use crate::tmdb::proxify;
use crate::{ClientIdentity, Error};

const BETA_TAG_PREFIX: &str = "beta-";
const ANDROID_ABIS: [&str; 3] = ["arm64-v8a", "armeabi-v7a", "x86_64"];

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum UpdatePlatform {
    Android,
    Windows,
}

impl UpdatePlatform {
    fn key(self) -> &'static str {
        match self {
            Self::Android => "android",
            Self::Windows => "windows",
        }
    }
}

/// `1.2.3`, `v1.2.3`, `1.2.3+45`, `1.2.3-beta2`, `1.2.3-beta.2+45`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Record)]
pub struct AppVersion {
    pub major: u32,
    pub minor: u32,
    pub patch: u32,
    pub build: u32,
    /// None = a release.
    pub beta: Option<u32>,
}

impl AppVersion {
    /// Whole-string match: unknown suffixes (-rc1, -alpha1) are refused so
    /// they are never taken for a release.
    pub fn parse(raw: &str) -> Option<Self> {
        let s = raw.trim();
        let s = s.strip_prefix('v').unwrap_or(s);
        let num = |t: &str| -> Option<(u32, usize)> {
            let n = t.bytes().take_while(u8::is_ascii_digit).count();
            if n == 0 {
                return None;
            }
            Some((t[..n].parse().ok()?, n))
        };
        let (major, a) = num(s)?;
        let rest = s[a..].strip_prefix('.')?;
        let (minor, b) = num(rest)?;
        let rest = rest[b..].strip_prefix('.')?;
        let (patch, c) = num(rest)?;
        let mut rest = &rest[c..];
        let mut beta = None;
        if let Some(r) = rest.strip_prefix("-beta") {
            let r = r.strip_prefix('.').unwrap_or(r);
            let (n, d) = num(r)?;
            beta = Some(n);
            rest = &r[d..];
        }
        let mut build = 0;
        if let Some(first) = rest.chars().next() {
            if !matches!(first, '-' | '+' | '.') {
                return None;
            }
            let (n, d) = num(&rest[1..])?;
            if d != rest.len() - 1 {
                return None;
            }
            build = n;
        }
        Some(Self {
            major,
            minor,
            patch,
            build,
            beta,
        })
    }

    fn ordering(&self, other: &Self) -> std::cmp::Ordering {
        use std::cmp::Ordering::*;
        (self.major, self.minor, self.patch)
            .cmp(&(other.major, other.minor, other.patch))
            .then_with(|| match (self.beta, other.beta) {
                (None, Some(_)) => Greater,
                (Some(_), None) => Less,
                (a, b) => a.cmp(&b),
            })
            .then(self.build.cmp(&other.build))
    }
}

#[uniffi::export]
pub fn app_version_parse(raw: String) -> Option<AppVersion> {
    AppVersion::parse(&raw)
}

/// -1, 0 or 1. A beta is older than its release; beta1 < beta2.
#[uniffi::export]
pub fn app_version_compare(a: AppVersion, b: AppVersion) -> i32 {
    a.ordering(&b) as i32
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct UpdateInfo {
    pub version: AppVersion,
    /// For display: v0.1.1 / 0.17.6-beta1（测试版）.
    pub label: String,
    pub prerelease: bool,
    pub notes: String,
    pub download_url: String,
    pub size: Option<i64>,
    /// Lower-case hex; a package without one is never installed.
    pub sha256: Option<String>,
    pub published_ms: Option<i64>,
    /// The check only reached the server through the proxy: download that way too.
    pub via_proxy: bool,
}

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct UpdateConfig {
    pub github_owner: String,
    pub github_repo: String,
    /// A latest.json address instead of GitHub; blank = GitHub.
    pub manifest_url: String,
    pub include_prerelease: bool,
    /// Reverse proxy; blank = none.
    pub proxy_base: String,
    /// Go through the proxy from the start.
    pub use_proxy: bool,
}

#[uniffi::export(with_foreign)]
pub trait UpdateProgress: Send + Sync {
    fn progress(&self, received: i64, total: Option<i64>);
}

/// `beta-v1.2.3-beta2` (or old `beta-v1.2.3`) and GitHub pre-releases are betas.
pub fn parse_release_tag(tag: &str, prerelease: bool) -> Option<(AppVersion, bool)> {
    let beta_tag = tag.starts_with(BETA_TAG_PREFIX);
    let v = AppVersion::parse(if beta_tag {
        &tag[BETA_TAG_PREFIX.len()..]
    } else {
        tag
    })?;
    Some((v, beta_tag || v.beta.is_some() || prerelease))
}

fn matches_platform(name: &str, platform: UpdatePlatform) -> bool {
    let n = name.to_lowercase();
    match platform {
        UpdatePlatform::Android => n.ends_with(".apk"),
        UpdatePlatform::Windows => n.ends_with(".exe") && n.contains("setup"),
    }
}

/// This device's package: Android prefers its own ABI's split package,
/// else the universal one, never another ABI's split.
pub fn pick_asset(names: &[String], platform: UpdatePlatform, abi: Option<&str>) -> Option<usize> {
    let mut fallback = None;
    for (i, raw) in names.iter().enumerate() {
        let n = raw.to_lowercase();
        if !matches_platform(&n, platform) {
            continue;
        }
        if platform != UpdatePlatform::Android {
            return Some(i);
        }
        if abi.is_some_and(|a| n.ends_with(&format!("-{a}.apk"))) {
            return Some(i);
        }
        if !ANDROID_ABIS
            .iter()
            .any(|a| n.ends_with(&format!("-{a}.apk")))
            && fallback.is_none()
        {
            fallback = Some(i);
        }
    }
    fallback
}

fn valid_sha(v: &str) -> bool {
    v.len() == 64
        && v.bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn date_ms(v: &Value) -> Option<i64> {
    v.as_str().and_then(crate::time::parse_iso_ms)
}

pub fn best_github_release(
    releases: &Value,
    platform: UpdatePlatform,
    abi: Option<&str>,
    include_prerelease: bool,
) -> Option<UpdateInfo> {
    let mut best: Option<UpdateInfo> = None;
    for r in releases.as_array()? {
        if r["draft"].as_bool() == Some(true) {
            continue;
        }
        let tag = r["tag_name"].as_str().unwrap_or_default();
        let Some((version, beta)) = parse_release_tag(tag, r["prerelease"].as_bool() == Some(true))
        else {
            continue;
        };
        if beta && !include_prerelease {
            continue;
        }
        if best
            .as_ref()
            .is_some_and(|b| version.ordering(&b.version).is_le())
        {
            continue;
        }
        let Some(assets) = r["assets"].as_array() else {
            continue;
        };
        let names: Vec<String> = assets
            .iter()
            .map(|a| a["name"].as_str().unwrap_or_default().to_owned())
            .collect();
        let Some(i) = pick_asset(&names, platform, abi) else {
            continue;
        };
        let asset = &assets[i];
        let Some(url) = asset["browser_download_url"].as_str() else {
            continue;
        };
        let shown = tag.strip_prefix(BETA_TAG_PREFIX).unwrap_or(tag);
        best = Some(UpdateInfo {
            version,
            label: if beta {
                format!("{shown}（测试版）")
            } else {
                tag.to_owned()
            },
            prerelease: beta,
            notes: r["body"].as_str().unwrap_or_default().trim().to_owned(),
            download_url: url.to_owned(),
            size: asset["size"].as_i64(),
            sha256: asset["digest"]
                .as_str()
                .and_then(|d| d.strip_prefix("sha256:"))
                .map(str::to_lowercase),
            published_ms: date_ms(&r["published_at"]),
            via_proxy: false,
        });
    }
    best
}

pub fn manifest_release(
    manifest: &Value,
    base: &Url,
    platform: UpdatePlatform,
    abi: Option<&str>,
    include_prerelease: bool,
) -> Option<UpdateInfo> {
    checked_manifest(manifest, base, platform, abi, include_prerelease)
        .ok()
        .flatten()
}

// A valid feed may target a different OS or release channel.
fn checked_manifest(
    manifest: &Value,
    base: &Url,
    platform: UpdatePlatform,
    abi: Option<&str>,
    include_prerelease: bool,
) -> Result<Option<UpdateInfo>, Error> {
    let raw = manifest["version"].as_str().unwrap_or_default();
    let version = AppVersion::parse(raw)
        .ok_or_else(|| Error::InvalidResponse("latest.json 版本号无效".into()))?;
    let assets = manifest["assets"]
        .as_object()
        .ok_or_else(|| Error::InvalidResponse("latest.json 缺少 assets 对象".into()))?;
    let beta = version.beta.is_some() || manifest["prerelease"].as_bool() == Some(true);
    if beta && !include_prerelease {
        return Ok(None);
    }
    let split = abi
        .filter(|_| platform == UpdatePlatform::Android)
        .map(|a| format!("android-{a}"));
    let Some(asset) = split
        .and_then(|k| assets.get(&k))
        .or_else(|| assets.get(platform.key()))
    else {
        return Ok(None);
    };
    let url = asset["url"]
        .as_str()
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .and_then(|s| base.join(s).ok())
        .filter(|url| matches!(url.scheme(), "http" | "https") && url.has_host())
        .ok_or_else(|| {
            Error::InvalidResponse(format!("latest.json 的 {} 安装包地址无效", platform.key()))
        })?;
    Ok(Some(UpdateInfo {
        version,
        label: format!("v{raw}{}", if beta { "（测试版）" } else { "" }),
        prerelease: beta,
        notes: manifest["notes"]
            .as_str()
            .unwrap_or_default()
            .trim()
            .to_owned(),
        download_url: url.into(),
        size: asset["size"].as_i64(),
        sha256: asset["sha256"].as_str().map(str::to_lowercase),
        published_ms: date_ms(&manifest["published_at"]),
        via_proxy: false,
    }))
}

fn client(identity: &ClientIdentity, timeout: Duration) -> Result<reqwest::Client, Error> {
    reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(10))
        .timeout(timeout)
        .user_agent(identity.user_agent.clone())
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))
}

/// GET following redirects by hand, each hop through the proxy when asked
/// (GitHub's package download jumps to another host).
async fn get_following(
    http: &reqwest::Client,
    url: &str,
    proxy: Option<&str>,
    accept: Option<&str>,
) -> Result<reqwest::Response, Error> {
    let mut next = Url::parse(url).map_err(|e| Error::InvalidAddress(format!("{e}")))?;
    for hop in 0..6 {
        let target = match proxy {
            Some(p) => proxify(&next, p),
            None => next.to_string(),
        };
        let mut req = http.get(&target);
        if let Some(a) = accept {
            req = req.header("Accept", a);
        }
        let response = req
            .send()
            .await
            .map_err(|e| Error::from(e.without_url()).context(&format!("update GET hop={hop}")))?;
        let status = response.status();
        log::emit(
            Level::Debug,
            &format!(
                "operation=update stage=http hop={hop} status={}",
                status.as_u16()
            ),
        );
        if status.is_redirection() {
            let location = response
                .headers()
                .get("location")
                .and_then(|l| l.to_str().ok())
                .ok_or_else(|| Error::InvalidResponse("redirect without Location".into()))?;
            next = next
                .join(location)
                .map_err(|e| Error::InvalidResponse(format!("bad redirect: {e}")))?;
            continue;
        }
        return Ok(response);
    }
    Err(Error::InvalidResponse("跳转次数过多".into()))
}

async fn fetch_latest(
    http: &reqwest::Client,
    config: &UpdateConfig,
    platform: UpdatePlatform,
    abi: Option<&str>,
    proxy: Option<&str>,
) -> Result<Option<UpdateInfo>, Error> {
    let manifest = config.manifest_url.trim();
    let (url, accept) = if manifest.is_empty() {
        (
            format!(
                "https://api.github.com/repos/{}/{}/releases?per_page=20",
                config.github_owner, config.github_repo
            ),
            Some("application/vnd.github+json"),
        )
    } else {
        (manifest.to_owned(), None)
    };
    let response = get_following(http, &url, proxy, accept).await?;
    let status = response.status().as_u16();
    if status != 200 {
        return Err(Error::ServerError(if status == 404 {
            "找不到更新信息（404），仓库可能是私有的".into()
        } else {
            format!("HTTP {status}")
        }));
    }
    let body: Value = response
        .json()
        .await
        .map_err(|_| Error::InvalidResponse("更新信息格式不对".into()))?;
    Ok(if manifest.is_empty() {
        if !body.is_array() {
            return Err(Error::InvalidResponse(
                "update: expected a GitHub releases array".into(),
            ));
        }
        best_github_release(&body, platform, abi, config.include_prerelease)
    } else {
        let base = Url::parse(manifest).map_err(|e| Error::InvalidAddress(e.to_string()))?;
        checked_manifest(&body, &base, platform, abi, config.include_prerelease)?
    })
}

/// The newest release for this device if it is newer than `current`.
/// When the direct check fails and a proxy is set, tries through it.
#[uniffi::export(async_runtime = "tokio")]
pub async fn update_check(
    identity: ClientIdentity,
    config: UpdateConfig,
    platform: UpdatePlatform,
    abi: Option<String>,
    current: AppVersion,
) -> Result<Option<UpdateInfo>, Error> {
    let http = client(&identity, Duration::from_secs(20))?;
    let proxy = Some(config.proxy_base.trim()).filter(|p| !p.is_empty());
    let mut via_proxy = config.use_proxy && proxy.is_some();
    let found = match fetch_latest(
        &http,
        &config,
        platform,
        abi.as_deref(),
        proxy.filter(|_| via_proxy),
    )
    .await
    {
        Ok(f) => f,
        // TVs often can't reach GitHub: retry through the proxy.
        Err(e) if !via_proxy && proxy.is_some() => {
            log::emit(
                Level::Info,
                &format!(
                    "operation=update stage=check errorCode={} retry=proxy",
                    e.code()
                ),
            );
            via_proxy = true;
            fetch_latest(&http, &config, platform, abi.as_deref(), proxy).await?
        }
        Err(e) => return Err(e),
    };
    Ok(found
        .filter(|f| f.version.ordering(&current).is_gt())
        .map(|f| UpdateInfo { via_proxy, ..f }))
}

/// Own only our unfinished file. A cancelled future must leave the previous
/// verified installer and unrelated files in the caller's directory intact.
struct PartialPackage(std::path::PathBuf);

impl Drop for PartialPackage {
    fn drop(&mut self) {
        if let Err(e) = std::fs::remove_file(&self.0) {
            if e.kind() != std::io::ErrorKind::NotFound {
                log::emit(
                    Level::Warn,
                    &format!(
                        "operation=update stage=cleanup outcome=failed errorCode={:?}",
                        e.kind()
                    ),
                );
            }
        }
    }
}

/// Publish the fixed platform filename only after verifying the complete file.
#[uniffi::export(async_runtime = "tokio")]
pub async fn update_download(
    identity: ClientIdentity,
    info: UpdateInfo,
    proxy_base: String,
    dir: String,
    progress: Option<Arc<dyn UpdateProgress>>,
) -> Result<String, Error> {
    let expected = info
        .sha256
        .clone()
        .filter(|s| valid_sha(s))
        .ok_or_else(|| {
            Error::InvalidArgument(
                "更新信息里没有安装包的 SHA-256 校验值，为安全起见不安装。请到项目主页手动下载"
                    .into(),
            )
        })?;
    if dir.trim().is_empty() || info.size.is_some_and(|n| n <= 0) {
        return Err(Error::InvalidArgument(
            "update_download: specify a directory and a positive size or None".into(),
        ));
    }
    let url = Url::parse(&info.download_url)
        .ok()
        .filter(|u| matches!(u.scheme(), "http" | "https") && u.has_host())
        .ok_or_else(|| {
            Error::InvalidAddress("update_download: expected an HTTP(S) package URL".into())
        })?;
    let dir = std::path::PathBuf::from(dir);
    std::fs::create_dir_all(&dir).map_err(|e| Error::Storage(format!("update dir: {e}")))?;
    // UpdateFileProvider requires this exact name even for an opaque CDN URL.
    let file = dir.join(
        if cfg!(target_os = "android") || url.path().to_ascii_lowercase().ends_with(".apk") {
            "viora-update.apk"
        } else {
            "viora-update-setup.exe"
        },
    );
    let http = reqwest::Client::builder()
        .connect_timeout(Duration::from_secs(15))
        .read_timeout(Duration::from_secs(30))
        .user_agent(identity.user_agent.clone())
        .redirect(reqwest::redirect::Policy::none())
        .build()
        .map_err(|e| Error::Transport(format!("HTTP client: {e}")))?;
    let proxy = Some(proxy_base.trim()).filter(|p| info.via_proxy && !p.is_empty());
    let mut response = get_following(&http, &info.download_url, proxy, None).await?;
    let status = response.status().as_u16();
    if status != 200 {
        return Err(Error::ServerError(format!("下载失败：HTTP {status}")));
    }
    let total = info
        .size
        .or_else(|| response.content_length().and_then(|n| n.try_into().ok()));
    let staging = dir.join(format!(".viora-{}.part", crate::net::random_hex(2)));
    let handle = std::fs::File::create_new(&staging)
        .map_err(|e| Error::Storage(format!("update staging: {e}")))?;
    // Declaration order closes the handle before cleanup on Windows.
    let partial = PartialPackage(staging);
    let mut out = handle;
    let mut hash = Sha256::new();
    let invalid = |reason: &str, received: i64, message: &str| {
        log::emit(Level::Warn, &format!(
            "operation=update stage=verify outcome=failed reason={reason} received={received} expected={total:?}"
        ));
        Error::InvalidResponse(message.into())
    };
    let mut received = 0i64;
    let mut last = Instant::now();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|e| Error::from(e.without_url()).context("update download"))?
    {
        if total.is_some_and(|n| chunk.len() as i64 > n - received) {
            return Err(invalid("oversize", received, "更新包超出声明大小"));
        }
        out.write_all(&chunk)
            .map_err(|e| Error::Storage(format!("update file: {e}")))?;
        hash.update(&chunk);
        received += chunk.len() as i64;
        if last.elapsed() > Duration::from_millis(150) {
            last = Instant::now();
            if let Some(p) = &progress {
                p.progress(received, total);
            }
        }
    }
    out.flush()
        .map_err(|e| Error::Storage(format!("update file: {e}")))?;
    drop(out);
    if received == 0 || total.is_some_and(|n| n != received) {
        return Err(invalid("size", received, "更新包大小不符，请重试"));
    }
    if format!("{:x}", hash.finalize()) != expected {
        return Err(invalid(
            "digest",
            received,
            "安装包校验失败（SHA-256 不一致），请重试",
        ));
    }
    std::fs::rename(&partial.0, &file)
        .map_err(|e| Error::Storage(format!("update publish: {e}")))?;
    if let Some(p) = &progress {
        p.progress(received, total);
    }
    Ok(file.to_string_lossy().into_owned())
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn v(s: &str) -> AppVersion {
        AppVersion::parse(s).unwrap()
    }

    #[test]
    fn versions_parse_and_order() {
        assert!(v("0.17.6-beta1").ordering(&v("0.17.6-beta2")).is_lt());
        assert!(v("0.17.6-beta2").ordering(&v("0.17.6")).is_lt());
        // Beta numbers compare as numbers, not text: beta9 < beta10.
        assert!(v("0.18.0-beta9+94")
            .ordering(&v("0.18.0-beta10+95"))
            .is_lt());
        assert!(v("0.18.0-beta10").ordering(&v("0.18.0-beta9")).is_gt());
        assert!(v("v1.2.3+45").ordering(&v("1.2.3")).is_gt());
        assert_eq!(v("1.2.3-beta.2+7").beta, Some(2));
        assert_eq!(AppVersion::parse("1.2.3-rc1"), None);
        assert_eq!(AppVersion::parse("1.2"), None);
        assert!(parse_release_tag("beta-v0.17.6-beta1", false).unwrap().1);
        assert!(parse_release_tag("v0.17.5", true).unwrap().1);
    }

    #[test]
    fn android_picks_own_abi_then_universal_never_another_abi() {
        let names: Vec<String> = [
            "Viora-1.0.0-android.split-armeabi-v7a.apk",
            "Viora-1.0.0-android.apk",
            "Viora-1.0.0-android.split-arm64-v8a.apk",
            "Viora-1.0.0-windows-setup.exe",
        ]
        .iter()
        .map(|s| (*s).to_owned())
        .collect();
        assert_eq!(
            pick_asset(&names, UpdatePlatform::Android, Some("arm64-v8a")),
            Some(2)
        );
        assert_eq!(
            pick_asset(&names, UpdatePlatform::Android, Some("x86_64")),
            Some(1)
        );
        assert_eq!(pick_asset(&names, UpdatePlatform::Windows, None), Some(3));
        assert_eq!(
            pick_asset(&names[..1], UpdatePlatform::Android, Some("x86_64")),
            None
        );
    }

    #[test]
    fn github_newest_release_skips_drafts_and_betas() {
        let releases = json!([
            {"tag_name": "beta-v0.18.0-beta1", "prerelease": true, "assets": [
                {"name": "Viora-0.18.0-beta1-windows-setup.exe", "browser_download_url": "https://x/b.exe"}]},
            {"tag_name": "v0.17.9", "draft": true, "assets": []},
            {"tag_name": "v0.17.8", "body": " notes ", "published_at": "2026-01-02T03:04:05Z", "assets": [
                {"name": "Viora-0.17.8-windows-setup.exe", "browser_download_url": "https://x/a.exe",
                 "size": 5, "digest": "sha256:ABCD"}]},
        ]);
        let r = best_github_release(&releases, UpdatePlatform::Windows, None, false).unwrap();
        assert_eq!(
            (r.label.as_str(), r.notes.as_str(), r.sha256.as_deref()),
            ("v0.17.8", "notes", Some("abcd"))
        );
        let b = best_github_release(&releases, UpdatePlatform::Windows, None, true).unwrap();
        assert_eq!(b.label, "v0.18.0-beta1（测试版）");
    }

    #[test]
    fn manifest_resolves_relative_urls_and_split_keys() {
        let m = json!({"version": "0.2.0", "assets": {
            "android": {"url": "all.apk"}, "android-arm64-v8a": {"url": "arm64.apk", "sha256": "AA"}}});
        let base = Url::parse("https://h/viora/latest.json").unwrap();
        let r =
            manifest_release(&m, &base, UpdatePlatform::Android, Some("arm64-v8a"), false).unwrap();
        assert_eq!(r.download_url, "https://h/viora/arm64.apk");
        assert_eq!(r.sha256.as_deref(), Some("aa"));
        assert!(manifest_release(&m, &base, UpdatePlatform::Windows, None, false).is_none());
    }
}
