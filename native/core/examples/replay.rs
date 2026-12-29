//! Adapter for tests/replay.py's synthetic, whitespace-free fixture IDs only.
//! No production parser, persistence, decoder, or real accounts.
use std::{collections::BTreeMap, io::read_to_string};
use viora_core::{
    progress::{Event, PendingStops, Sessions, Stop},
    report_times, resume_ms, seek_ms,
    sources::{rank, Order, Source},
    ServerProgress,
};

fn value(s: &str) -> Option<u64> {
    (s != "-").then(|| s.parse().expect("invalid nonnegative ms"))
}

fn main() {
    let input = read_to_string(std::io::stdin()).unwrap();
    let mut sessions = Sessions::default();
    let mut opened = BTreeMap::new();
    let mut reports = PendingStops::default();
    let mut sending = BTreeMap::new();
    let mut revisions = BTreeMap::new();
    let emit = |stop: Stop, (item, source): (&str, &str)| {
        println!(
            "stop {} {item} {source} {} {}",
            stop.generation, stop.position_ms, stop.ended
        );
    };
    for line in input.lines() {
        let row: Vec<_> = line.split_whitespace().collect();
        match row.as_slice() {
            ["rank", order, pinned, preferred, rows @ ..] if rows.len() % 4 == 0 => {
                let mut rows: Vec<_> = rows
                    .as_chunks::<4>()
                    .0
                    .iter()
                    .map(|s| Source {
                        server: s[0],
                        account: "user",
                        item: "episode",
                        version: "source",
                        latency_ms: Some(s[1].parse().unwrap()),
                        quality: s[2].parse().unwrap(),
                        bitrate: s[3].parse().unwrap(),
                    })
                    .collect();
                let order = match *order {
                    "speed" => Order::Speed,
                    "quality" => Order::Quality,
                    "server" => Order::Server { pinned },
                    _ => panic!("invalid policy"),
                };
                rank(&mut rows, order, (*preferred != "-").then_some(*preferred)).unwrap();
                println!(
                    "rank {}",
                    rows.iter().map(|r| r.server).collect::<Vec<_>>().join(" ")
                );
            }
            ["resume", resume, start, carried, fresh, played, at] => {
                let record = value(fresh).map(|position_ms| ServerProgress {
                    position_ms,
                    played: *played == "1",
                    at_ms: value(at),
                });
                println!(
                    "resume {}",
                    resume_ms(
                        value(start).unwrap(),
                        *resume == "1",
                        value(carried),
                        record
                    )
                );
            }
            ["seekwire", base, delta, duration] => {
                let ms = seek_ms(
                    base.parse().unwrap(),
                    delta.parse().unwrap(),
                    duration.parse().unwrap(),
                );
                let times = report_times(ms as u64).unwrap();
                println!(
                    "wire {ms} {} {} {}",
                    times.emby_jellyfin_ticks, times.plex_ms, times.fnos_seconds
                );
            }
            ["open", generation, item, source, position] => {
                let (id, stop) = sessions.open(value(position).unwrap()).unwrap();
                assert_eq!(id, value(generation).unwrap());
                if let Some(s) = stop {
                    let key = opened[&s.generation];
                    emit(s, key);
                }
                opened.insert(id, (*item, *source));
            }
            ["put", scope, item, revision, position] => {
                reports.put(scope, item, value(position).unwrap()).unwrap();
                revisions.insert((*scope, *item), *revision);
            }
            ["begin", scope, item, revision] => {
                assert_eq!(revisions[&(*scope, *item)], *revision);
                let ticket = reports.begin(scope, item).unwrap();
                assert!(sending.insert((*scope, *item, *revision), ticket).is_none());
            }
            [action @ ("ack" | "timeout"), scope, item, revision] => {
                let ticket = sending.remove(&(*scope, *item, *revision)).unwrap();
                if *action == "ack" {
                    reports.acknowledge(ticket);
                }
            }
            [action, generation, args @ ..] => {
                let event = match (*action, args) {
                    ("playing", []) => Event::Playing,
                    ("stop", []) => Event::Stop,
                    ("sample", [ms]) => Event::Sample(value(ms).unwrap()),
                    ("seek", [ms]) => Event::Seek(value(ms).unwrap()),
                    ("ended", [ms]) => Event::Ended {
                        duration_ms: value(ms).unwrap(),
                    },
                    _ => panic!("unexpected fixture command"),
                };
                if let Some(s) = sessions.apply(value(generation).unwrap(), event) {
                    let key = opened[&s.generation];
                    emit(s, key);
                }
            }
            _ => panic!("malformed fixture command"),
        }
    }
    assert!(sending.is_empty());
    for (scope, item, position) in reports.pending() {
        println!(
            "pending {scope} {item} {} {position}",
            revisions[&(scope, item)]
        );
    }
}
