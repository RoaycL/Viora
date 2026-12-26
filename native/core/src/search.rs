//! Title-only search over one complete host-authorized snapshot. Indices are
//! scoped to that snapshot: no provider IDs, cross-account state or cache.
pub(crate) const MAX_BYTES: usize = 256 * 1024;
const MAX_ROWS: u16 = 1000;
const LIMIT: usize = 100;

fn word(input: &mut &[u8]) -> Option<u16> {
    Some(u16::from_le_bytes(input.split_off(..2)?.try_into().ok()?))
}

fn field<'a>(input: &mut &'a [u8], sizes: std::ops::RangeInclusive<u16>) -> Option<&'a str> {
    let len = word(input)?;
    if !sizes.contains(&len) {
        return None;
    }
    std::str::from_utf8(input.split_off(..usize::from(len))?).ok()
}

fn normalize(text: &str) -> String {
    if !text.contains(|c| matches!(c, '\u{3000}' | '！'..='～')) {
        return text.trim().to_lowercase();
    }
    text.chars()
        .map(|c| match c {
            '\u{3000}' => ' ',
            '！'..='～' => char::from((c as u32 - 0xfee0) as u8),
            _ => c,
        })
        .collect::<String>()
        .trim()
        .to_lowercase()
}

pub(crate) fn indices(mut input: &[u8]) -> Option<Vec<u16>> {
    if input.len() > MAX_BYTES {
        return None;
    }
    let query = normalize(field(&mut input, 0..=256)?);
    let count = word(&mut input)?;
    if count > MAX_ROWS {
        return None;
    }
    let mut exact = Vec::new();
    let mut partial = Vec::new();
    for index in 0..count {
        let raw = field(&mut input, 1..=512)?;
        // Keep validating late rows even if they cannot change the result.
        if query.is_empty() || exact.len() == LIMIT {
            continue;
        }
        let title = normalize(raw);
        if title == query {
            exact.push(index);
        } else if exact.len() + partial.len() < LIMIT && title.contains(&query) {
            partial.push(index);
        }
    }
    if !input.is_empty() {
        return None;
    }
    // A late exact match displaces the last substring, not the earliest.
    exact.extend(partial.into_iter().take(LIMIT - exact.len()));
    Some(exact)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::abi::viora_search_snapshot_v1 as search;

    fn pack(query: &str, rows: &[&str]) -> Vec<u8> {
        let mut bytes = (query.len() as u16).to_le_bytes().to_vec();
        bytes.extend_from_slice(query.as_bytes());
        bytes.extend((rows.len() as u16).to_le_bytes());
        for title in rows {
            bytes.extend((title.len() as u16).to_le_bytes());
            bytes.extend_from_slice(title.as_bytes());
        }
        bytes
    }

    #[test]
    fn matches_whole_query_with_width_trim_and_unicode_lowercase_only() {
        let rows = [
            "pré 电影 a!～ 2",
            " É 电影 Ａ！~ ",
            "É 电 影 A!~",
            "é 电影 a!~",
            "é 电影 a!~ 3",
            "e 电影 a!~",
        ];
        let body = pack("\tÉ\u{3000}电影 Ａ!~\u{3000}", &rows);
        assert_eq!(indices(&body), Some(vec![1, 3, 0, 4]));
        assert_eq!(indices(&pack("dianying", &rows)), Some(vec![]));
        assert_eq!(indices(&pack("", &rows)), Some(vec![]));
        assert_eq!(indices(&pack("x", &[])), Some(vec![]));
    }

    #[test]
    fn stable_limit_keeps_late_exact_matches_and_full_indices() {
        let mut rows = vec!["movie 2"; 1000];
        rows[20] = "MOVIE";
        rows[999] = "ＭＯＶＩＥ";
        let expected = [20, 999].into_iter().chain(0..20).chain(21..99).collect();
        assert_eq!(indices(&pack("movie", &rows)), Some(expected));
        assert_eq!(indices(&pack("x", &["x"; 101])), Some((0..100).collect()));
    }

    #[test]
    fn enforces_utf8_byte_row_and_packet_bounds() {
        let q = "é".repeat(128);
        let t = "é".repeat(256);
        assert_eq!(indices(&pack(&q, &[&t])), Some(vec![0]));
        assert_eq!(indices(&pack(&(q + "a"), &[&t])), None);
        assert_eq!(indices(&pack("é", &[""])), None);
        assert_eq!(indices(&pack("é", &["é"; 1001])), None);

        // Four header bytes and 510 (length + 512-byte title) fields.
        let rows = vec![t.as_str(); 510];
        let full = pack("", &rows);
        assert_eq!(full.len(), MAX_BYTES);
        assert_eq!(indices(&full), Some(vec![]));
        assert_eq!(indices(&pack("a", &rows)), None);
        assert_eq!(indices(&pack("é", &[&(t + "a")])), None);
    }

    #[test]
    fn ffi_is_atomic_even_after_blank_query_or_full_result() {
        let mut output = [0xAA; 202];
        let mut call = |body: &[u8], capacity| unsafe {
            search(
                body.as_ptr(),
                body.len() as u32,
                output.as_mut_ptr(),
                capacity,
            )
        };
        for query in ["\u{3000}\t", "片"] {
            let mut body = pack(query, &["片"; 101]);
            for end in 0..body.len() {
                assert_eq!(call(&body[..end], 200), -1, "prefix {end}");
            }
            assert_eq!(call(&body, 199), if query == "片" { -2 } else { 0 });
            body.push(0);
            assert_eq!(call(&body, 200), -1);
            body.pop();
            *body.last_mut().unwrap() = 0xff;
            assert_eq!(call(&body, 200), -1);
        }
        assert_eq!(output, [0xAA; 202]);
    }
}
