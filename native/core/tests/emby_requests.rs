//! Synthetic host values only. Exercise the public API, no network or tokens.
use viora_core::catalog::next_page;
use viora_core::emby_playback::{classify_status, PlaybackInfo, ResolveError, Response, Version};
use viora_core::emby_requests::{Auth, Endpoint, Error, HomeArtwork, Method};
use viora_core::progress::{PendingStops, StopReadback};
use viora_core::provider_config::{Provider, ProviderRouteV1};

const SCOPE: &str = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

fn route(provider: &str) -> ProviderRouteV1<'static> {
    ProviderRouteV1::validate(provider, &["lan", "wan"], Some("lan")).unwrap()
}

fn response(session: Option<&str>) -> Response<'_> {
    const ROWS: &[Version<'_>] = &[
        Version {
            id: "default",
            runtime_ticks: None,
        },
        Version {
            id: "copy+&=2",
            runtime_ticks: Some(65_432_190_000),
        },
    ];
    Response::Http {
        status: 200,
        body: Some(PlaybackInfo {
            versions: Some(ROWS),
            session,
            provider_failure: false,
        }),
    }
}

#[test]
fn probe_login_and_catalog_keep_the_selected_origin_and_header_policy() {
    for (name, path, root, auth) in [
        ("emby", "", "/emby", Auth::EmbyApi),
        ("emby", "/NAS/eMBy///", "/NAS/eMBy", Auth::EmbyApi),
        (
            "emby",
            "/影音 Home",
            "/%E5%BD%B1%E9%9F%B3%20Home/emby",
            Auth::EmbyApi,
        ),
        ("jellyfin", "/", "", Auth::JellyfinApi),
        ("jellyfin", "/NAS/", "/NAS", Auth::JellyfinApi),
    ] {
        let endpoint = Endpoint::new(&route(name), "library", "lan", path).unwrap();
        let probe = endpoint.public_info();
        assert_eq!(
            probe.check(&endpoint).unwrap().target,
            format!("{root}/System/Info/Public")
        );
        let login = endpoint.login();
        let wire = login.check(&endpoint).unwrap();
        assert_eq!(wire.auth, Auth::IdentityOnly(route(name).provider()));
        assert!(matches!(wire.method, Method::PostLogin));
        assert_eq!(wire.target, format!("{root}/Users/AuthenticateByName"));

        let account = endpoint.account(SCOPE, "u +?").unwrap();
        let views = account.views();
        let wire = views.check(&account).unwrap();
        assert_eq!(wire.auth, auth);
        assert_eq!(wire.target, format!("{root}/Users/u%20%2B%3F/Views"));
        let offset = next_page(200, 0, -1, 150, 37).unwrap().unwrap();
        let page = account.items("a&Limit=0", offset, Some("PG-13")).unwrap();
        let target = &page.check(&account).unwrap().target;
        assert!(target.starts_with(&format!(
            "{root}/Users/u%20%2B%3F/Items?ParentId=a%26Limit%3D0&"
        )));
        assert!(target.contains("&StartIndex=37&Limit=100&EnableTotalRecordCount=true&"));
        assert_eq!(target.matches("&Limit=").count(), 1);
        assert!(target.ends_with("&MaxOfficialRating=PG-13"));
        assert_eq!(target.contains("UserDataLastPlayedDate"), name == "emby");
    }
}

#[test]
fn fresh_progress_only_reads_the_authenticated_account_and_exact_item() {
    for (provider, prefix, base, auth, fields) in [
        (
            "emby",
            "/NAS/eMBy///",
            "/NAS/eMBy",
            Auth::EmbyApi,
            "UserData,UserDataPlayCount,UserDataLastPlayedDate",
        ),
        (
            "jellyfin",
            "/家 TV/",
            "/%E5%AE%B6%20TV",
            Auth::JellyfinApi,
            "UserData",
        ),
    ] {
        let endpoint = Endpoint::new(&route(provider), "library", "lan", prefix).unwrap();
        let account = endpoint.account(SCOPE, "who&+").unwrap();
        let progress = account.progress("film?#").unwrap();
        let wire = progress.check(&account).unwrap();
        assert_eq!(
            wire.target,
            format!("{base}/Users/who%26%2B/Items/film%3F%23?Fields={fields}")
        );
        assert_eq!(wire.auth, auth);
        assert!(matches!(wire.method, Method::Get));

        let different = endpoint.account(SCOPE, "other").unwrap();
        assert_eq!(progress.check(&different).err(), Some(Error::StaleOwner));
        let reentered = endpoint.account(SCOPE, "who&+").unwrap();
        assert_eq!(progress.check(&reentered).err(), Some(Error::StaleOwner));
        let fresh = reentered.progress("film?#").unwrap();
        assert_eq!(fresh.check(&reentered).unwrap().target, wire.target);
    }
}

#[test]
fn progress_transport_errors_are_not_successful_zero() {
    assert_eq!(classify_status(200), Ok(()));
    for (status, failure) in [
        (-1, ResolveError::Timeout),
        (-2, ResolveError::Cancelled),
        (-3, ResolveError::Transport),
        (204, ResolveError::InvalidResponse),
        (206, ResolveError::InvalidResponse),
        (302, ResolveError::InvalidResponse),
        (403, ResolveError::AuthRejected),
        (404, ResolveError::ItemUnavailable),
        (429, ResolveError::RateLimited),
        (503, ResolveError::ServerError),
    ] {
        assert_eq!(classify_status(status), Err(failure));
    }
}

#[test]
fn wrong_pins_ambiguous_segments_and_malformed_inputs_fail_before_io() {
    for name in ["fnos", "plex"] {
        assert_eq!(
            Endpoint::new(&route(name), "s", "lan", "").err(),
            Some(Error::UnsupportedProvider)
        );
    }
    for line in ["wan", "missing"] {
        assert_eq!(
            Endpoint::new(&route("emby"), "s", line, "").err(),
            Some(Error::WrongLine)
        );
    }
    for invalid in [
        "relative",
        "//elsewhere",
        "/./x",
        "/x/..",
        "/x//y",
        "/%2e",
        "/a\\b",
        "/x?query",
        "/x#fragment",
        "/a\n",
        &"共".repeat(1000),
    ] {
        assert_eq!(
            Endpoint::new(&route("emby"), "s", "lan", invalid).err(),
            Some(Error::InvalidPrefix)
        );
    }
    let endpoint = Endpoint::new(&route("emby"), "s", "lan", "").unwrap();
    assert_eq!(
        endpoint.account("username", "u").err(),
        Some(Error::InvalidScope)
    );
    let account = endpoint.account(SCOPE, "u").unwrap();
    for id in [
        "",
        ".",
        "..",
        "%2F",
        "%252e",
        "a/b",
        "\\",
        " leading",
        "a\rb",
        &"共".repeat(86),
    ] {
        assert_eq!(endpoint.account(SCOPE, id).err(), Some(Error::InvalidId));
        assert_eq!(
            account.playback_info(id, None).err(),
            Some(Error::InvalidId)
        );
        assert_eq!(account.progress(id).err(), Some(Error::InvalidId));
    }
    for offset in [-1, 100_000, i32::MAX] {
        assert_eq!(
            account.items("library", offset, None).err(),
            Some(Error::InvalidOffset)
        );
    }
    assert_eq!(
        account.items("library", 0, Some("")).err(),
        Some(Error::InvalidId)
    );
}

#[test]
fn late_login_or_playback_cannot_cross_config_account_or_aba_reentry() {
    let first = Endpoint::new(&route("emby"), "s1", "lan", "").unwrap();
    let second = Endpoint::new(&route("emby"), "s2", "lan", "").unwrap();
    let switched = Endpoint::new(&route("jellyfin"), "s1", "lan", "").unwrap();
    assert_eq!(first.route(), (Provider::Emby, "s1", "lan"));
    assert_eq!(first.login().check(&second).err(), Some(Error::StaleOwner));
    let a = first.account(SCOPE, "user").unwrap();
    let pending = a.playback_info("movie", None).unwrap();
    let play = a.resolve(pending, response(Some("session"))).unwrap();
    let stop = play.stopped(15_000).unwrap();
    for other in [
        first.account(SCOPE, "user").unwrap(),
        first.account(SCOPE, "guest").unwrap(),
        second.account(SCOPE, "user").unwrap(),
        switched.account(SCOPE, "user").unwrap(),
    ] {
        let pending = a.playback_info("movie", None).unwrap();
        assert_eq!(
            other.resolve(pending, response(None)).err(),
            Some(Error::StaleOwner)
        );
        assert_eq!(stop.check(&other).err(), Some(Error::StaleOwner));
    }
    assert!(stop.check(&a).is_ok());
}

#[test]
fn selected_copy_and_session_survive_stream_stop_and_unknown_write_readback() {
    let endpoint = Endpoint::new(&route("emby"), "srv", "lan", "/tv").unwrap();
    let account = endpoint.account(SCOPE, "U+1").unwrap();
    let item = "M?#";
    let info = account.playback_info(item, Some("copy+&=2")).unwrap();
    let wire = info.check(&account).unwrap();
    assert_eq!(
        wire.target,
        "/tv/emby/Items/M%3F%23/PlaybackInfo?UserId=U%2B1&IsPlayback=true&AutoOpenLiveStream=true"
    );
    assert!(matches!(
        wire.method,
        Method::PostPlaybackInfo { user_id: "U+1", .. }
    ));
    let play = account.resolve(info, response(Some("a/b&c"))).unwrap();
    assert_eq!(play.selected().duration_ms, Some(6_543_219));
    assert_eq!(
        play.stream("mp4?other", "device").err(),
        Some(Error::InvalidContainer)
    );
    let stream = play.stream(" mp4,mov", "device").unwrap();
    let wire = stream.check(&account).unwrap();
    assert_eq!(wire.auth, Auth::StreamQueryOnly);
    assert_eq!(wire.target, "/tv/emby/Videos/M%3F%23/stream.mp4?Static=true&MediaSourceId=copy%2B%26%3D2&PlaySessionId=a%2Fb%26c&DeviceId=device-srv");

    let mut pending = PendingStops::default();
    pending.put(account.scope(), item, 5_000_000).unwrap();
    let ticket = pending.begin(account.scope(), item).unwrap();
    let stop = play.stopped(ticket.position_ms() as i64).unwrap();
    let wire = stop.check(&account).unwrap();
    assert_eq!(wire.auth, Auth::EmbyApi);
    assert_eq!(wire.target, "/tv/emby/Sessions/Playing/Stopped");
    assert!(matches!(
        wire.method,
        Method::PostStopped {
            item_id: "M?#",
            source_id: "copy+&=2",
            play_session_id: Some("a/b&c"),
            position_ticks: 50_000_000_000,
        }
    ));
    let readback = account.progress(item).unwrap();
    assert_eq!(readback.check(&account).unwrap().target, "/tv/emby/Users/U%2B1/Items/M%3F%23?Fields=UserData,UserDataPlayCount,UserDataLastPlayedDate");
    assert_eq!(
        pending.observe_emby_stop(ticket, account.scope(), item, Some(50_000_000_000)),
        StopReadback::SamePosition
    );
    assert_eq!(pending.pending().count(), 1);
}

#[test]
fn missing_version_timeout_and_invalid_position_do_not_silently_fall_back() {
    let endpoint = Endpoint::new(&route("jellyfin"), "s", "lan", "").unwrap();
    let account = endpoint.account(SCOPE, "viewer").unwrap();
    let info = || account.playback_info("movie", None).unwrap();
    let missing = account.playback_info("movie", Some("DEFAULT")).unwrap();
    assert_eq!(
        account.resolve(missing, response(None)).err(),
        Some(Error::Playback(ResolveError::RequestedVersionGone))
    );
    assert_eq!(
        account.resolve(info(), Response::Timeout).err(),
        Some(Error::Playback(ResolveError::Timeout))
    );
    assert_eq!(
        account.resolve(account.views(), response(None)).err(),
        Some(Error::NotPlaybackInfo)
    );
    for bad in [-1, i64::MAX] {
        let play = account.resolve(info(), response(None)).unwrap();
        assert_eq!(play.stopped(bad).err(), Some(Error::InvalidPosition));
    }
    let play = account.resolve(info(), response(None)).unwrap();
    let stream = play.stream("", "tv").unwrap();
    assert_eq!(
        stream.check(&account).unwrap().target,
        "/Videos/movie/stream?Static=true&MediaSourceId=default&DeviceId=tv-s"
    );
}

#[test]
fn two_in_flight_responses_keep_their_own_item_copy_and_session() {
    use std::sync::mpsc::sync_channel;
    let endpoint = Endpoint::new(&route("jellyfin"), "library", "lan", "").unwrap();
    let account = endpoint.account(SCOPE, "viewer").unwrap();
    let account = &account;
    let (tx, rx) = sync_channel(0);
    std::thread::scope(|threads| {
        let first = account.playback_info("old", None).unwrap();
        let late = threads.spawn(move || {
            rx.recv().unwrap();
            // The response is decoded after dispatch and dropped after use.
            let source = String::from("copy+&=2");
            let session = String::from("old-session");
            let rows = [Version {
                id: &source,
                runtime_ticks: None,
            }];
            let reply = Response::Http {
                status: 200,
                body: Some(PlaybackInfo {
                    versions: Some(&rows),
                    session: Some(&session),
                    provider_failure: false,
                }),
            };
            let old = account.resolve(first, reply).unwrap();
            let stop = old.stopped(250).unwrap();
            assert!(matches!(
                stop.check(account).unwrap().method,
                Method::PostStopped {
                    item_id: "old",
                    source_id: "copy+&=2",
                    play_session_id: Some("old-session"),
                    position_ticks: 2_500_000
                }
            ));
        });
        let second = account.playback_info("new", None).unwrap();
        let now = account
            .resolve(second, response(Some("new-session")))
            .unwrap();
        tx.send(()).unwrap();
        late.join().unwrap();
        let stop = now.stopped(0).unwrap();
        assert!(matches!(
            stop.check(account).unwrap().method,
            Method::PostStopped {
                item_id: "new",
                source_id: "default",
                play_session_id: Some("new-session"),
                position_ticks: 0
            }
        ));
    });
}

#[test]
fn home_artwork_paths_are_bounded_origin_relative_and_owned_by_the_account() {
    for (provider, prefix, base, auth) in [
        ("emby", "/NAS/eMBy/", "/NAS/eMBy", Auth::EmbyApi),
        (
            "jellyfin",
            "/家庭 TV/",
            "/%E5%AE%B6%E5%BA%AD%20TV",
            Auth::JellyfinApi,
        ),
    ] {
        let endpoint = Endpoint::new(&route(provider), "library", "lan", prefix).unwrap();
        let account = endpoint.account(SCOPE, "local user").unwrap();
        for (kind, tail) in [
            (
                HomeArtwork::Poster,
                "Primary?MaxWidth=660&MaxHeight=990&Format=Jpg",
            ),
            (
                HomeArtwork::Backdrop,
                "Backdrop/0?MaxWidth=1920&MaxHeight=1080&Format=Jpg",
            ),
        ] {
            let plan = account.home_artwork("film?&+#1", kind).unwrap();
            let wire = plan.check(&account).unwrap();
            assert_eq!(
                wire.target,
                format!("{base}/Items/film%3F%26%2B%231/Images/{tail}")
            );
            assert_eq!(wire.auth, auth);
            assert!(matches!(wire.method, Method::Get));
            assert!(!wire.target.contains("token"));
            let same_label_reentry = endpoint.account(SCOPE, "local user").unwrap();
            assert_eq!(
                plan.check(&same_label_reentry).err(),
                Some(Error::StaleOwner)
            );
        }
        for bad in [
            "",
            ".",
            "..",
            "../film",
            "a/b",
            "a\\b",
            "a%2fb",
            "https://other.test/a",
            "a\n",
        ] {
            assert_eq!(
                account.home_artwork(bad, HomeArtwork::Poster).err(),
                Some(Error::InvalidId)
            );
        }
        let oversized = "a".repeat(257);
        assert_eq!(
            account
                .home_artwork(&oversized, HomeArtwork::Backdrop)
                .err(),
            Some(Error::InvalidId)
        );
    }
}

#[test]
fn detail_reads_exact_account_item_and_metadata_without_opening_playback() {
    for (provider, base, auth, suffix) in [
        (
            "emby",
            "/NAS/emby",
            Auth::EmbyApi,
            ",UserDataPlayCount,UserDataLastPlayedDate",
        ),
        ("jellyfin", "/NAS", Auth::JellyfinApi, ""),
    ] {
        let endpoint = Endpoint::new(&route(provider), "srv", "lan", "/NAS").unwrap();
        let account = endpoint.account(SCOPE, "u &").unwrap();
        let first = account.detail("片?#").unwrap();
        let second = account.detail("copy-2").unwrap();
        let wire = first.check(&account).unwrap();
        assert_eq!(wire.auth, auth);
        assert!(matches!(wire.method, Method::Get));
        assert_eq!(
            wire.target,
            format!(
                "{base}/Users/u%20%26/Items/%E7%89%87%3F%23?Fields=ProductionYear,PremiereDate,\
                 ProviderIds,Overview,Genres,CommunityRating,OfficialRating,DateCreated,ChildCount,\
                 UserData,OriginalTitle,CriticRating{suffix}"
            )
        );
        // Complete in reverse order. IDs, not equal-looking titles, bind replies.
        assert_eq!(second.accept(&account, 200, Some("copy-2")), Ok(()));
        assert_eq!(
            first.accept(&account, 200, Some("copy-2")),
            Err(Error::Detail(ResolveError::InvalidResponse))
        );
        let reentered = endpoint.account(SCOPE, "u &").unwrap();
        let stale = account.detail("片?#").unwrap();
        assert_eq!(stale.check(&reentered).err(), Some(Error::StaleOwner));
        assert_eq!(
            stale.accept(&reentered, 200, Some("片?#")),
            Err(Error::StaleOwner)
        );
        for (status, id, error) in [
            (-2, Some("片?#"), ResolveError::Cancelled),
            (504, None, ResolveError::Timeout),
            (401, None, ResolveError::AuthRejected),
            (200, None, ResolveError::InvalidResponse),
            (200, Some(" 片?#"), ResolveError::InvalidResponse),
        ] {
            assert_eq!(
                account.detail("片?#").unwrap().accept(&account, status, id),
                Err(Error::Detail(error))
            );
        }
    }
}
