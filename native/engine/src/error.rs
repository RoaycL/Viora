use std::fmt;

use viora_core::emby_playback::ResolveError;

/// Failure categories the UI can act on; the text says what failed where
/// (provider, method, path, status), never a token. A failure is never an
/// empty result.
#[derive(Clone, Debug, PartialEq, Eq, uniffi::Error)]
#[uniffi(flat_error)]
pub enum EngineError {
    /// The address can't be used; the text says why.
    InvalidAddress(String),
    /// The caller passed something the engine can't act on.
    InvalidArgument(String),
    Timeout(String),
    Cancelled(String),
    /// Server unreachable (DNS, refused, reset, TLS).
    Transport(String),
    AuthRejected(String),
    ItemUnavailable(String),
    RateLimited(String),
    ServerError(String),
    /// The server answered but not in a form we understand.
    InvalidResponse(String),
    NotSignedIn(String),
    Unsupported(String),
    /// The local database couldn't be read or written.
    Storage(String),
}

impl EngineError {
    fn parts(&self) -> (&'static str, &str) {
        match self {
            Self::InvalidAddress(d) => ("invalid server address", d),
            Self::InvalidArgument(d) => ("invalid argument", d),
            Self::Timeout(d) => ("request timed out", d),
            Self::Cancelled(d) => ("request cancelled", d),
            Self::Transport(d) => ("server unreachable", d),
            Self::AuthRejected(d) => ("server rejected the credentials", d),
            Self::ItemUnavailable(d) => ("item no longer exists", d),
            Self::RateLimited(d) => ("server is rate limiting requests", d),
            Self::ServerError(d) => ("server error", d),
            Self::InvalidResponse(d) => ("server response was not understood", d),
            Self::NotSignedIn(d) => ("not signed in", d),
            Self::Unsupported(d) => ("not supported by this server", d),
            Self::Storage(d) => ("local database error", d),
        }
    }

    fn detail_mut(&mut self) -> &mut String {
        match self {
            Self::InvalidAddress(d)
            | Self::InvalidArgument(d)
            | Self::Timeout(d)
            | Self::Cancelled(d)
            | Self::Transport(d)
            | Self::AuthRejected(d)
            | Self::ItemUnavailable(d)
            | Self::RateLimited(d)
            | Self::ServerError(d)
            | Self::InvalidResponse(d)
            | Self::NotSignedIn(d)
            | Self::Unsupported(d)
            | Self::Storage(d) => d,
        }
    }

    /// Prefixes where it happened: `emby GET /Items -> HTTP 500: ...`.
    pub fn context(mut self, at: &str) -> Self {
        let d = self.detail_mut();
        *d = if d.is_empty() {
            at.to_owned()
        } else {
            format!("{at}: {d}")
        };
        self
    }

    /// Same kind, details ignored: for retry decisions and tests.
    pub fn same_kind(&self, other: &Self) -> bool {
        std::mem::discriminant(self) == std::mem::discriminant(other)
    }
}

impl fmt::Display for EngineError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self.parts() {
            (what, "") => f.write_str(what),
            (what, detail) => write!(f, "{what}: {detail}"),
        }
    }
}

impl std::error::Error for EngineError {}

impl From<ResolveError> for EngineError {
    fn from(e: ResolveError) -> Self {
        let d = String::new();
        match e {
            ResolveError::Timeout => Self::Timeout(d),
            ResolveError::Cancelled => Self::Cancelled(d),
            ResolveError::Transport => Self::Transport(d),
            ResolveError::AuthRejected => Self::AuthRejected(d),
            ResolveError::ItemUnavailable => Self::ItemUnavailable(d),
            ResolveError::RateLimited => Self::RateLimited(d),
            ResolveError::ServerError => Self::ServerError(d),
            other => Self::InvalidResponse(format!("{other:?}")),
        }
    }
}

impl From<reqwest::Error> for EngineError {
    fn from(e: reqwest::Error) -> Self {
        let (timeout, decode) = (e.is_timeout(), e.is_decode());
        // Without the URL: it can carry a token in its query.
        let d = e.without_url().to_string();
        if timeout {
            Self::Timeout(d)
        } else if decode {
            Self::InvalidResponse(d)
        } else {
            Self::Transport(d)
        }
    }
}

/// Same status mapping as the shared playback rules.
pub(crate) fn check_status(status: u16) -> Result<(), EngineError> {
    match status {
        200..=299 => Ok(()),
        s => viora_core::emby_playback::classify_status(i32::from(s))
            .map_err(EngineError::from)
            .and(Err(EngineError::InvalidResponse(format!(
                "unexpected HTTP {s}"
            )))),
    }
}
