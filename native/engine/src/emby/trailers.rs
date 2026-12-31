//! A preview is an extra listed by the signed-in user's LocalTrailers
//! endpoint. Never resolve RemoteTrailers, Path, or DirectStreamUrl as URLs.
use super::{parse_source, EmbyClient, RawSource};
use crate::models::{ItemKind, MediaSource, PlaybackRequest, ServerKind};
use crate::net::{self, encode};
use crate::{parental, Error};
use serde::Deserialize;

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Trailer {
    id: Option<String>,
    #[serde(rename = "Type")]
    kind: Option<String>,
    extra_type: Option<String>,
    media_type: Option<String>,
    location_type: Option<String>,
    is_folder: Option<bool>,
    play_access: Option<String>,
    official_rating: Option<String>,
    path: Option<String>,
    media_sources: Option<Vec<TrailerFile>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct TrailerFile {
    protocol: Option<String>,
    path: Option<String>,
    has_mixed_protocols: Option<bool>,
    supports_direct_stream: Option<bool>,
    requires_opening: Option<bool>,
    is_infinite_stream: Option<bool>,
    #[serde(flatten)]
    source: RawSource,
}

fn valid_id(id: &str) -> bool {
    id.bytes().any(|c| c.is_ascii_alphanumeric())
        && id
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_'))
}

// Jellyfin accepts both formats of a GUID. Emby ids can be decimal.
fn same_id(a: &str, b: &str) -> bool {
    fn normalized(s: &str) -> impl Iterator<Item = u8> + '_ {
        s.bytes()
            .filter(|&b| b != b'-')
            .skip_while(|&b| b == b'0')
            .map(|b| b.to_ascii_lowercase())
    }
    normalized(a).eq(normalized(b))
}

fn video_container(value: &str) -> bool {
    matches!(
        value.to_ascii_lowercase().as_str(),
        "mp4" | "m4v" | "mov" | "mkv" | "webm" | "avi" | "wmv" | "ts" | "m2ts" | "mpg" | "mpeg"
    )
}

fn video_path(path: &str) -> bool {
    // A .strm file can point at a remote movie even on a local filesystem.
    !path.contains("://")
        && path
            .rsplit_once('.')
            .is_some_and(|(_, ext)| video_container(ext))
}

impl Trailer {
    fn file(self, parent: &str, kind: ServerKind) -> Option<MediaSource> {
        let id = self.id?;
        if !valid_id(&id)
            || same_id(&id, parent)
            || !matches!(
                (self.kind.as_deref(), self.extra_type.as_deref()),
                (Some("Trailer"), None | Some("Trailer")) | (Some("Video"), Some("Trailer"))
            )
            || self.media_type.as_deref() != Some("Video")
            || self.location_type.as_deref() != Some("FileSystem")
            || self.is_folder == Some(true)
            // Emby can omit PlayAccess. Jellyfin's all-fields DTO includes it.
            || !matches!((kind, self.play_access.as_deref()), (_, Some("Full")) | (ServerKind::Emby, None))
            || self.path.as_deref().is_some_and(|p| !video_path(p))
        {
            return None;
        }
        self.media_sources?.into_iter().find_map(|file| {
            let source = file.source;
            let source_id = source.id.as_deref()?;
            if !valid_id(source_id)
                || same_id(
                    source_id.strip_prefix("mediasource_").unwrap_or(source_id),
                    parent,
                )
                || file.protocol.as_deref() != Some("File")
                || file.has_mixed_protocols == Some(true)
                || source.is_remote == Some(true)
                || file.path.as_deref().is_some_and(|p| !video_path(p))
                || file.supports_direct_stream == Some(false)
                || file.requires_opening == Some(true)
                || file.is_infinite_stream == Some(true)
                || source.media_streams.as_ref().is_some_and(|streams| {
                    !streams.is_empty()
                        && !streams.iter().any(|s| s.kind.as_deref() == Some("Video"))
                })
                || !video_container(source.container.as_deref()?.split(',').next()?.trim())
            {
                return None;
            }
            parse_source(&id, source)
        })
    }
}

impl EmbyClient {
    pub(crate) async fn local_trailer(
        &self,
        item_id: &str,
        account: &str,
    ) -> Result<Option<PlaybackRequest>, Error> {
        if !valid_id(item_id) {
            return Err(Error::InvalidArgument(
                "invalid trailer parent item_id".into(),
            ));
        }
        // The base is the effective line after any reverse-proxy rewrite.
        // Never send the account token to a public HTTP endpoint for autoplay.
        if self.base.scheme() == "http"
            && !crate::lines::is_lan_host(self.base.host_str().unwrap_or_default().into())
        {
            return Ok(None);
        }
        let user = self.user_id()?;
        if !valid_id(&user) {
            return Err(Error::InvalidArgument("invalid trailer user_id".into()));
        }
        let policy = parental::active();
        if policy.is_some() {
            let parent = self.item(item_id).await?;
            if !same_id(&parent.id, item_id)
                || !matches!(parent.kind, ItemKind::Movie | ItemKind::Series)
                || !parental::keep(account, &parent)
            {
                return Ok(None);
            }
        }
        let (path, query) = if self.kind == ServerKind::Jellyfin {
            (
                format!("/Items/{item_id}/LocalTrailers"),
                vec![("userId", user.to_owned())],
            )
        } else {
            (
                format!("/Users/{}/Items/{item_id}/LocalTrailers", encode(&user)),
                vec![
                    (
                        "Fields",
                        "MediaSources,Path,OfficialRating,PlayAccess".into(),
                    ),
                    ("EnableImages", "false".into()),
                    ("EnableUserData", "false".into()),
                ],
            )
        };
        let response = self
            .send(reqwest::Method::GET, &path, &query, None, true)
            .await?;
        let bytes = net::bytes("LocalTrailers", response, 512 * 1024).await?;
        let trailers: Vec<Trailer> = serde_json::from_slice(&bytes)
            .map_err(|_| Error::InvalidResponse("expected LocalTrailers item array".into()))?;
        // Do not hand out a result if kids mode changed during the lookup.
        if policy != parental::active() {
            return Ok(None);
        }
        trailers
            .into_iter()
            .filter(|t| {
                policy
                    .as_ref()
                    .is_none_or(|c| parental::parental_allows(c.clone(), t.official_rating.clone()))
            })
            .find_map(|t| t.file(item_id, self.kind))
            .map(|source| self.stream_request(&source, None))
            .transpose()
    }
}
