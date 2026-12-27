//! Rough timings of the local hot paths on a 16-server, 50k-title index.
//! `cargo run --release --example bench`
use std::collections::HashMap;
use std::time::Instant;

use viora_engine::index::{group_titles, replace_for_test, ServerItem};
use viora_engine::models::{ItemKind, MediaItem};
use viora_engine::net::random_hex;
use viora_engine::store::Store;

const WORDS: &[&str] = &[
    "时光",
    "代理人",
    "流浪",
    "地球",
    "漫长的",
    "季节",
    "Iron",
    "Man",
    "星际",
    "穿越",
    "長安",
    "十二時辰",
    "The",
    "Office",
    "重庆",
    "银行",
];

fn item(i: usize) -> MediaItem {
    let name = format!("{}{}{}", WORDS[i % 16], WORDS[(i / 16) % 16], i % 997);
    MediaItem {
        id: format!("i{i}"),
        name,
        original_title: None,
        kind: if i.is_multiple_of(3) {
            ItemKind::Series
        } else {
            ItemKind::Movie
        },
        year: Some(1990 + (i % 35) as i32),
        genres: vec!["剧情".into()],
        overview: Some("简介".repeat(40)),
        tmdb_id: i.is_multiple_of(2).then(|| format!("{}", i % 20000)),
        imdb_id: None,
        tvdb_id: None,
        added_ms: Some(i as i64),
        runtime_ms: Some(5_400_000),
        community_rating: Some(7.5),
        official_rating: None,
        primary_image_tag: Some("tag".into()),
        backdrop_image_tag: None,
        user_data: None,
        series_id: None,
        series_name: None,
        season_id: None,
        season_number: None,
        episode_number: None,
        child_count: None,
        premiere_ms: None,
        logo_image_tag: None,
    }
}

fn time<T>(label: &str, f: impl FnOnce() -> T) -> T {
    let t = Instant::now();
    let out = f();
    println!(
        "{label:<40} {:>10.2} ms",
        t.elapsed().as_secs_f64() * 1000.0
    );
    out
}

// Run the same driver against both revisions. Include normalization, grouping
// and result construction. Input generation and correctness checks are untimed.
fn stress() {
    for (n, repeated, gaps) in [(420, false, true), (420, true, false), (10000, true, false)] {
        let rows = (0..n)
            .map(|i| {
                let mut it = item(i);
                it.kind = ItemKind::Movie;
                it.name = if repeated {
                    "同名".into()
                } else {
                    format!("片名{i}")
                };
                it.tmdb_id = (!gaps || i % 7 != 0).then(|| i.to_string());
                ServerItem {
                    server_id: format!("s{}", i % 16),
                    item: it,
                }
            })
            .collect();
        let start = Instant::now();
        let titles = group_titles(rows);
        let ns = start.elapsed().as_nanos();
        assert_eq!(titles.len(), n);
        for (i, group) in titles.iter().enumerate() {
            assert_eq!(group.copies.len(), 1);
            assert_eq!(group.copies[0].item.id, format!("i{i}"));
        }
        println!("group_{n}_repeated_{repeated} {ns}");
    }
    let long = "長".repeat(20_000);
    let start = Instant::now();
    let pinyin = viora_engine::title::title_pinyin(&long);
    let ns = start.elapsed().as_nanos();
    assert_eq!(pinyin.split(' ').count(), 16);
    println!("pinyin_20000 {ns}");
}

fn main() {
    if std::env::args().any(|a| a == "--stress") {
        return stress();
    }
    let disk = std::env::args().any(|arg| arg == "--disk-search");
    let path = std::env::temp_dir().join(format!("viora-bench-{}.db", random_hex(2)));
    let open = || Store::open(path.to_str().unwrap().into()).unwrap();
    let mut store = if disk {
        open()
    } else {
        Store::in_memory().unwrap()
    };
    let servers: HashMap<String, String> = (0..16)
        .map(|s| (format!("s{s}"), format!("a{s}")))
        .collect();
    store.bind_index_accounts(servers.clone()).unwrap();
    let all: Vec<MediaItem> = (0..50_000).map(item).collect();
    time("index 16 servers x 3125 titles", || {
        for (s, chunk) in all.chunks(3125).enumerate() {
            assert!(replace_for_test(
                &store,
                &format!("s{s}"),
                &format!("a{s}"),
                chunk
            ));
        }
    });
    if disk {
        // Close the last connection to checkpoint the WAL before measuring.
        drop(store);
        println!("bytes {}", path.metadata().unwrap().len());
        store = open();
    } else if std::env::args().any(|arg| arg == "--bind") {
        // Preparing servers on Home/Search repeatedly binds the same accounts.
        for _ in 0..101 {
            let input = servers.clone();
            let start = Instant::now();
            store.bind_index_accounts(input).unwrap();
            println!("bind {}", start.elapsed().as_nanos());
        }
        for id in servers.into_keys() {
            assert_eq!(store.index_count(id).unwrap(), 3125);
        }
        return;
    }
    let queries = ["sg", "时光", "zhongqing", "ironman", "x"];
    // Emit every sample for paired revision comparisons. Verify the *ordered*
    // copies after timing each search, including the last item at the limit.
    if disk || std::env::args().any(|arg| arg == "--search") {
        let limit = if disk { 100 } else { 1000 };
        let visible = std::env::args()
            .any(|a| a == "--visible")
            .then(|| servers.into_keys().collect::<Vec<_>>());
        for q in queries.into_iter().chain(disk.then_some("nomatch")) {
            let mut reference = None;
            for _ in 0..11 {
                let start = Instant::now();
                let result = match &visible {
                    Some(ids) => store.search_index_for(q.into(), limit, ids.clone()),
                    None => store.search_index(q.into(), limit),
                }
                .unwrap();
                let elapsed = start.elapsed().as_nanos();
                let ids: Vec<Vec<_>> = result
                    .iter()
                    .map(|group| {
                        group
                            .copies
                            .iter()
                            .map(|c| format!("{}/{}", c.server_id, c.item.id))
                            .collect()
                    })
                    .collect();
                if let Some(expected) = &reference {
                    assert_eq!(expected, &ids);
                } else {
                    println!("result {q} {ids:?}");
                    reference = Some(ids);
                }
                println!("search {q} {elapsed}");
            }
        }
        if disk {
            drop(store);
            std::fs::remove_file(path).unwrap();
        }
        return;
    }
    for q in queries {
        let r = time(&format!("search {q:?}"), || {
            store.search_index(q.into(), 1000).unwrap()
        });
        println!("    -> {} titles", r.len());
    }
    time("latest 24", || store.index_latest(24).unwrap());
    let rows: Vec<ServerItem> = all
        .iter()
        .take(20_000)
        .enumerate()
        .map(|(i, it)| ServerItem {
            server_id: format!("s{}", i % 16),
            item: it.clone(),
        })
        .collect();
    let g = time("group 20000 items", || group_titles(rows));
    println!("    -> {} titles", g.len());
    let probe = all[4].clone();
    time("matches x100", || {
        for _ in 0..100 {
            store.index_matches(probe.clone()).unwrap();
        }
    });
}
