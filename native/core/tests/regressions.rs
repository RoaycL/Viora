use std::sync::{Arc, Barrier, Mutex};
use std::thread;
use viora_core::{
    playback_buffer_bytes,
    progress::{Event, PendingStops, Sessions, StopReadback},
    report_times, resume_ms, seek_ms,
    sources::{rank, Order, Source},
    ServerProgress,
};

#[test]
fn unstable_rtt_near_max_does_not_wrap_or_use_arrival_order() {
    let sample = Source {
        account: "u",
        server: "A",
        item: "07",
        version: "x",
        quality: 1,
        bitrate: 5,
        latency_ms: Some(u32::MAX - 80),
    };
    let mut options = [
        Source {
            server: "C",
            quality: 3,
            latency_ms: None,
            ..sample
        },
        Source {
            server: "B",
            quality: 2,
            latency_ms: Some(u32::MAX),
            ..sample
        },
        sample,
    ];
    rank(&mut options, Order::Speed, None).unwrap();
    assert_eq!(options.map(|s| s.server), ["B", "A", "C"]);
    options[0] = sample;
    assert!(rank(&mut options, Order::Speed, None).is_err());
    assert_eq!(options.map(|s| s.server), ["A", "A", "C"]);
    options[0].account = "u2";
    rank(&mut options, Order::Speed, None).unwrap();
    assert_eq!(options[0].account, "u");
}

#[test]
fn newer_server_rewind_wins_but_ties_and_timeouts_keep_the_carried_position() {
    let record = |time| {
        Some(ServerProgress {
            position_ms: 10,
            played: false,
            at_ms: time,
        })
    };
    for time in [Some(8), Some(9), None] {
        assert_eq!(resume_ms(500, true, Some(9), record(time)), 500);
    }
    assert_eq!(resume_ms(500, true, Some(9), None), 500);
    assert_eq!(resume_ms(500, true, Some(9), record(Some(10))), 10);
    assert_eq!(resume_ms(0, false, None, record(Some(10))), 0);
}

#[test]
fn closing_twice_and_reopening_never_resend_the_previous_stop() {
    let mut sessions = Sessions::default();
    let (failed, _) = sessions.open(75).unwrap();
    assert_eq!(sessions.apply(failed, Event::Stop), None);
    let (one, stop) = sessions.open(10).unwrap();
    assert_eq!(stop, None);
    sessions.apply(one, Event::Playing);
    sessions.apply(one, Event::Sample(0));
    assert_eq!(sessions.apply(one, Event::Stop).unwrap().position_ms, 10);
    let (two, stop) = sessions.open(70).unwrap();
    assert_eq!(stop, None);
    sessions.apply(two, Event::Playing);
    for event in [
        Event::Playing,
        Event::Sample(200),
        Event::Seek(200),
        Event::Stop,
        Event::Ended { duration_ms: 500 },
    ] {
        assert_eq!(sessions.apply(one, event), None);
    }
    sessions.apply(two, Event::Seek(0));
    let (three, stop) = sessions.open(12).unwrap();
    assert_eq!(stop.unwrap().position_ms, 0);
    sessions.apply(three, Event::Playing);
    let done = Event::Ended { duration_ms: 400 };
    assert!(sessions.apply(three, done).unwrap().ended);
    assert_eq!(sessions.apply(three, done), None);
    assert_eq!(sessions.open(0).unwrap().1, None);
}

#[test]
fn short_clips_never_seek_negative_and_tick_overflow_cannot_be_reported() {
    assert_eq!(seek_ms(500, 1_000, 850), 0);
    assert_eq!(seek_ms(500, 350, 850), 850);
    assert_eq!(seek_ms(1, i64::MIN, -1), 0);
    assert_eq!(seek_ms(i64::MAX, 1, -1), i64::MAX);
    let boundary = i64::MAX as u64 / 10_000;
    assert!(report_times(boundary).is_ok());
    assert!(report_times(boundary + 1).is_err());
    assert!(report_times(u64::MAX).is_err());
}

#[test]
fn old_concurrent_acks_cannot_drop_even_an_identical_replacement_or_another_account() {
    const N: usize = 12;
    let pending = Mutex::new(PendingStops::default());
    let barrier = Arc::new(Barrier::new(N + 1));
    let put = |scope: &str, item: &str, ms| pending.lock().unwrap().put(scope, item, ms).unwrap();
    put("s/user", "07", 420);
    thread::scope(|threads| {
        for _ in 0..N {
            let barrier = barrier.clone();
            let queue = &pending;
            threads.spawn(move || {
                let ticket = queue.lock().unwrap().begin("s/user", "07").unwrap();
                let ambiguous = queue.lock().unwrap().begin("s/user", "07").unwrap();
                barrier.wait();
                barrier.wait(); // wait for replacement without holding lock
                assert_eq!(ticket.position_ms(), 420);
                assert_eq!(
                    queue.lock().unwrap().observe_emby_stop(
                        ambiguous,
                        "s/user",
                        "07",
                        Some(4_200_000)
                    ),
                    StopReadback::NotCurrent
                );
                assert!(!queue.lock().unwrap().acknowledge(ticket));
            });
        }
        barrier.wait();
        put("s/user", "07", 123);
        put("s/user", "07", 420);
        put("s", "user/07", 24);
        barrier.wait();
    });
    let mut queue = pending.into_inner().unwrap();
    drop(queue.begin("s/user", "07").unwrap()); // timeout
    assert_eq!(queue.pending().count(), 2);
    let latest = queue.begin("s/user", "07").unwrap();
    assert!(queue.acknowledge(latest));
    assert_eq!(queue.pending().collect::<Vec<_>>(), [("s", "user/07", 24)]);
}

#[test]
fn unknown_stop_readback_is_exact_evidence_not_an_ack() {
    use StopReadback as R;
    let mut queue = PendingStops::default();
    let max_ms = i64::MAX as u64 / 10_000;
    for (ms, ticks, expected) in [
        (0, None, R::Unavailable),
        (0, Some(-1), R::InvalidObservedTicks),
        (0, Some(0), R::SamePosition),
        (42, Some(420_001), R::DifferentPosition),
        (42, Some(0), R::DifferentPosition),
        (max_ms, Some(max_ms as i64 * 10_000), R::SamePosition),
        (max_ms + 1, Some(0), R::UnencodablePosition),
        (u64::MAX, Some(0), R::UnencodablePosition),
    ] {
        queue.put("a", "07", ms).unwrap();
        let ticket = queue.begin("a", "07").unwrap();
        assert_eq!(queue.observe_emby_stop(ticket, "a", "07", ticks), expected);
        assert_eq!(queue.pending().collect::<Vec<_>>(), [("a", "07", ms)]);
    }
}

#[test]
fn readback_cannot_cross_accounts_items_queues_or_a_confirmed_write() {
    let mut queue = PendingStops::default();
    queue.put("s/user", "07", 1).unwrap();
    let snapshot = |queue: &PendingStops| queue.begin("s/user", "07").unwrap();
    for (scope, item) in [("s", "user/07"), ("s/User", "07"), ("s/user", "7")] {
        assert_eq!(
            queue.observe_emby_stop(snapshot(&queue), scope, item, Some(10_000)),
            StopReadback::WrongOwner
        );
    }
    let mut other = PendingStops::default();
    other.put("s/user", "07", 1).unwrap();
    assert_eq!(
        queue.observe_emby_stop(snapshot(&other), "s/user", "07", Some(10_000)),
        StopReadback::NotCurrent
    );
    let delayed = snapshot(&queue);
    assert!(queue.acknowledge(snapshot(&queue)));
    assert_eq!(
        queue.observe_emby_stop(delayed, "s/user", "07", Some(10_000)),
        StopReadback::NotCurrent
    );
    assert_eq!(queue.pending().count(), 0);
    assert_eq!(other.pending().count(), 1);
}

#[test]
fn playback_preload_distinguishes_unknown_ram_from_a_low_memory_tv() {
    const MIB: i64 = 1 << 20;
    let target = |ram, low, tv| playback_buffer_bytes(256, 512 * MIB, ram, low, tv);
    assert_eq!(target(0, false, true), Some(128 << 20));
    assert_eq!(target(2560 * MIB, false, true), Some(96 << 20));
    assert_eq!(target(2560 * MIB + 1, false, true), Some(128 << 20));
    assert_eq!(target(4096 * MIB, true, false), Some(96 << 20));
    assert_eq!(target(4096 * MIB, false, false), Some(214_748_364));
    // Preserve the configured value when it is lower than both device caps.
    assert_eq!(
        playback_buffer_bytes(64, 512 * MIB, 0, true, true),
        Some(64 << 20)
    );
}

#[test]
fn playback_target_clamps_after_wide_arithmetic_and_rejects_invalid_config() {
    assert_eq!(
        playback_buffer_bytes(2048, i64::MAX, 0, false, true),
        Some(i32::MAX)
    );
    assert_eq!(
        playback_buffer_bytes(512, 96 << 20, 0, false, true),
        Some(32 << 20)
    );
    for (mib, heap, ram) in [(128, 1, 0), (i32::MAX, 1, 0), (64, 0, 0), (64, 1, -1)] {
        assert_eq!(playback_buffer_bytes(mib, heap, ram, false, true), None);
    }
}

#[test]
fn explicit_server_wins_and_memory_is_used_if_that_server_is_unavailable() {
    let make = |server, quality| Source {
        account: "user",
        item: "film",
        version: "video",
        server,
        latency_ms: None,
        quality,
        bitrate: 0,
    };
    let mut sources = [make("last", 2), make("highest", 3), make("pinned", 1)];
    let order = Order::Server { pinned: "pinned" };
    rank(&mut sources, order, Some("last")).unwrap();
    assert_eq!(sources.map(|s| s.server), ["pinned", "last", "highest"]);
    let mut online = [sources[2], sources[1]];
    rank(&mut online, order, Some("last")).unwrap();
    assert_eq!(online.map(|s| s.server), ["last", "highest"]);
}
