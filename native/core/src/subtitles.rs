//! Default text-track choice. Keep the same language aliases, title hints and
//! tie-breaking as lib/player/subtitle_pick.dart; never alter a manual choice.
pub(crate) const MAX_BYTES: usize = 64 * 1024;
const MAX_TRACKS: u16 = 128;
const MAX_FIELD_BYTES: usize = 256;

fn word(input: &mut &[u8]) -> Option<u16> {
    let (bytes, rest) = input.split_first_chunk::<2>()?;
    *input = rest;
    Some(u16::from_le_bytes(*bytes))
}

fn field<'a>(input: &mut &'a [u8]) -> Option<&'a str> {
    let len = usize::from(word(input)?);
    if len > MAX_FIELD_BYTES {
        return None;
    }
    let (value, rest) = input.split_at_checked(len)?;
    *input = rest;
    std::str::from_utf8(value).ok()
}

// The Flutter title expressions are unanchored: "zh" may be followed by
// zero or one separator, even when the tag is embedded in a longer label.
fn zh_tag(title: &str, tags: &[&str]) -> bool {
    title.match_indices("zh").any(|(start, _)| {
        let suffix = &title[start + 2..];
        let suffix = suffix.strip_prefix(['-', '_', ' ']).unwrap_or(suffix);
        tags.iter().any(|tag| suffix.starts_with(tag))
    })
}

fn score(pref: i32, language: &str, title: &str) -> u8 {
    let lang = language.to_lowercase().replace('_', "-");
    let title = title.to_ascii_lowercase();
    let hints = |words: &[&str]| words.iter().any(|word| title.contains(word));
    let hant = hints(&["繁", "cht", "big5", "traditional"])
        || zh_tag(&title, &["tw", "hk", "hant"])
        || matches!(
            lang.as_str(),
            "cht" | "zht" | "zh-tw" | "zh-hk" | "zh-hant" | "zh-mo" | "yue"
        );
    // A language code of zh-Hans alone is generic Chinese in the original;
    // an explicit simplified *title* outranks that code.
    let hans = hints(&["简", "chs", "gb", "simplified"]) || zh_tag(&title, &["cn", "hans"]);
    let zh = hans
        || hant
        || matches!(
            lang.as_str(),
            "chi" | "zho" | "zh" | "chs" | "zhs" | "cmn" | "zh-cn" | "zh-hans" | "zh-sg"
        )
        || hints(&["中", "chinese", "国语", "普通话"]);
    match pref {
        1 | 2 if hans && hant => 2,
        1 if hans => 4,
        1 if zh && !hant => 3,
        2 if hant => 4,
        3 if matches!(lang.as_str(), "eng" | "en" | "en-us" | "en-gb")
            || hints(&["english", "英"]) =>
        {
            if zh {
                1
            } else {
                4
            }
        }
        _ => 0,
    }
}

/// Validate the entire snapshot even for auto, off, or an early best match.
/// Return the ABI decision, not a platform track ID.
pub(crate) fn pick(pref: i32, mut input: &[u8]) -> Option<i32> {
    let count = word(&mut input)?;
    if !(0..=4).contains(&pref) || count > MAX_TRACKS {
        return None;
    }
    let mut decision = i32::from(pref == 4);
    let mut best = (0, false);
    for index in 0..count {
        let (&external, rest) = input.split_first()?;
        if external > 1 {
            return None;
        }
        input = rest;
        let language = field(&mut input)?;
        let title = field(&mut input)?;
        // A first embedded score of 4 cannot be beaten, even by another embedded track.
        // Still parse every later field above so malformed packets never produce a decision.
        if matches!(pref, 1..=3) && best != (4, true) {
            let rank = (score(pref, language, title), external == 0);
            if rank.0 > 0 && rank > best {
                decision = 2 + i32::from(index);
                best = rank;
            }
        }
    }
    input.is_empty().then_some(decision)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::abi::viora_pick_subtitle_v1 as ffi;

    type Track<'a> = (u8, &'a str, &'a str);
    fn packet(rows: &[Track<'_>]) -> Vec<u8> {
        let mut bytes = (rows.len() as u16).to_le_bytes().to_vec();
        for &(external, language, title) in rows {
            bytes.push(external);
            for text in [language, title] {
                bytes.extend((text.len() as u16).to_le_bytes());
                bytes.extend(text.as_bytes());
            }
        }
        bytes
    }

    fn select(pref: i32, bytes: &[u8]) -> i32 {
        unsafe { ffi(pref, bytes.as_ptr(), bytes.len() as u32) }
    }

    #[test]
    fn source_default_and_disabled_are_not_interchangeable() {
        let hans = (0, "chi", "简体中文");
        let hant = (0, "chi", "繁體中文");
        let en = (0, "eng", "");
        let rows = packet(&[en, hant, hans]);
        assert_eq!(
            (0..=4).map(|p| select(p, &rows)).collect::<Vec<_>>(),
            [0, 4, 3, 2, 1]
        );
        assert_eq!(select(2, &packet(&[en, hans])), 0);
        assert_eq!(select(3, &[0, 0]), 0);
        assert_eq!(select(4, &[0, 0]), 1);
        assert_eq!(select(1, &packet(&[en, (0, "zho", "")])), 3);
    }

    #[test]
    fn stronger_hint_beats_embedded_but_equal_rank_keeps_first() {
        let mixed = (0, "chi", "中英双语");
        let english = (1, "EN_gB", "");
        assert_eq!(select(3, &packet(&[mixed, english, (1, "eng", "")])), 3);
        assert_eq!(
            select(3, &packet(&[english, (0, "", "English"), (0, "en", "")])),
            3
        );
        let external = (1, "chi", "简体");
        assert_eq!(select(1, &packet(&[external, (0, "chi", "简体中文")])), 3);
        assert_eq!(select(1, &packet(&[(0, "zh_Hans", ""), external])), 3);
    }

    #[test]
    fn script_aliases_and_bilingual_rows_follow_original_ranking() {
        let both = (0, "zh_HK", "CHS");
        let plain = (0, "", "普通话");
        assert_eq!(select(1, &packet(&[both, plain])), 3);
        assert_eq!(select(2, &packet(&[both, plain])), 2);
        assert_eq!(select(2, &packet(&[both, (1, "yue", "")])), 3);
        for title in [
            "简",
            "CHS",
            "gb",
            "Simplified",
            "zh cn",
            "ZH_Hans",
            "[zhCN]",
        ] {
            assert_eq!(select(1, &packet(&[plain, (1, "", title)])), 3, "{title}");
        }
        for title in [
            "繁",
            "CHT",
            "Big5",
            "Traditional",
            "zh TW",
            "ZH_hk",
            "[zhHANT]",
        ] {
            assert_eq!(select(2, &packet(&[(0, "", title)])), 2, "{title}");
        }
        assert_eq!(select(1, &packet(&[(0, "", "zh--cn")])), 0);
        assert_eq!(select(2, &packet(&[(0, "cmn", "")])), 0);
    }

    #[test]
    fn only_an_embedded_top_score_is_final_and_late_rows_are_still_validated() {
        for (pref, lang, title) in [(1, "zh", "简"), (2, "zh", "繁"), (3, "en", "English")] {
            let mut tracks = vec![(1, lang, title); 128];
            tracks[126].0 = 0;
            tracks[127].0 = 0;
            assert_eq!(select(pref, &packet(&tracks)), 128);
            tracks[0].0 = 0;
            assert_eq!(select(pref, &packet(&tracks)), 2);
            tracks[127].0 = 2;
            assert_eq!(select(pref, &packet(&tracks)), -1);
            tracks[127].0 = 0;
            let mut invalid = packet(&tracks);
            *invalid.last_mut().unwrap() = 0xff;
            assert_eq!(select(pref, &invalid), -1);
        }
    }

    #[test]
    fn malformed_late_data_never_authorizes_a_partial_decision() {
        let rows = packet(&[(0, "en", "English"), (1, "", "繁")]);
        for pref in [0, 3, 4] {
            for end in 0..rows.len() {
                assert_eq!(select(pref, &rows[..end]), -1);
            }
            let mut extra = rows.clone();
            extra.push(0);
            assert_eq!(select(pref, &extra), -1);
            let mut invalid = rows.clone();
            *invalid.last_mut().unwrap() = 0xff;
            assert_eq!(select(pref, &invalid), -1);
        }
        assert_eq!(select(0, &packet(&[(2, "", "")])), -1);
        assert_eq!(select(-1, &[0, 0]), -1);
        assert_eq!(select(5, &[0, 0]), -1);
        assert_eq!(unsafe { ffi(4, std::ptr::null(), 2) }, -1);
    }

    #[test]
    fn track_field_and_packet_limits_are_independent_byte_counts() {
        let long = "🎬".repeat(64);
        let too_long = format!("{long}x");
        assert_eq!(select(0, &packet(&[(0, &long, &long)])), 0);
        assert_eq!(select(0, &packet(&[(0, &too_long, "")])), -1);
        assert_eq!(select(0, &packet(&[(0, "", &too_long)])), -1);
        assert_eq!(select(4, &packet(&[(0, "", ""); 129])), -1);
        // 126 records of 517 bytes, an empty row, and a 387-byte row.
        let mut rows: Vec<Track> = vec![(0, &long, &long); 126];
        rows.push((0, "", ""));
        let label = format!("English{}", "x".repeat(119));
        rows.push((1, &long, &label));
        let exact = packet(&rows);
        assert_eq!(exact.len(), MAX_BYTES);
        assert_eq!(select(3, &exact), 129);
        let longer = format!("{label}x");
        rows[127].2 = &longer;
        assert_eq!(select(3, &packet(&rows)), -1);
    }
}
