//! Shared subtitle evidence for version ranking and default text-track selection.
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

/// A dual-language label alone gives no evidence of either language.
pub struct SubtitleScores {
    pub simplified: u8,
    pub traditional: u8,
    pub english: u8,
    pub bilingual: bool,
}

pub fn classify(language: &str, title: &str) -> SubtitleScores {
    let language = language.trim().to_ascii_lowercase();
    let mut tags = language.split(['-', '_']);
    let lang = tags.next().unwrap_or_default();
    let zh = matches!(
        lang,
        "chi" | "zho" | "zh" | "cmn" | "chs" | "zhs" | "cht" | "zht" | "yue"
    );
    let script = if zh { tags.next() } else { None };
    let title = title.to_ascii_lowercase();
    let hints = |words: &[&str]| words.iter().any(|word| title.contains(word));
    let token = |words: &[&str]| {
        title
            .split(|c: char| !c.is_ascii_alphanumeric())
            .any(|word| words.contains(&word))
    };
    let hant = matches!(lang, "cht" | "zht" | "yue")
        || matches!(script, Some("tw" | "hk" | "mo" | "hant"))
        || hints(&["繁", "traditional"])
        || token(&["cht", "big5"])
        || zh_tag(&title, &["tw", "hk", "mo", "hant"]);
    // "English [en-GB]" contains a region, not an encoding. Keep a bare
    // "GB" label only for tracks without a contradictory language.
    let explicit_hans = hints(&["简", "簡", "simplified"])
        || token(&["chs", "gbk", "gb2312", "gb18030"])
        || (title.trim() == "gb" && (zh || matches!(lang, "" | "und")))
        || zh_tag(&title, &["cn", "sg", "hans"]);
    let hans = explicit_hans
        || matches!(lang, "chs" | "zhs")
        || matches!(script, Some("cn" | "sg" | "hans"));
    // A standalone 中 can label a track, but e.g. 中美洲 is a region.
    let chinese = zh
        || hans
        || hant
        || hints(&[
            "中文",
            "中字",
            "中英",
            "英中",
            "中日",
            "日中",
            "中韩",
            "韩中",
            "中韓",
            "韓中",
            "中双语",
            "中雙語",
            "chinese",
            "国语",
            "國語",
            "普通话",
            "普通話",
        ])
        || title
            .split(|c: char| !c.is_alphanumeric())
            .any(|part| part == "中");
    let english = matches!(lang, "eng" | "en") || hints(&["english", "英"]);
    SubtitleScores {
        // Explicit script beats generic Chinese, which in turn beats
        // conflicting script hints. Keep the original embedded-track tie break.
        simplified: match (hans, hant) {
            (true, true) => 1,
            (true, false) if explicit_hans => 4,
            (true, false) => 3,
            (false, false) if chinese => 2,
            _ => 0,
        },
        traditional: match (hant, hans) {
            (true, false) => 4,
            (true, true) => 2,
            _ => 0,
        },
        english: match (english, chinese) {
            (true, false) => 4,
            (true, true) => 1,
            _ => 0,
        },
        bilingual: hints(&[
            "双语",
            "雙語",
            "中英",
            "英中",
            "bilingual",
            "chs&eng",
            "cht&eng",
        ]),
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
            let scores = classify(language, title);
            let rank = (
                match pref {
                    1 => scores.simplified,
                    2 => scores.traditional,
                    _ => scores.english,
                },
                external == 0,
            );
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
    fn region_tags_are_not_encoding_names_and_bilingual_does_not_imply_chinese() {
        for title in ["English [en-GB]", "en_GB", "GB", "RGB (SDH)"] {
            let uk = (0, "en-GB", title);
            assert_eq!(select(1, &packet(&[uk])), 0);
            assert_eq!(select(3, &packet(&[uk])), 2);
            assert_eq!(select(1, &packet(&[uk, (0, "zh", "")])), 3);
        }
        for title in ["GBK", "[GB18030]", "GB2312"] {
            assert_eq!(select(1, &packet(&[(0, "und", title)])), 2);
        }
        let script = (1, "zh_Hans_CN", "");
        let generic = (0, "zh", "");
        let traditional = (0, "zh-Hant-TW", "");
        assert_eq!(select(1, &packet(&[traditional, generic, script])), 4);
        assert_eq!(select(2, &packet(&[script, generic, traditional])), 4);
        let dual = classify("es", "English/Spanish Bilingual");
        assert!(dual.bilingual);
        assert_eq!((dual.simplified, dual.traditional), (0, 0));
        for title in ["西班牙语（中美洲）", "英语（中东）", "English [中等字号]"]
        {
            assert_eq!(classify("es", title).simplified, 0, "{title}");
        }
        for title in ["中英双语", "[中]", "中字", "日中双语", "中文", "中 / 英"] {
            assert!(classify("und", title).simplified > 0, "{title}");
        }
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
