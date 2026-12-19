//! Shared Emby/Jellyfin PlaybackInfo decision, after native HTTPS/JSON decoding.
//! The host owns URLs, authentication, redirects and the native media engine.
use std::collections::HashSet;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum ResolveError {
    EmptyRequestedVersion = -1,
    Timeout = -2,
    Cancelled = -3,
    Transport = -4,
    AuthRejected = -5,
    ItemUnavailable = -6,
    RateLimited = -7,
    ServerError = -8,
    InvalidResponse = -9,
    NoVersions = -10,
    RequestedVersionGone = -11,
}

#[derive(Debug, Clone, Copy)]
pub struct Version<'a> {
    pub id: &'a str,
    pub runtime_ticks: Option<i64>,
}

#[derive(Debug, Clone, Copy)]
pub struct PlaybackInfo<'a> {
    /// Missing MediaSources is not the same as an explicitly empty array.
    pub versions: Option<&'a [Version<'a>]>,
    pub session: Option<&'a str>,
    /// These providers may carry their own failure field in a 2xx response.
    pub provider_failure: bool,
}

#[derive(Debug, Clone, Copy)]
pub enum Response<'a> {
    Http {
        status: u16,
        body: Option<PlaybackInfo<'a>>,
    },
    Timeout,
    Cancelled,
    Transport,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct ResolvedVersion<'a> {
    pub id: &'a str,
    pub duration_ms: Option<u64>,
    pub session: Option<&'a str>,
}

/// Decode transport and HTTP status without needing a body on error.
pub fn classify_status(status: i32) -> Result<(), ResolveError> {
    use ResolveError as E;
    match status {
        200 => Ok(()),
        -1 | 408 | 504 => Err(E::Timeout),
        -2 => Err(E::Cancelled),
        -3 => Err(E::Transport),
        401 | 403 => Err(E::AuthRejected),
        404 | 410 => Err(E::ItemUnavailable),
        429 => Err(E::RateLimited),
        500..=599 => Err(E::ServerError),
        _ => Err(E::InvalidResponse),
    }
}

/// The host parsed the provider's list and mapped any explicitly selected ID
/// to its exact index. No credentials, strings or borrowed pointers cross FFI.
pub fn select_index(
    status: i32,
    provider_failure: i32,
    count: i32,
    requested_index: i32,
) -> Result<i32, ResolveError> {
    use ResolveError as E;
    classify_status(status)?;
    match provider_failure {
        1 => return Err(E::ServerError),
        0 => {}
        _ => return Err(E::InvalidResponse),
    }
    if count < 0 {
        return Err(E::InvalidResponse);
    }
    if count == 0 {
        return Err(E::NoVersions);
    }
    match requested_index {
        -2 => Ok(0),
        -1 => Err(E::RequestedVersionGone),
        i if (0..count).contains(&i) => Ok(i),
        _ => Err(E::InvalidResponse),
    }
}

/// Keep server order for the default choice. An explicitly requested version
/// never silently falls through to a different server copy.
pub fn select<'a>(
    response: Response<'a>,
    requested: Option<&str>,
) -> Result<ResolvedVersion<'a>, ResolveError> {
    use ResolveError as E;
    if requested.is_some_and(|id| id.trim().is_empty()) {
        return Err(E::EmptyRequestedVersion);
    }
    let body = match response {
        Response::Timeout => return Err(E::Timeout),
        Response::Cancelled => return Err(E::Cancelled),
        Response::Transport => return Err(E::Transport),
        Response::Http { status, body } => {
            classify_status(i32::from(status))?;
            body.ok_or(E::InvalidResponse)?
        }
    };
    if body.provider_failure {
        return Err(E::ServerError);
    }
    if body.session.is_some_and(|s| s.trim().is_empty()) {
        return Err(E::InvalidResponse);
    }
    let rows = body.versions.ok_or(E::InvalidResponse)?;
    if rows.is_empty() {
        return Err(E::NoVersions);
    }
    let mut seen = HashSet::with_capacity(rows.len());
    for row in rows {
        if row.id.trim().is_empty()
            || row.runtime_ticks.is_some_and(|ticks| ticks < 0)
            || !seen.insert(row.id)
        {
            return Err(E::InvalidResponse);
        }
    }
    let count = i32::try_from(rows.len()).map_err(|_| E::InvalidResponse)?;
    let requested_index = requested.map_or(-2, |id| {
        rows.iter()
            .position(|v| v.id == id)
            .map_or(-1, |i| i as i32)
    });
    let row = &rows[select_index(200, 0, count, requested_index)? as usize];
    Ok(ResolvedVersion {
        id: row.id,
        duration_ms: row.runtime_ticks.map(|ticks| ticks as u64 / 10_000),
        session: body.session,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn reply<'a>(rows: Option<&'a [Version<'a>]>) -> Response<'a> {
        Response::Http {
            status: 200,
            body: Some(PlaybackInfo {
                versions: rows,
                session: Some("session"),
                provider_failure: false,
            }),
        }
    }

    #[test]
    fn malformed_and_confirmed_empty_are_distinct() {
        assert_eq!(
            select(reply(None), None),
            Err(ResolveError::InvalidResponse)
        );
        assert_eq!(
            select(reply(Some(&[])), None),
            Err(ResolveError::NoVersions)
        );
    }

    #[test]
    fn explicit_version_is_exact_and_ticks_cannot_wrap() {
        let rows = [
            Version {
                id: "Main",
                runtime_ticks: None,
            },
            Version {
                id: "Alt",
                runtime_ticks: Some(i64::MAX),
            },
        ];
        assert_eq!(select(reply(Some(&rows)), None).unwrap().id, "Main");
        let alt = select(reply(Some(&rows)), Some("Alt")).unwrap();
        assert_eq!(alt.duration_ms, Some(i64::MAX as u64 / 10_000));
        assert_eq!(alt.session, Some("session"));
        assert_eq!(
            select(reply(Some(&rows)), Some("alt")),
            Err(ResolveError::RequestedVersionGone)
        );
    }

    #[test]
    fn duplicate_or_corrupt_version_cannot_be_published_as_partial_success() {
        for bad in [
            Version {
                id: "good",
                runtime_ticks: None,
            },
            Version {
                id: "",
                runtime_ticks: None,
            },
            Version {
                id: "bad",
                runtime_ticks: Some(-1),
            },
        ] {
            let rows = [
                Version {
                    id: "good",
                    runtime_ticks: Some(90_000),
                },
                bad,
            ];
            assert_eq!(
                select(reply(Some(&rows)), Some("good")),
                Err(ResolveError::InvalidResponse)
            );
        }
    }

    #[test]
    fn transport_errors_keep_the_actual_recovery_reason() {
        assert_eq!(
            select(Response::Cancelled, None),
            Err(ResolveError::Cancelled)
        );
        assert_eq!(select(Response::Timeout, None), Err(ResolveError::Timeout));
        for (status, expected) in [
            (401, ResolveError::AuthRejected),
            (403, ResolveError::AuthRejected),
            (404, ResolveError::ItemUnavailable),
            (429, ResolveError::RateLimited),
            (503, ResolveError::ServerError),
        ] {
            assert_eq!(
                select(Response::Http { status, body: None }, None),
                Err(expected)
            );
        }
    }

    #[test]
    fn business_failure_is_not_a_successful_empty_library() {
        let Response::Http {
            status,
            body: Some(mut body),
        } = reply(Some(&[]))
        else {
            unreachable!("fixture always returns an HTTP body")
        };
        body.provider_failure = true;
        assert_eq!(
            select(
                Response::Http {
                    status,
                    body: Some(body)
                },
                None
            ),
            Err(ResolveError::ServerError)
        );
    }
}
