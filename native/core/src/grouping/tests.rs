use super::*;
use std::{hint::black_box, time::Instant};

fn sample<'a>(item: &'a str, name: &'a str, tmdb: Option<&'a str>) -> Title<'a> {
    Title {
        scope: "a",
        item,
        kind: Kind::Movie,
        normalized: name,
        year: Some(2020),
        ids: [tmdb, None, None],
    }
}

#[test]
fn late_alias_and_duplicate_preserve_kind_and_arrival_order() {
    let mut items = [
        sample("0", "A", Some("1")),
        sample("1", "B", None),
        sample("2", "A", Some("2")),
        sample("2", "A", Some("2")),
        Title {
            kind: Kind::Series,
            ..sample("3", "A", Some("2"))
        },
        Title {
            year: Some(2022),
            ..sample("4", "B", None)
        },
    ];
    for item in &mut items[..5] {
        item.ids[1] = Some("i");
    }
    assert_eq!(
        group_titles(&items).unwrap(),
        [vec![0, 1, 2], vec![4], vec![5]]
    );
    items[0].ids[0] = Some(" ");
    assert!(group_titles(&items).is_err());
}

#[test]
fn complete_id_path_matches_alias_path_on_duplicates_across_scopes() {
    let ids: Vec<_> = (0..33).map(|i| i.to_string()).collect();
    let mut seed = 1729_u32;
    let mut pick = |n| {
        seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
        (seed as usize >> 9) % n
    };
    for _ in 0..500 {
        let rows: Vec<_> = (0..48)
            .map(|_| Title {
                kind: if pick(2) == 0 {
                    Kind::Movie
                } else {
                    Kind::Series
                },
                scope: &ids[pick(4)],
                ids: [Some(&ids[pick(8)]), Some(&ids[pick(4)]), None],
                ..sample(&ids[pick(6)], &ids[pick(5)], None)
            })
            .collect();
        assert_eq!(group_titles(&rows).unwrap(), group_by_alias(&rows, true));
    }
}

// Always recompute from unchanged, already-normalized rows. Compare both
// algorithms in Rust, not a Dart runtime or the real UI/network/codec.
#[test]
#[ignore = "timings require --release --ignored --nocapture"]
fn benchmark_grouping() {
    for (n, repeated, gaps) in [
        (420, false, false),
        (420, true, true),
        (420, true, false),
        (10_000, true, false),
    ] {
        let ids: Vec<_> = (0..n).map(|i| i.to_string()).collect();
        let rows: Vec<_> = ids
            .iter()
            .enumerate()
            .map(|(i, id)| {
                sample(
                    id,
                    if repeated { "same" } else { id },
                    if gaps && i % 7 == 0 { None } else { Some(id) },
                )
            })
            .collect();
        assert_eq!(group_by_alias(&rows, true), group_titles(&rows).unwrap());
        let mut samples = [[0u128; 11]; 2];
        for round in 0..11 {
            for variant in [round % 2, 1 - round % 2] {
                let now = Instant::now();
                if variant == 0 {
                    black_box(group_by_alias(&rows, true));
                } else {
                    black_box(group_titles(&rows).unwrap());
                }
                samples[variant][round] = now.elapsed().as_nanos();
            }
        }
        for results in &mut samples {
            results.sort();
        }
        let [old, new] = samples;
        eprintln!(
            "n={n} repeated={repeated} gaps={gaps} p50_ns={} -> {} ({:.2}x), p95_ns={} -> {}",
            old[5],
            new[5],
            old[5] as f64 / new[5] as f64,
            old[10],
            new[10]
        );
    }
}
