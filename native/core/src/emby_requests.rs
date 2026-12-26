//! Origin-relative Emby / Jellyfin requests. Native transports own URL parsing,
//! credentials, JSON, redirects, deadlines and I/O. Never log a target or body.
use crate::catalog::{MAX_ROWS, PAGE_LIMIT};
use crate::emby_playback::{select, ResolveError, ResolvedVersion, Response};
use crate::provider_config::{Provider, ProviderRouteV1};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Error {
    UnsupportedProvider,
    WrongLine,
    InvalidPrefix,
    InvalidScope,
    InvalidId,
    InvalidOffset,
    InvalidContainer,
    InvalidPosition,
    StaleOwner,
    NotPlaybackInfo,
    Detail(ResolveError),
    Playback(ResolveError),
}

/// Identity-only headers never contain an existing token, even on re-login.
/// On API calls Emby uses X-Emby-Authorization and X-Emby-Token, Jellyfin
/// uses Authorization. Stream requests must not inherit either header.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Auth {
    /// Use the provider's normal MediaBrowser header, but no token.
    IdentityOnly(Provider),
    EmbyApi,
    JellyfinApi,
    StreamQueryOnly,
}

/// Intentionally bounded image roles used by the native media Home.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum HomeArtwork {
    Poster,
    Backdrop,
}

/// Host serializes the indicated body. Login fields come from the platform's
/// credential store. Only UserId is sent in the PlaybackInfo JSON body.
pub enum Method<'a> {
    Get,
    PostLogin,
    PostPlaybackInfo {
        user_id: &'a str,
        item_id: &'a str,
        requested: Option<&'a str>,
    },
    /// Also send CanSeek=true, IsPaused=false and PlayMethod="DirectPlay".
    PostStopped {
        item_id: &'a str,
        source_id: &'a str,
        play_session_id: Option<&'a str>,
        position_ticks: i64,
    },
}

pub struct Wire<'a> {
    pub target: String,
    pub auth: Auth,
    pub method: Method<'a>,
}

/// A plan borrows one immutable config or account generation. Create a fresh
/// owner on re-entry, even A -> B -> A. Check before dispatch and on return.
/// Player/query generations within an account are still checked by the host.
pub struct Plan<'a, Owner> {
    owner: &'a Owner,
    wire: Wire<'a>,
}

impl<'a, Owner> Plan<'a, Owner> {
    pub fn check(&self, current: &Owner) -> Result<&Wire<'a>, Error> {
        if !std::ptr::eq(self.owner, current) {
            return Err(Error::StaleOwner);
        }
        Ok(&self.wire)
    }
}

pub struct Endpoint<'a> {
    provider: Provider,
    server: &'a str,
    line: &'a str,
    prefix: String,
}

impl<'a> Endpoint<'a> {
    /// Host supplies the chosen registered line's decoded path, never a URL.
    /// Reject encoded separators *before* decoding in the platform URL parser.
    pub fn new(
        route: &ProviderRouteV1<'_>,
        server: &'a str,
        line: &'a str,
        path: &str,
    ) -> Result<Self, Error> {
        let provider = route.provider();
        if !matches!(provider, Provider::Emby | Provider::Jellyfin) {
            return Err(Error::UnsupportedProvider);
        }
        if !route.line_ids().contains(&line) || route.pinned_line_id().is_some_and(|id| id != line)
        {
            return Err(Error::WrongLine);
        }
        valid_id(server)?;
        if path.len() > 2048
            || path.starts_with("//")
            || (!path.is_empty() && !path.starts_with('/'))
        {
            return Err(Error::InvalidPrefix);
        }
        let mut prefix = String::with_capacity(path.len() + 5);
        for part in path.trim_end_matches('/').split('/').skip(1) {
            if part.contains(['?', '#']) || segment(part).is_err() {
                return Err(Error::InvalidPrefix);
            }
            prefix.push('/');
            prefix.push_str(&encode(part));
        }
        let suffix = prefix.rsplit('/').next().unwrap_or_default();
        if provider == Provider::Emby && !suffix.eq_ignore_ascii_case("emby") {
            prefix.push_str("/emby");
        }
        Ok(Self {
            provider,
            server,
            line,
            prefix,
        })
    }

    /// Lookup key for the platform's validated origin, not a log entry.
    pub fn route(&self) -> (Provider, &str, &str) {
        (self.provider, self.server, self.line)
    }

    pub fn public_info(&self) -> Plan<'_, Self> {
        self.before_login("/System/Info/Public", Method::Get)
    }

    pub fn login(&self) -> Plan<'_, Self> {
        self.before_login("/Users/AuthenticateByName", Method::PostLogin)
    }

    pub(crate) fn stopped_target(&self) -> String {
        format!("{}{}", self.prefix, STOPPED_PATH)
    }

    /// Path only. Neither the selected source nor the host's credentials
    /// belong to this endpoint, and no playback session is created here.
    pub(crate) fn direct_mp4_path(&self, item: &str) -> Result<String, Error> {
        segment(item)?;
        Ok(format!(
            "{}/Videos/{}/stream.mp4",
            self.prefix,
            encode(item)
        ))
    }

    fn before_login(&self, path: &str, method: Method<'static>) -> Plan<'_, Self> {
        Plan {
            owner: self,
            wire: Wire {
                target: format!("{}{path}", self.prefix),
                auth: Auth::IdentityOnly(self.provider),
                method,
            },
        }
    }

    /// Only after host-validated login. Scope is the opaque stable Dart
    /// accountScope digest, not a token, display name or selected line ID.
    pub fn account(&'a self, scope: &'a str, user: &'a str) -> Result<Account<'a>, Error> {
        if scope.len() != 64
            || !scope
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        {
            return Err(Error::InvalidScope);
        }
        segment(user)?;
        Ok(Account {
            endpoint: self,
            scope,
            user,
        })
    }
}

pub struct Account<'a> {
    endpoint: &'a Endpoint<'a>,
    scope: &'a str,
    user: &'a str,
}

impl<'a> Account<'a> {
    pub fn scope(&self) -> &str {
        self.scope
    }

    pub fn endpoint(&self) -> &Endpoint<'a> {
        self.endpoint
    }

    fn api(&'a self, path: &str, method: Method<'a>) -> Plan<'a, Self> {
        let auth = if self.endpoint.provider == Provider::Emby {
            Auth::EmbyApi
        } else {
            Auth::JellyfinApi
        };
        Plan {
            owner: self,
            wire: Wire {
                target: format!("{}{path}", self.endpoint.prefix),
                auth,
                method,
            },
        }
    }

    pub fn views(&'a self) -> Plan<'a, Self> {
        self.api(&format!("/Users/{}/Views", encode(self.user)), Method::Get)
    }

    /// Plan a same-prefix image read for a catalog item whose advertised
    /// artwork is present. Do not accept an image URL from server metadata.
    /// The host must verify the current account and catalog entry before
    /// dispatch, reject redirects, and bound response bytes and decoded size.
    pub fn home_artwork(&'a self, item: &str, kind: HomeArtwork) -> Result<Plan<'a, Self>, Error> {
        segment(item)?;
        let (tail, width, height) = match kind {
            HomeArtwork::Poster => ("Primary", 660, 990),
            HomeArtwork::Backdrop => ("Backdrop/0", 1920, 1080),
        };
        Ok(self.api(
            &format!(
                "/Items/{}/Images/{tail}?MaxWidth={width}&MaxHeight={height}&Format=Jpg",
                encode(item)
            ),
            Method::Get,
        ))
    }

    /// Shared path builder. The caller must keep the item and version bound
    /// to its authenticated playback selection; no token is part of this path.
    pub(crate) fn stream_target(
        &self,
        item: &str,
        source: &str,
        session: Option<&str>,
        container: &str,
        installation: &str,
    ) -> Result<String, Error> {
        segment(item)?;
        valid_id(source)?;
        if let Some(id) = session {
            valid_id(id)?;
        }
        valid_id(installation)?;
        let ext = container.split(',').next().unwrap_or("").trim();
        if ext.len() > 32 || !ext.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-') {
            return Err(Error::InvalidContainer);
        }
        let dot = if ext.is_empty() { "" } else { "." };
        let mut target = format!(
            "{}/Videos/{}/stream{dot}{ext}?Static=true&MediaSourceId={}",
            self.endpoint.prefix,
            encode(item),
            encode(source)
        );
        if let Some(id) = session {
            target.push_str("&PlaySessionId=");
            target.push_str(&encode(id));
        }
        target.push_str(&format!(
            "&DeviceId={}-{}",
            encode(installation),
            encode(self.endpoint.server)
        ));
        Ok(target)
    }

    fn fields(&self) -> &'static str {
        if self.endpoint.provider == Provider::Emby {
            "UserData,UserDataPlayCount,UserDataLastPlayedDate"
        } else {
            "UserData"
        }
    }

    /// Use zero, then only offsets returned by catalog::next_page. The host
    /// must apply view permissions locally too, before publishing any rows.
    pub fn items(
        &'a self,
        parent: &str,
        offset: i32,
        max_rating: Option<&str>,
    ) -> Result<Plan<'a, Self>, Error> {
        valid_id(parent)?;
        if !(0..MAX_ROWS).contains(&offset) {
            return Err(Error::InvalidOffset);
        }
        let mut path = format!(
            "/Users/{}/Items?ParentId={}&Recursive=true&IncludeItemTypes=Movie,Series\
             &StartIndex={offset}&Limit={PAGE_LIMIT}&EnableTotalRecordCount=true\
             &SortBy=DateCreated,SortName&SortOrder=Descending\
             &Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,CommunityRating,\
             OfficialRating,DateCreated,ChildCount,OriginalTitle,CriticRating,{}\
             &EnableImageTypes=Primary,Backdrop,Thumb,Logo&ImageTypeLimit=1",
            encode(self.user),
            encode(parent),
            self.fields()
        );
        if let Some(rating) = max_rating {
            valid_id(rating)?;
            path.push_str("&MaxOfficialRating=");
            path.push_str(&encode(rating));
        }
        Ok(self.api(&path, Method::Get))
    }

    /// Read details for an item selected from the host's authorized catalog. Keep
    /// the handle until this read finishes; never rebuild it from the current UI.
    pub fn detail(&'a self, item: &'a str) -> Result<DetailRead<'a>, Error> {
        segment(item)?;
        let path = format!(
            "/Users/{}/Items/{}?Fields=ProductionYear,PremiereDate,ProviderIds,Overview,Genres,\
             CommunityRating,OfficialRating,DateCreated,ChildCount,UserData,OriginalTitle,CriticRating{}",
            encode(self.user),
            encode(item),
            if self.endpoint.provider == Provider::Emby {
                ",UserDataPlayCount,UserDataLastPlayedDate"
            } else {
                ""
            }
        );
        Ok(DetailRead {
            request: self.api(&path, Method::Get),
            item,
        })
    }

    /// Fresh, item-specific resume read. An unavailable reply is not zero.
    pub fn progress(&'a self, item: &str) -> Result<Plan<'a, Self>, Error> {
        segment(item)?;
        Ok(self.api(
            &format!(
                "/Users/{}/Items/{}?Fields={}",
                encode(self.user),
                encode(item),
                self.fields()
            ),
            Method::Get,
        ))
    }

    pub fn playback_info(
        &'a self,
        item: &'a str,
        requested: Option<&'a str>,
    ) -> Result<Plan<'a, Self>, Error> {
        self.playback_request(item, requested, true)
    }

    /// Return only the path, never a plan that could be consumed by resolve().
    pub(crate) fn playback_metadata_target(&'a self, item: &'a str) -> Result<String, Error> {
        Ok(self.playback_request(item, None, false)?.wire.target)
    }

    fn playback_request(
        &'a self,
        item: &'a str,
        requested: Option<&'a str>,
        playback: bool,
    ) -> Result<Plan<'a, Self>, Error> {
        segment(item)?;
        if let Some(id) = requested {
            valid_id(id)?;
        }
        Ok(self.api(
            &format!(
                "/Items/{}/PlaybackInfo?UserId={}&IsPlayback={playback}&AutoOpenLiveStream={playback}",
                encode(item),
                encode(self.user)
            ),
            Method::PostPlaybackInfo {
                user_id: self.user,
                item_id: item,
                requested,
            },
        ))
    }

    /// Consume the original request, not an item or version from the current UI.
    pub fn resolve(
        &'a self,
        plan: Plan<'a, Self>,
        response: Response<'a>,
    ) -> Result<Playback<'a>, Error> {
        plan.check(self)?;
        let Method::PostPlaybackInfo {
            item_id, requested, ..
        } = plan.wire.method
        else {
            return Err(Error::NotPlaybackInfo);
        };
        let selected = select(response, requested).map_err(Error::Playback)?;
        valid_id(selected.id)?;
        if let Some(session) = selected.session {
            valid_id(session)?;
        }
        Ok(Playback {
            account: self,
            item: item_id,
            selected,
        })
    }
}

/// One read, scoped to its original account generation and exact item ID.
pub struct DetailRead<'a> {
    request: Plan<'a, Account<'a>>,
    item: &'a str,
}

impl<'a> DetailRead<'a> {
    pub fn check(&self, current: &Account<'a>) -> Result<&Wire<'a>, Error> {
        self.request.check(current)
    }

    /// Accept one transport result. The host parses a bounded response, rejects
    /// provider errors and verifies its page/selection generation before publishing.
    pub fn accept(
        self,
        current: &Account<'a>,
        status: i32,
        returned_id: Option<&str>,
    ) -> Result<(), Error> {
        self.request.check(current)?;
        check_detail_id(status, Some(self.item), returned_id).map_err(Error::Detail)
    }
}

pub(crate) fn check_detail_id(
    status: i32,
    requested: Option<&str>,
    returned: Option<&str>,
) -> Result<(), ResolveError> {
    crate::emby_playback::classify_status(status)?;
    match (requested, returned) {
        (Some(id), Some(actual)) if id == actual && segment(id).is_ok() => Ok(()),
        _ => Err(ResolveError::InvalidResponse),
    }
}

const STOPPED_PATH: &str = "/Sessions/Playing/Stopped";

pub struct Playback<'a> {
    account: &'a Account<'a>,
    item: &'a str,
    selected: ResolvedVersion<'a>,
}

impl<'a> Playback<'a> {
    pub fn selected(&self) -> ResolvedVersion<'a> {
        self.selected
    }

    /// Host supplies the selected row's container. DeviceId on this route is
    /// installation-server, distinct from the API header's hashed device ID.
    pub fn stream(
        &self,
        container: &str,
        installation: &str,
    ) -> Result<Plan<'a, Account<'a>>, Error> {
        let target = self.account.stream_target(
            self.item,
            self.selected.id,
            self.selected.session,
            container,
            installation,
        )?;
        Ok(Plan {
            owner: self.account,
            wire: Wire {
                target,
                auth: Auth::StreamQueryOnly,
                method: Method::Get,
            },
        })
    }

    /// For one confirmed player stop. Timeout after dispatch is unknown:
    /// retain the pending ticket and reconcile, never automatically repost.
    pub fn stopped(self, position_ms: i64) -> Result<Plan<'a, Account<'a>>, Error> {
        let position_ticks = crate::emby_report_ticks(position_ms).ok_or(Error::InvalidPosition)?;
        Ok(self.account.api(
            STOPPED_PATH,
            Method::PostStopped {
                item_id: self.item,
                source_id: self.selected.id,
                play_session_id: self.selected.session,
                position_ticks,
            },
        ))
    }
}

fn valid_id(value: &str) -> Result<(), Error> {
    if !(1..=256).contains(&value.len())
        || value.trim() != value
        || value.chars().any(char::is_control)
    {
        return Err(Error::InvalidId);
    }
    Ok(())
}

fn segment(value: &str) -> Result<(), Error> {
    valid_id(value)?;
    if matches!(value, "." | "..") || value.contains(['/', '\\', '%']) {
        return Err(Error::InvalidId);
    }
    Ok(())
}

/// RFC 3986 unreserved bytes only. Encode data, never the path delimiters.
fn encode(value: &str) -> String {
    const HEX: &[u8] = b"0123456789ABCDEF";
    let mut out = String::with_capacity(value.len());
    for b in value.bytes() {
        if b.is_ascii_alphanumeric() || b"-._~".contains(&b) {
            out.push(char::from(b));
        } else {
            out.push('%');
            out.push(HEX[(b >> 4) as usize] as char);
            out.push(HEX[(b & 15) as usize] as char);
        }
    }
    out
}
