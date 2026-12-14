use std::sync::{Arc, Barrier, Mutex};
use std::thread;
use viora_core::{
    progress::{Event, PendingStops, Sessions},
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
                barrier.wait();
                barrier.wait(); // wait for replacement without holding lock
                assert_eq!(ticket.position_ms(), 420);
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
