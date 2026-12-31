//! Version-bound local subtitles and comments. Only track identity and file
//! ownership survive a restart. Each retry receives fresh authorized requests.
use super::*;
use crate::danmaku::{DanmakuConfig, DanmakuTrack};
use crate::models::{MediaStream, StreamKind};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::io::{Read, Write};
use tokio::sync::Semaphore;

const SUB_LIMIT: usize = 8 << 20;
const COMMENT_LIMIT: usize = 64 << 20;
static SLOTS: Semaphore = Semaphore::const_new(2);

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, uniffi::Enum)]
pub enum AttachmentRole {
    Primary,
    Secondary,
    Danmaku,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize, uniffi::Enum)]
pub enum AttachmentState {
    Pending,
    Ready,
    Failed,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize, uniffi::Record)]
pub struct DownloadAttachment {
    pub role: AttachmentRole,
    pub state: AttachmentState,
    pub track_key: String,
    pub language: Option<String>,
    pub codec: String,
    pub digest: String,
    pub error: Option<String>,
    #[serde(skip)]
    pub local_path: Option<String>,
}

#[derive(Clone, Debug, uniffi::Record)]
pub struct DownloadSelection {
    /// Array positions in MediaSource.streams, not the provider's track index.
    pub primary: Option<u32>,
    pub secondary: Option<u32>,
    pub danmaku: bool,
}

fn subtitle_codec(stream: &MediaStream) -> Option<&'static str> {
    if !stream.is_external || stream.kind != StreamKind::Subtitle {
        return None;
    }
    match stream.codec.as_ref()?.to_ascii_lowercase().as_str() {
        "subrip" | "srt" => Some("srt"),
        "webvtt" | "vtt" => Some("vtt"),
        "ass" => Some("ass"),
        "ssa" => Some("ssa"),
        "ttml" => Some("ttml"),
        _ => None,
    }
}

fn fingerprint(stream: &MediaStream) -> String {
    // Never persist signed URLs, track names or provider GUIDs. Ordering and
    // URLs may change on refresh, but a different track must not be substituted.
    let key = (
        stream.index,
        &stream.guid,
        &stream.language,
        &stream.title,
        subtitle_codec(stream),
    );
    format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(&key).unwrap_or_default())
    )
}

impl DownloadAttachment {
    fn path(&self, entry: &DownloadEntry) -> Option<PathBuf> {
        if !matches!(
            self.codec.as_str(),
            "srt" | "vtt" | "ass" | "ssa" | "ttml" | "json"
        ) {
            return None;
        }
        let name = format!(
            "{}:{}:{:?}:{}",
            entry.id, entry.added_ms, self.role, self.digest
        );
        let key = Sha256::digest(name.as_bytes());
        Some(
            Path::new(&entry.path)
                .parent()?
                .join(format!(".viora-{key:x}.{}", self.codec)),
        )
    }

    fn file(&self, entry: &DownloadEntry) -> Option<(PathBuf, usize, usize)> {
        if self.state != AttachmentState::Ready {
            return None;
        }
        let path = self.path(entry)?;
        let meta = std::fs::symlink_metadata(&path).ok()?;
        let limit = if self.role == AttachmentRole::Danmaku {
            COMMENT_LIMIT
        } else {
            SUB_LIMIT
        };
        if !meta.is_file() || meta.len() == 0 || meta.len() > limit as u64 {
            return None;
        }
        Some((path, meta.len() as usize, limit))
    }

    fn bytes(&self, entry: &DownloadEntry) -> Option<Vec<u8>> {
        let (path, length, limit) = self.file(entry)?;
        let mut data = Vec::with_capacity(length);
        std::fs::File::open(path)
            .ok()?
            .take(limit as u64 + 1)
            .read_to_end(&mut data)
            .ok()?;
        let expected = self.digest.rsplit(':').next()?;
        (data.len() == length && format!("{:x}", Sha256::digest(&data)) == expected).then_some(data)
    }

    fn fail(&mut self, reason: &str) {
        self.state = AttachmentState::Failed;
        self.error = Some(reason.to_owned());
        self.local_path = None;
    }
}

impl DownloadEntry {
    // Derive paths exclusively from the download, fixed extensions and a digest.
    pub(super) fn attachment_paths(&mut self) {
        for i in 0..self.attachments.len() {
            let a = &self.attachments[i];
            if a.state == AttachmentState::Ready {
                self.attachments[i].local_path =
                    a.path(self).map(|p| p.to_string_lossy().into_owned());
            }
        }
    }

    pub(super) fn validate_attachments(&mut self, startup: bool) -> bool {
        let mut changed = false;
        for i in 0..self.attachments.len() {
            let a = &self.attachments[i];
            if startup && a.state == AttachmentState::Pending {
                self.attachments[i].fail("下载中断");
            } else if a.state == AttachmentState::Ready
                && if startup || a.role == AttachmentRole::Danmaku {
                    a.file(self).is_none()
                } else {
                    a.bytes(self).is_none()
                }
            {
                self.attachments[i].fail("附件缺失或已更改");
            } else {
                continue;
            }
            changed = true;
        }
        changed
    }

    pub(super) fn delete_attachments(&self) {
        for a in &self.attachments {
            if a.bytes(self).is_some() {
                if let Some(path) = a.path(self) {
                    if let Err(e) = std::fs::remove_file(path) {
                        log::emit(Level::Warn, &format!("operation=download stage=attachment_remove outcome=failed error={:?}", e.kind()));
                    }
                }
            }
        }
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl Downloads {
    /// A missing selection retries only failed attachments. Requests are
    /// returned by ServerAccount.subtitle_requests in the same order.
    pub async fn save_attachments(
        self: Arc<Self>,
        id: String,
        added_ms: i64,
        source: MediaSource,
        requests: Vec<Option<PlaybackRequest>>,
        selection: Option<DownloadSelection>,
        danmaku: Option<DanmakuConfig>,
    ) -> Result<(), Error> {
        self.schedule_attachments(id, added_ms, source, requests, selection, danmaku)
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl Store {
    pub async fn download_comments(
        self: Arc<Self>,
        id: String,
        added_ms: i64,
    ) -> Option<DanmakuTrack> {
        tokio::task::spawn_blocking(move || self.read_comments(id, added_ms))
            .await
            .ok()
            .flatten()
    }
}

impl Store {
    // A different attachment may have completed during the disk read. Merge
    // only failed digests under the DB lock, never write a stale manifest.
    pub(super) fn mark_corrupt(&self, row: &DownloadEntry) {
        let queue = self
            .downloads
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .upgrade();
        let changed = (|| -> Result<bool, Error> {
            let _guard = queue.as_ref().map(|q| q.lock());
            let db = self.conn();
            let Some(mut current) = db
                .query_row(
                    "SELECT * FROM downloads WHERE id=?1 AND added_ms=?2",
                    rusqlite::params![row.id, row.added_ms],
                    Downloads::row,
                )
                .optional()
                .map_err(storage)?
            else {
                return Ok(false);
            };
            let mut changed = false;
            for a in &mut current.attachments {
                if a.state == AttachmentState::Ready
                    && row.attachments.iter().any(|bad| {
                        bad.role == a.role
                            && bad.state == AttachmentState::Failed
                            && bad.digest == a.digest
                    })
                {
                    a.fail("附件缺失或已更改");
                    changed = true;
                }
            }
            if changed {
                let json = serde_json::to_string(&current.attachments)
                    .map_err(|_| Error::Storage("附件清单保存失败".into()))?;
                db.execute(
                    "UPDATE downloads SET attachments=?1 WHERE id=?2 AND added_ms=?3",
                    rusqlite::params![json, row.id, row.added_ms],
                )
                .map_err(storage)?;
            }
            Ok(changed)
        })();
        match changed {
            Ok(true) => {
                if let Some(queue) = queue {
                    queue.notify()
                }
            }
            Err(error) => Downloads::log_failure("attachment_verify", &error),
            Ok(false) => {}
        }
    }

    fn read_comments(&self, id: String, added_ms: i64) -> Option<DanmakuTrack> {
        let mut row = self
            .conn()
            .query_row(
                "SELECT * FROM downloads WHERE id=?1 AND added_ms=?2 AND state='done'",
                rusqlite::params![id, added_ms],
                Downloads::row,
            )
            .ok()?;
        let index = row
            .attachments
            .iter()
            .position(|a| a.role == AttachmentRole::Danmaku && a.state == AttachmentState::Ready)?;
        let comments: Option<Vec<crate::danmaku::DanmakuComment>> = row.attachments[index]
            .bytes(&row)
            .and_then(|bytes| serde_json::from_slice(&bytes).ok());
        let Some(comments) = comments else {
            row.attachments[index].fail("附件缺失或已更改");
            self.mark_corrupt(&row);
            return None;
        };
        Some(DanmakuTrack {
            raw_count: comments.len() as i32,
            filtered_count: 0,
            comments,
            source: "离线弹幕".into(),
            server: String::new(),
            episode_id: 0,
        })
    }
}

impl Downloads {
    pub(super) fn persist_attachments(&self, row: &DownloadEntry) -> Result<(), Error> {
        let json = serde_json::to_string(&row.attachments)
            .map_err(|_| Error::Storage("附件清单保存失败".into()))?;
        let n = self
            .store
            .conn()
            .execute(
                "UPDATE downloads SET attachments=?1 WHERE id=?2 AND added_ms=?3",
                rusqlite::params![json, row.id, row.added_ms],
            )
            .map_err(storage)?;
        if n != 1 {
            return Err(Error::ItemUnavailable("下载任务已更改".into()));
        }
        Ok(())
    }

    fn schedule_attachments(
        self: Arc<Self>,
        id: String,
        added_ms: i64,
        source: MediaSource,
        requests: Vec<Option<PlaybackRequest>>,
        selection: Option<DownloadSelection>,
        danmaku: Option<DanmakuConfig>,
    ) -> Result<(), Error> {
        let guard = self.lock();
        let mut row = self
            .get(&id)?
            .filter(|r| {
                r.added_ms == added_ms && r.source.id == source.id && r.item.id == source.item_id
            })
            .ok_or_else(|| Error::ItemUnavailable("下载任务或版本已更改，请刷新".into()))?;
        if Path::new(&row.path).parent() != Some(self.dir.as_path()) {
            return Err(Error::InvalidArgument("仅支持下载目录内的附件".into()));
        }
        if row
            .attachments
            .iter()
            .any(|a| a.state == AttachmentState::Pending)
        {
            return Err(Error::InvalidArgument("正在保存附件".into()));
        }
        if let Some(pick) = &selection {
            if pick.primary.is_some() && pick.primary == pick.secondary {
                return Err(Error::InvalidArgument("主副字幕不能选择同一条轨道".into()));
            }
            for (role, position) in [
                (AttachmentRole::Primary, pick.primary),
                (AttachmentRole::Secondary, pick.secondary),
                (AttachmentRole::Danmaku, pick.danmaku.then_some(0)),
            ] {
                let Some(position) = position else {
                    continue;
                };
                if row.attachments.iter().any(|a| a.role == role) {
                    continue;
                }
                let (track_key, language, codec) = if role == AttachmentRole::Danmaku {
                    (String::new(), None, "json")
                } else {
                    let stream = source
                        .streams
                        .get(position as usize)
                        .ok_or_else(|| Error::InvalidArgument("所选字幕不存在".into()))?;
                    let codec = subtitle_codec(stream)
                        .ok_or_else(|| Error::InvalidArgument("只可保存外挂文本字幕".into()))?;
                    let language = stream.language.clone().filter(|s| {
                        s.len() <= 32 && s.chars().all(|ch| ch.is_ascii_alphanumeric() || ch == '-')
                    });
                    (fingerprint(stream), language, codec)
                };
                row.attachments.push(DownloadAttachment {
                    role,
                    state: AttachmentState::Failed,
                    track_key,
                    language,
                    codec: codec.into(),
                    error: None,
                    local_path: None,
                    digest: String::new(),
                });
            }
        }
        let mut jobs = Vec::new();
        for a in row.attachments.iter_mut().filter(|a| {
            a.state == AttachmentState::Failed
                && selection.as_ref().is_none_or(|pick| match a.role {
                    AttachmentRole::Primary => pick.primary.is_some(),
                    AttachmentRole::Secondary => pick.secondary.is_some(),
                    AttachmentRole::Danmaku => pick.danmaku,
                })
        }) {
            let request = if a.role == AttachmentRole::Danmaku {
                None
            } else {
                let mut tracks =
                    source.streams.iter().enumerate().filter(|(_, s)| {
                        subtitle_codec(s).is_some() && fingerprint(s) == a.track_key
                    });
                let first = tracks.next();
                first
                    .filter(|_| tracks.next().is_none())
                    .and_then(|(index, _)| requests.get(index)?.clone())
            };
            a.state = AttachmentState::Pending;
            a.error = None;
            jobs.push((a.clone(), request));
        }
        if jobs.is_empty() {
            return Ok(());
        }
        self.persist_attachments(&row)?;
        drop(guard);
        self.notify();
        for (attachment, request) in jobs {
            let queue = self.clone();
            let id = id.clone();
            let target = crate::danmaku::danmaku_target(row.server_id.clone(), row.item.clone());
            let config = danmaku.clone();
            tokio::spawn(async move {
                let Ok(_slot) = SLOTS.acquire().await else {
                    return;
                };
                if !matches!(queue.get(&id), Ok(Some(r)) if r.added_ms == added_ms) {
                    return;
                }
                let result = if attachment.role == AttachmentRole::Danmaku {
                    queue.comment_bytes(config, target).await
                } else {
                    queue.subtitle_bytes(request, &attachment.codec).await
                };
                let _ = tokio::task::spawn_blocking(move || {
                    if let Err(e) = queue.commit_attachment(id, added_ms, attachment, result) {
                        Self::log_failure("attachment_publish", &e);
                    }
                })
                .await;
            });
        }
        Ok(())
    }

    async fn comment_bytes(
        &self,
        config: Option<DanmakuConfig>,
        target: crate::danmaku::DanmakuTarget,
    ) -> Result<Vec<u8>, &'static str> {
        let track = crate::danmaku::danmaku_resolve(
            self.store.clone(),
            config.ok_or("未启用弹幕源")?,
            target,
        )
        .await
        .map_err(|_| "弹幕请求失败")?
        .filter(|t| !t.comments.is_empty())
        .ok_or("没有找到弹幕")?;
        let data = serde_json::to_vec(&track.comments).map_err(|_| "弹幕格式错误")?;
        if data.len() > COMMENT_LIMIT {
            return Err("弹幕文件过大");
        }
        Ok(data)
    }

    async fn subtitle_bytes(
        &self,
        request: Option<PlaybackRequest>,
        codec: &str,
    ) -> Result<Vec<u8>, &'static str> {
        let request = request.ok_or("未找到原字幕轨道")?;
        validate_request(&request).map_err(|_| "字幕地址无效")?;
        let mut req = self.http.get(&request.url).timeout(Duration::from_secs(25));
        for h in request.headers {
            req = req.header(h.name, h.value);
        }
        let response = req.send().await.map_err(|_| "字幕连接失败")?;
        if response.status() != 200 {
            return Err("字幕请求失败");
        }
        let bytes = crate::net::bytes("subtitle", response, SUB_LIMIT)
            .await
            .map_err(|_| "字幕超限或传输中断")?;
        let bytes = crate::subtitles::normalize_subtitle_bytes(bytes);
        let text = String::from_utf8_lossy(&bytes);
        let valid = match codec {
            "ass" | "ssa" => text.contains("Dialogue:"),
            "ttml" => text.contains("<tt") && text.contains("<p "),
            _ => text.contains("-->"),
        };
        if !valid || bytes.len() > SUB_LIMIT || text.contains('\0') {
            return Err("字幕内容无效");
        }
        Ok(bytes)
    }

    fn commit_attachment(
        &self,
        id: String,
        added_ms: i64,
        mut attachment: DownloadAttachment,
        data: Result<Vec<u8>, &'static str>,
    ) -> Result<(), Error> {
        let Some(owner) = self.get(&id)?.filter(|r| r.added_ms == added_ms) else {
            return Ok(());
        };
        // Exclusive create prevents replacement of a neighbour or a symlink.
        let saved = data.and_then(|bytes| {
            // A missing/replaced file can be retried without overwriting a
            // user's replacement or adopting a file left by a cancelled write.
            attachment.digest =
                format!("{}:{:x}", crate::net::random_hex(1), Sha256::digest(&bytes));
            let path = attachment.path(&owner).ok_or("附件路径错误")?;
            let mut file = std::fs::File::create_new(&path).map_err(|_| "附件文件无法创建")?;
            if file
                .write_all(&bytes)
                .and_then(|_| file.sync_all())
                .is_err()
            {
                drop(file);
                let _ = std::fs::remove_file(path);
                return Err("附件写入失败");
            }
            Ok(path)
        });
        match &saved {
            Ok(_) => attachment.state = AttachmentState::Ready,
            Err(why) => attachment.fail(why),
        }
        let guard = self.lock();
        let commit = (|| {
            let Some(mut row) = self.get(&id)?.filter(|r| r.added_ms == added_ms) else {
                return Ok(false);
            };
            let Some(slot) = row
                .attachments
                .iter_mut()
                .find(|a| a.role == attachment.role && a.state == AttachmentState::Pending)
            else {
                return Ok(false);
            };
            *slot = attachment;
            self.persist_attachments(&row)?;
            Ok(true)
        })();
        drop(guard);
        if matches!(commit, Ok(true)) {
            self.notify();
        } else if let Ok(path) = saved {
            let _ = std::fs::remove_file(path);
        }
        commit.map(|_| ())
    }
}
