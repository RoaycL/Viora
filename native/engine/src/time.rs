//! ISO-8601 ↔ epoch milliseconds, std only. Servers and the stable app
//! write `2024-01-02T03:04:05.1234567Z`, with an offset, or local (no offset).

fn days_from_civil(y: i64, m: i64, d: i64) -> i64 {
    let y = if m <= 2 { y - 1 } else { y };
    let era = y.div_euclid(400);
    let yoe = y - era * 400;
    let doy = (153 * ((m + 9) % 12) + 2) / 5 + d - 1;
    era * 146_097 + yoe * 365 + yoe / 4 - yoe / 100 + doy - 719_468
}

fn civil_from_days(z: i64) -> (i64, i64, i64) {
    let z = z + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    (yoe + era * 400 + i64::from(m <= 2), m, d)
}

fn days_in_month(y: i64, m: i64) -> i64 {
    days_from_civil(
        if m == 12 { y + 1 } else { y },
        if m == 12 { 1 } else { m + 1 },
        1,
    ) - days_from_civil(y, m, 1)
}

/// Milliseconds since the epoch. No offset is taken as UTC (the stable
/// app's local times only order "last opened"). Impossible dates are None.
pub fn parse_iso_ms(s: &str) -> Option<i64> {
    let s = s.trim();
    let num = |a: usize, b: usize| {
        s.get(a..b)
            .filter(|t| t.bytes().all(|c| c.is_ascii_digit()))?
            .parse::<i64>()
            .ok()
    };
    if s.get(4..5)? != "-" || s.get(7..8)? != "-" || !matches!(s.get(10..11)?, "T" | "t" | " ") {
        return None;
    }
    if s.get(13..14)? != ":" || s.get(16..17)? != ":" {
        return None;
    }
    let (y, mo, d) = (num(0, 4)?, num(5, 7)?, num(8, 10)?);
    let (h, mi, sec) = (num(11, 13)?, num(14, 16)?, num(17, 19)?);
    if !(1..=12).contains(&mo) || d < 1 || d > days_in_month(y, mo) || h > 23 || mi > 59 || sec > 59
    {
        return None;
    }
    let mut rest = s.get(19..)?;
    let mut ms = 0;
    if let Some(frac) = rest.strip_prefix('.') {
        let digits = frac.bytes().take_while(u8::is_ascii_digit).count();
        if digits == 0 {
            return None;
        }
        ms = frac[..digits.min(3)].parse::<i64>().ok()? * 10_i64.pow(3 - digits.min(3) as u32);
        rest = &frac[digits..];
    }
    let offset_min = match rest.as_bytes() {
        [] | [b'Z' | b'z'] => 0,
        [sign @ (b'+' | b'-'), h1, h2, b':', m1, m2] => {
            let two = |a: u8, b: u8| -> Option<i64> {
                (a.is_ascii_digit() && b.is_ascii_digit())
                    .then(|| i64::from(a - b'0') * 10 + i64::from(b - b'0'))
            };
            let (hours, minutes) = (two(*h1, *h2)?, two(*m1, *m2)?);
            if hours > 23 || minutes > 59 {
                return None;
            }
            let v = hours * 60 + minutes;
            if *sign == b'-' {
                -v
            } else {
                v
            }
        }
        _ => return None,
    };
    Some(((days_from_civil(y, mo, d) * 24 + h) * 60 + mi - offset_min) * 60_000 + sec * 1000 + ms)
}

/// The day of `2024-01-02` or of a full timestamp, as midnight UTC.
pub fn parse_day_ms(s: &str) -> Option<i64> {
    parse_iso_ms(&format!("{}T00:00:00Z", s.trim().get(..10)?))
}

/// `2024-01-02T03:04:05.000Z` (what Emby's MinDateLastSaved expects).
pub fn format_iso_ms(ms: i64) -> String {
    let (days, rem) = (ms.div_euclid(86_400_000), ms.rem_euclid(86_400_000));
    let (y, m, d) = civil_from_days(days);
    let (h, mi, s, milli) = (
        rem / 3_600_000,
        rem / 60_000 % 60,
        rem / 1000 % 60,
        rem % 1000,
    );
    format!("{y:04}-{m:02}-{d:02}T{h:02}:{mi:02}:{s:02}.{milli:03}Z")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_days() {
        for day in [
            "2024-02-29",
            "2024-02-29 08:00:00",
            "2024-02-29T00:00:00.0000000Z",
        ] {
            assert_eq!(parse_day_ms(day), Some(1_709_164_800_000));
        }
        assert_eq!(parse_day_ms("1969-12-31"), Some(-86_400_000));
        assert_eq!(parse_day_ms("2024"), None);
        assert_eq!(parse_day_ms(""), None);
    }

    #[test]
    fn parses_what_servers_send() {
        assert_eq!(parse_iso_ms("1970-01-01T00:00:00.000Z"), Some(0));
        assert_eq!(
            parse_iso_ms("2026-11-25T15:01:30.033Z"),
            Some(1_795_618_890_033)
        );
        assert_eq!(
            parse_iso_ms("2026-11-25T23:01:30.033+08:00"),
            Some(1_795_618_890_033)
        );
        // Emby's 7-digit fractions; a single digit is tenths, not milliseconds.
        assert_eq!(
            parse_iso_ms("2026-11-25T15:01:30.0331234Z"),
            Some(1_795_618_890_033)
        );
        assert_eq!(parse_iso_ms("1970-01-01T00:00:00.5Z"), Some(500));
        assert_eq!(
            parse_iso_ms("2024-02-29T00:00:00Z"),
            Some(1_709_164_800_000)
        );
    }

    #[test]
    fn refuses_impossible_or_partial_times() {
        for bad in [
            "2026-02-29T00:00:00Z",
            "2026-04-31T00:00:00Z",
            "2026-11-25",
            "2026-11-25T25:00:00Z",
            "2026-11-25T10:00:00.Z",
            "2026-11-25T10:00:00+0800",
            "2026-11-25T10:00:00+08:60",
            "2026-11-25T10:00:00-24:00",
            "+2026-11-25T10:00:00Z",
            "garbage",
        ] {
            assert_eq!(parse_iso_ms(bad), None, "{bad}");
        }
    }

    #[test]
    fn formats_and_round_trips() {
        assert_eq!(format_iso_ms(0), "1970-01-01T00:00:00.000Z");
        for ms in [
            1_795_618_890_033,
            951_782_400_000,
            -86_400_001,
            4_102_444_800_000,
        ] {
            assert_eq!(parse_iso_ms(&format_iso_ms(ms)), Some(ms), "{ms}");
        }
    }
}
