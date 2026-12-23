use viora_core::emby_playback::ResolveError;

/// Failure categories the UI can act on. A failure is never an empty result.
#[derive(Clone, Debug, PartialEq, Eq, thiserror::Error, uniffi::Error)]
pub enum EngineError {
    #[error("server address is not a valid http(s) URL")]
    InvalidAddress,
    #[error("request timed out")]
    Timeout,
    #[error("request cancelled")]
    Cancelled,
    #[error("server unreachable")]
    Transport,
    #[error("server rejected the credentials")]
    AuthRejected,
    #[error("item no longer exists")]
    ItemUnavailable,
    #[error("server is rate limiting requests")]
    RateLimited,
    #[error("server error")]
    ServerError,
    #[error("server response was not understood")]
    InvalidResponse,
    #[error("not signed in")]
    NotSignedIn,
    #[error("this server does not support the operation")]
    Unsupported,
    #[error("local database could not be read or written")]
    Storage,
}

impl From<ResolveError> for EngineError {
    fn from(e: ResolveError) -> Self {
        match e {
            ResolveError::Timeout => Self::Timeout,
            ResolveError::Cancelled => Self::Cancelled,
            ResolveError::Transport => Self::Transport,
            ResolveError::AuthRejected => Self::AuthRejected,
            ResolveError::ItemUnavailable => Self::ItemUnavailable,
            ResolveError::RateLimited => Self::RateLimited,
            ResolveError::ServerError => Self::ServerError,
            _ => Self::InvalidResponse,
        }
    }
}

impl From<reqwest::Error> for EngineError {
    fn from(e: reqwest::Error) -> Self {
        if e.is_timeout() {
            Self::Timeout
        } else if e.is_decode() {
            Self::InvalidResponse
        } else {
            Self::Transport
        }
    }
}

/// Same status mapping as the shared playback rules.
pub(crate) fn check_status(status: u16) -> Result<(), EngineError> {
    match status {
        200..=299 => Ok(()),
        s => viora_core::emby_playback::classify_status(i32::from(s))
            .map_err(EngineError::from)
            .and(Err(EngineError::InvalidResponse)),
    }
}
