use super::*;
use crate::emby_requests::{Auth, Endpoint};
use crate::provider_config::ProviderRouteV1;

fn id(n: usize) -> Id {
    Id::parse(&format!("{n:032x}")).unwrap()
}
fn binding(n: usize, provider: Provider) -> Binding {
    Binding {
        legacy: id(n),
        draft: id(n + 1000),
        provider,
    }
}
fn src(binding: Binding, adult: bool) -> SourceFlag {
    SourceFlag {
        binding,
        adult: Some(adult),
    }
}
fn profile<'a>(sources: &'a [SourceFlag], enabled: bool, age: u8, block: bool) -> Projection<'a> {
    Projection {
        profile: id(1),
        enabled: Some(enabled),
        max_age: Some(age),
        block_unrated: Some(block),
        sources,
    }
}
fn replace(gate: &mut PolicyGate, p: Projection<'_>) {
    let t = gate.begin_load(p.profile);
    gate.install(&t, p).unwrap();
}

#[test]
fn unknown_duplicate_unmapped_and_unsupported_sources_never_get_a_grant() {
    let mut g = PolicyGate::default();
    let a = binding(2, Provider::Emby);
    assert!(matches!(g.authorize(id(1), a), Err(PolicyError::Unknown)));
    assert!(Id::parse("file:///not-a-source").is_none());
    assert!(Id::parse("00000000000000000000000000000000").is_none());
    assert!(Id::parse("00000000-0000-0000-0000-000000000001").is_none());
    let b = binding(3, Provider::Jellyfin);
    let rows = [
        src(a, false),
        src(b, true),
        src(binding(4, Provider::Plex), false),
    ];
    replace(&mut g, profile(&rows, true, 12, true));
    let ok = g.authorize(id(1), a).unwrap();
    let missing = binding(5, Provider::Emby);
    assert!(matches!(
        g.authorize(id(1), b),
        Err(PolicyError::SourceUnavailable)
    ));
    assert!(matches!(
        g.authorize(id(1), missing),
        Err(PolicyError::SourceUnavailable)
    ));
    assert!(g.authorize(id(1), rows[2].binding).is_err());
    assert!(g.authorize(id(5), a).is_err());
    assert!(g
        .authorize(
            id(1),
            Binding {
                provider: Provider::Jellyfin,
                ..a
            }
        )
        .is_err());
    assert!(g
        .authorize(
            id(1),
            Binding {
                draft: b.draft,
                ..a
            }
        )
        .is_err());
    assert_eq!(g.server_cap(&ok, b), Err(PolicyError::Stale));
    // Reject entire explicitly incomplete/ambiguous projection, never keep the old mode.
    for flags in [
        vec![
            src(a, false),
            src(
                Binding {
                    draft: b.draft,
                    ..a
                },
                false,
            ),
        ],
        vec![
            src(a, false),
            src(
                Binding {
                    legacy: b.legacy,
                    ..a
                },
                false,
            ),
        ],
        vec![SourceFlag {
            binding: a,
            adult: None,
        }],
        (2..35)
            .map(|n| src(binding(n, Provider::Emby), false))
            .collect(),
    ] {
        let t = g.begin_load(id(1));
        assert_eq!(
            g.install(&t, profile(&flags, false, 7, false)),
            Err(PolicyError::InvalidProjection)
        );
        assert!(g.authorize(id(1), a).is_err());
        assert_eq!(
            g.install(&t, profile(&rows, false, 7, false)),
            Err(PolicyError::Stale)
        );
    }
    for p in [
        Projection {
            enabled: None,
            ..profile(&rows, false, 12, false)
        },
        Projection {
            max_age: None,
            ..profile(&rows, false, 12, false)
        },
        Projection {
            block_unrated: None,
            ..profile(&rows, false, 12, false)
        },
        profile(&rows, false, 15, false),
        Projection {
            profile: id(5),
            ..profile(&rows, false, 7, false)
        },
    ] {
        let t = g.begin_load(id(1));
        assert_eq!(g.install(&t, p), Err(PolicyError::InvalidProjection));
        assert_eq!(g.server_cap(&ok, a), Err(PolicyError::Stale));
    }
}

#[test]
fn stale_authority_or_slow_load_cannot_resurrect_old_titles_or_revoke_new_profile() {
    let mut g = PolicyGate::default();
    let a = binding(9, Provider::Jellyfin);
    let flags = [src(a, false)];
    replace(&mut g, profile(&flags, false, 12, false));
    let old = g.authorize(id(1), a).unwrap();
    let raw = RawPage {
        offset: 0,
        expected_total: -1,
        total: 2,
        ratings: &[Some("R"), None],
    };
    let visible = g.page(&old, a, raw).unwrap();
    assert_eq!(
        visible.current(&g, &old, a).unwrap(),
        (2, None, &[0, 1][..])
    );
    let slow = g.begin_load(id(1));
    assert!(visible.current(&g, &old, a).is_err());
    assert!(g.authorize(id(1), a).is_err());
    let new = g.begin_load(id(1));
    g.install(&new, profile(&flags, true, 7, true)).unwrap();
    assert_eq!(
        g.install(&slow, profile(&flags, false, 7, false)),
        Err(PolicyError::Stale)
    );
    let restricted = g.authorize(id(1), a).unwrap();
    assert_eq!(g.server_cap(&restricted, a), Ok(Some("G")));
    replace(&mut g, profile(&flags, false, 12, false));
    let reopened = g.authorize(id(1), a).unwrap();
    assert_eq!(g.server_cap(&reopened, a), Ok(None));
    assert!(visible.current(&g, &reopened, a).is_err());
    assert_eq!(g.server_cap(&old, a), Err(PolicyError::Stale));
    assert_eq!(g.server_cap(&restricted, a), Err(PolicyError::Stale));
    let mut other = PolicyGate::default();
    replace(&mut other, profile(&flags, false, 12, false));
    assert_eq!(other.server_cap(&reopened, a), Err(PolicyError::Stale));
    g.lock();
    assert!(g.authorize(id(1), a).is_err());
}

#[test]
fn local_movie_series_visibility_uses_raw_continuation_and_legacy_age_boundaries() {
    let mut g = PolicyGate::default();
    let a = binding(9, Provider::Emby);
    let flags = [src(a, false)];
    for (text, expected) in [
        ("G", 0),
        ("TV-Y7-FV", 7),
        (" tv-pg ", 8),
        ("US-PG-13", 13),
        ("TV-14", 13),
        ("M", 15),
        ("R", 17),
        ("NC-17", 18),
        ("DE-16", 16),
        ("GB-15", 15),
        ("kr-19", 19),
        ("JP-R18+", 18),
        ("U", 0),
        ("XXX", 18),
        ("FSK-12", 12),
    ] {
        assert_eq!(rating_age(text), Some(expected));
    }
    for val in ["NR", "NOTRATED", "UNRATED", "not classified", ""] {
        assert_eq!(rating_age(val), None);
    }
    replace(&mut g, profile(&flags, true, 12, true));
    let grant = g.authorize(id(1), a).unwrap();
    let page1 = g
        .page(
            &grant,
            a,
            RawPage {
                offset: 0,
                expected_total: -1,
                total: 5,
                ratings: &[Some("R"), None],
            },
        )
        .unwrap();
    assert_eq!(page1.current(&g, &grant, a).unwrap(), (2, Some(2), &[][..]));
    let page2 = g
        .page(
            &grant,
            a,
            RawPage {
                offset: 2,
                expected_total: 5,
                total: 5,
                ratings: &[Some("PG"), Some("US-PG-13"), Some("G")],
            },
        )
        .unwrap();
    assert_eq!(
        page2.current(&g, &grant, a).unwrap(),
        (3, None, &[0, 2][..])
    );
    for (start, expected, total, ratings) in [
        (0, -1, 3, &[][..]),
        (2, 5, 6, &[None][..]),
        (0, -1, 0, &[Some("R")][..]),
    ] {
        assert!(matches!(
            g.page(
                &grant,
                a,
                RawPage {
                    offset: start,
                    expected_total: expected,
                    total,
                    ratings
                }
            ),
            Err(PolicyError::InvalidPage)
        ));
    }
    let too_long = "Z".repeat(257);
    for val in [&too_long[..], "PG\u{0}"] {
        assert!(g
            .page(
                &grant,
                a,
                RawPage {
                    offset: 0,
                    expected_total: -1,
                    total: 1,
                    ratings: &[Some(val)]
                }
            )
            .is_err());
    }
    replace(&mut g, profile(&flags, true, 12, false));
    let grant = g.authorize(id(1), a).unwrap();
    let p = g
        .page(
            &grant,
            a,
            RawPage {
                offset: 0,
                expected_total: -1,
                total: 3,
                ratings: &[Some("PG-13"), Some("unclassified"), None],
            },
        )
        .unwrap();
    assert_eq!(p.current(&g, &grant, a).unwrap(), (3, None, &[1, 2][..]));
}

#[test]
fn cap_reaches_real_account_route_for_both_providers_without_io() {
    let mut g = PolicyGate::default();
    for (name, provider, auth) in [
        ("emby", Provider::Emby, Auth::EmbyApi),
        ("jellyfin", Provider::Jellyfin, Auth::JellyfinApi),
    ] {
        let a = binding(20, provider);
        let flags = [src(a, false)];
        let def = ProviderRouteV1::validate(name, &["primary"], None).unwrap();
        let ep = Endpoint::new(
            &def,
            "00000000000000000000000000000014",
            "primary",
            "/synthetic",
        )
        .unwrap();
        let scope = "a".repeat(64);
        let account = ep.account(&scope, "owned-user").unwrap();
        for (age, enabled, want) in [
            (7, true, Some("G")),
            (12, true, Some("PG")),
            (16, true, Some("PG-13")),
            (12, false, None),
        ] {
            replace(&mut g, profile(&flags, enabled, age, true));
            let grant = g.authorize(id(1), a).unwrap();
            let cap = g.server_cap(&grant, a).unwrap();
            assert_eq!(cap, want);
            let plan = account.items("owned-library", 2, cap).unwrap();
            let wire = plan.check(&account).unwrap();
            assert_eq!(wire.auth, auth);
            assert!(wire.target.contains("StartIndex=2&Limit=100"));
            match want {
                Some(x) => assert!(wire.target.ends_with(&format!("&MaxOfficialRating={x}"))),
                None => assert!(!wire.target.contains("MaxOfficialRating")),
            }
        }
        replace(&mut g, profile(&[src(a, true)], false, 12, true));
        assert!(g.authorize(id(1), a).is_ok());
        replace(&mut g, profile(&[src(a, true)], true, 12, true));
        assert!(g.authorize(id(1), a).is_err());
    }
}
