use super::*;
use std::ptr;

fn encoded(ratings: &[Option<&str>]) -> Vec<u8> {
    let mut out = Vec::new();
    for x in ratings {
        out.extend_from_slice(&x.map_or(u16::MAX, |s| s.len() as u16).to_le_bytes());
        if let Some(s) = x {
            out.extend_from_slice(s.as_bytes());
        }
    }
    out
}

#[test]
fn restricted_targets_are_exact_and_never_downgrade() {
    for (provider, base) in [(1, "/p/emby"), (2, "/p")] {
        for (age, cap) in [(7, "G"), (12, "PG"), (16, "PG-13")] {
            let mut out = [0xcc; 1026];
            let n = unsafe {
                viora_restricted_items_target_v1(
                    1,
                    provider,
                    b"/p".as_ptr(),
                    2,
                    b"u".as_ptr(),
                    1,
                    b"a &b".as_ptr(),
                    4,
                    2,
                    age,
                    out.as_mut_ptr().add(1),
                    1024,
                )
            };
            assert!(n > 0);
            let text = std::str::from_utf8(&out[1..1 + n as usize]).unwrap();
            assert!(text.starts_with(&format!("{base}/Users/u/Items?ParentId=a%20%26b&")));
            assert!(
                text.contains("&StartIndex=2&Limit=100&")
                    && text.ends_with(&format!("&MaxOfficialRating={cap}"))
            );
            assert_eq!(text.matches("MaxOfficialRating=").count(), 1);
            assert_eq!((out[0], out[1025]), (0xcc, 0xcc));
        }
    }
    for (version, age, provider, capacity, code) in [
        (0, 12, 1, 32, -1),
        (1, 0, 1, 32, -1),
        (1, 7, 3, 32, -1),
        (1, 7, 1, 4, -2),
    ] {
        let mut buf = [0x7b; 34];
        assert_eq!(
            unsafe {
                viora_restricted_items_target_v1(
                    version,
                    provider,
                    ptr::null(),
                    0,
                    b"u".as_ptr(),
                    1,
                    b"l".as_ptr(),
                    1,
                    0,
                    age,
                    buf.as_mut_ptr().add(1),
                    capacity,
                )
            },
            code
        );
        assert!(buf[1..=capacity as usize].iter().all(|v| *v == 0));
        assert_eq!(buf[0], 0x7b);
        assert_eq!(buf[1 + capacity as usize], 0x7b);
    }
}

#[test]
fn restricted_raw_cursor_is_independent_of_visible_rows() {
    let a = page(12, 1, 0, -1, 5, 2, &encoded(&[Some("R"), None])).unwrap();
    assert_eq!(a[0..4], 1u32.to_le_bytes());
    assert_eq!(a[4..8], 2i32.to_le_bytes());
    assert_eq!(a[8..], [0; 16]);
    let b = page(
        12,
        1,
        2,
        5,
        5,
        3,
        &encoded(&[Some(" pG "), Some("US-PG-13"), Some("G")]),
    )
    .unwrap();
    assert_eq!(b[4..8], (-1i32).to_le_bytes());
    assert_eq!(b[8], 5);
    assert_eq!(
        page(12, 1, 0, -1, 0, 0, &[]).unwrap()[4..8],
        (-1i32).to_le_bytes()
    );
    for (s, e, t, n) in [
        (1, -1, 2, 1),
        (2, 5, 6, 1),
        (1, 5, 5, 0),
        (2, 2, 2, 1),
        (0, -1, 100001, 1),
        (0, -1, 1, 0),
        (0, -1, 101, 101),
    ] {
        assert!(page(12, 1, s, e, t, n, &encoded(&vec![None; n as usize])).is_none());
    }
}
#[test]
fn restricted_ratings_keep_unknown_separate_from_malformed() {
    let raw = encoded(&[
        None,
        Some(" "),
        Some("nR"),
        Some("not classified"),
        Some("DE-16"),
        Some("fsk-12"),
        Some("JP-r18+"),
        Some("TV-y7-fv"),
    ]);
    assert_eq!(page(12, 1, 0, -1, 8, 8, &raw).unwrap()[8], 0b10100000);
    assert_eq!(page(12, 0, 0, -1, 8, 8, &raw).unwrap()[8], 0b10100111);
    for s in ["rating2of18", "PG\u{0}", "123", "DE-17/6"] {
        assert!(page(12, 0, 0, -1, 1, 1, &encoded(&[Some(s)])).is_none());
    }
    let max = "x".repeat(256);
    assert!(page(7, 1, 0, -1, 1, 1, &encoded(&[Some(&max)])).is_some());
    let raw = encoded(&vec![Some("G"); 100]);
    let full = page(7, 1, 0, -1, 100, 100, &raw).unwrap();
    assert_eq!(full[8..16], u64::MAX.to_le_bytes());
    assert_eq!(full[16..24], ((1u64 << 36) - 1).to_le_bytes());
}
#[test]
fn explicit_unrated_is_not_unknown_or_decorated() {
    let rows = encoded(&[
        None,
        Some("   "),
        Some(" nr "),
        Some("UnRaTeD"),
        Some("not rated"),
        Some("TV-MA-L"),
        Some("R RESTRICTED"),
        Some("未识别"),
        Some("ＮＲ"),
        Some("N R"),
        Some("XX-G"),
        Some("ｇ"),
        Some("N\u{200b}R"),
        Some("\u{a0}"),
        Some("uS-g"),
        Some("GB-PG"),
        Some("jp-R18+"),
        Some("DE-16"),
        Some("NOTRATED"),
        Some("US-TV-MA-L"),
        Some("JP-M"),
        Some("DE-M"),
        Some("GB-M"),
        Some("US-M"),
        Some("M"),
        Some("DE-FSK-6"),
        Some("JP-PG12"),
    ]);
    for block in [0, 1] {
        let result = page(12, block, 0, -1, 27, 27, &rows).unwrap();
        let bits = u64::from_le_bytes(result[8..16].try_into().unwrap());
        assert_eq!(
            bits,
            (1 << 14)
                | (1 << 15)
                | (1 << 25)
                | (1 << 26)
                | if block == 0 { (1 << 18) | 31 } else { 0 }
        );
        assert_eq!(result[4..8], (-1i32).to_le_bytes());
        let names = encoded(&[
            Some("M"),
            Some("JP-M"),
            Some("DE-M"),
            Some("GB-M"),
            Some("US-M"),
            Some("XX-M"),
        ]);
        assert_eq!(page(16, block, 0, -1, 6, 6, &names).unwrap()[8..], [0; 16]);
        for mixed in ["PG-13 / R", "TV-MA 2", "Ｇ７", "rating2of18", "XX-2G"] {
            assert!(page(12, block, 0, -1, 1, 1, &encoded(&[Some(mixed)])).is_none());
        }
    }
}

#[test]
fn restricted_page_abi_failures_erase_stale_results_not_canaries() {
    for (v, a, block, n, payload) in [
        (2, 12, 1, 0, vec![]),
        (1, 8, 1, 0, vec![]),
        (1, 7, 2, 0, vec![]),
        (1, 7, 0, 1, vec![1, 0, 0xff]),
        (1, 7, 0, 1, vec![0xff, 0xff, 0]),
        (1, 7, 1, 1, vec![1]),
        (1, 7, 0, 1, vec![1, 1]),
        (1, 7, 1, 101, vec![]),
    ] {
        let mut out = [0xac; 26];
        let res = unsafe {
            viora_restricted_page_v1(
                v,
                a,
                block,
                0,
                -1,
                n,
                n,
                payload.as_ptr(),
                payload.len() as u32,
                out.as_mut_ptr().add(1),
                24,
            )
        };
        assert_eq!(res, -1);
        assert_eq!(out[1..25], [0; 24]);
        assert_eq!((out[0], out[25]), (0xac, 0xac));
    }
    for cap in [1, 23, 25] {
        let mut out = [0xaa; 27];
        assert_eq!(
            unsafe {
                viora_restricted_page_v1(
                    1,
                    7,
                    0,
                    0,
                    -1,
                    0,
                    0,
                    ptr::null(),
                    0,
                    out.as_mut_ptr().add(1),
                    cap,
                )
            },
            -2
        );
        let cleared = cap.min(24) as usize;
        assert_eq!(out[0], 0xaa);
        assert_eq!(out[cleared + 1], 0xaa);
        assert!(out[1..=cleared].iter().all(|x| *x == 0));
    }
    assert_eq!(
        unsafe {
            viora_restricted_page_v1(1, 7, 0, 0, -1, 0, 0, ptr::null(), 0, ptr::null_mut(), 0)
        },
        -2
    );
}
