//! Title keys for matching one film across servers and for search, the
//! same rules as the stable app (lib/data/index/title_norm.dart,
//! docs/04-aggregation.md §3).
use pinyin::ToPinyinMulti;

const CN_DIGITS: &str = "0123456789一二三四五六七八九十";

/// Full width → half width, traditional → simplified, lower case, without
/// "(2021)", "第二季", "Season 2", spaces, punctuation and symbols.
#[uniffi::export]
pub fn normalize_title(title: &str) -> String {
    let half: String = title
        .trim()
        .chars()
        .map(|c| match c as u32 {
            0x3000 => ' ',
            u @ 0xFF01..=0xFF5E => char::from_u32(u - 0xFEE0).unwrap_or(c),
            _ => c,
        })
        .collect();
    let lower = fast2s::convert(&half).to_lowercase();
    let chars: Vec<char> = lower.chars().collect();
    let mut kept = String::with_capacity(lower.len());
    let mut i = 0;
    while i < chars.len() {
        if let Some(end) = year_in_brackets(&chars, i)
            .or_else(|| season_cn(&chars, i))
            .or_else(|| season_en(&chars, i))
        {
            i = end;
            continue;
        }
        if chars[i].is_alphanumeric() {
            kept.push(chars[i]);
        }
        i += 1;
    }
    kept
}

fn skip_spaces(chars: &[char], mut i: usize) -> usize {
    while chars.get(i).is_some_and(|c| c.is_whitespace()) {
        i += 1;
    }
    i
}

/// `(2021)` `[2021]` `（2021）` `【2021】`: end index when one starts at `i`.
fn year_in_brackets(chars: &[char], i: usize) -> Option<usize> {
    if !matches!(chars[i], '(' | '[' | '（' | '【') {
        return None;
    }
    let start = skip_spaces(chars, i + 1);
    let digits = chars.get(start..start + 4)?;
    if !digits.iter().all(char::is_ascii_digit) {
        return None;
    }
    let close = skip_spaces(chars, start + 4);
    matches!(chars.get(close)?, ')' | ']' | '）' | '】').then_some(close + 1)
}

/// `第二季` `第 3 部`.
fn season_cn(chars: &[char], i: usize) -> Option<usize> {
    if chars[i] != '第' {
        return None;
    }
    let start = skip_spaces(chars, i + 1);
    let mut end = start;
    while chars.get(end).is_some_and(|c| CN_DIGITS.contains(*c)) {
        end += 1;
    }
    if end == start {
        return None;
    }
    let end = skip_spaces(chars, end);
    matches!(chars.get(end)?, '季' | '部').then_some(end + 1)
}

fn is_word(c: Option<&char>) -> bool {
    c.is_some_and(|c| c.is_alphanumeric() || *c == '_')
}

/// `season 2` as a whole word (already lower case).
fn season_en(chars: &[char], i: usize) -> Option<usize> {
    if chars.get(i..i + 6)? != ['s', 'e', 'a', 's', 'o', 'n']
        || (i > 0 && is_word(chars.get(i - 1)))
    {
        return None;
    }
    let start = skip_spaces(chars, i + 6);
    let mut end = start;
    while chars.get(end).is_some_and(char::is_ascii_digit) {
        end += 1;
    }
    (end > start && !is_word(chars.get(end))).then_some(end)
}

/// Readings kept per title: polyphones (长 cháng / zhǎng) give more than one.
/// Capped at 4 (2 branching polyphones) to keep pinyin/initials columns and the
/// covering search B-Tree compact across large libraries.
const MAX_VARIANTS: usize = 4;

/// Every reading of the title (most common first), space separated, so
/// `漫长的季节` is found by both `mcdjj` and `mzdjj`.
fn spelled(title: &str, initials_only: bool) -> String {
    let reading = if initials_only {
        pinyin::Pinyin::first_letter
    } else {
        pinyin::Pinyin::plain
    };
    // In lexicographic product order two branching characters already fill
    // all 4 slots. Everything before those uses only its first reading.
    // Count distinct spellings (different tones can have the same initials).
    let split = title
        .char_indices()
        .rev()
        .filter_map(|(pos, c)| {
            let multi = c.to_pinyin_multi()?;
            let first = reading(multi.get(0));
            multi
                .into_iter()
                .skip(1)
                .any(|p| reading(p) != first)
                .then_some(pos)
        })
        .nth(MAX_VARIANTS.ilog2() as usize - 1)
        .unwrap_or(0);

    let mut variants = vec![String::with_capacity(title.len())];
    let mut options = Vec::new();
    for (pos, c) in title.char_indices() {
        let Some(multi) = c.to_pinyin_multi() else {
            if c.is_ascii_alphanumeric() {
                for v in &mut variants {
                    v.push(c.to_ascii_lowercase());
                }
            }
            continue;
        };
        options.clear();
        for p in multi {
            let s = reading(p);
            if !options.contains(&s) {
                options.push(s);
            }
            if pos < split {
                break;
            }
        }
        if let [only] = options[..] {
            for v in &mut variants {
                v.push_str(only);
            }
        } else {
            variants = variants
                .iter()
                .flat_map(|v| options.iter().map(move |o| format!("{v}{o}")))
                .take(MAX_VARIANTS)
                .collect();
        }
    }
    variants.join(" ")
}

/// Pinyin initials for search: `时光代理人` → `sgdlr`; Latin letters stay.
#[uniffi::export]
pub fn title_initials(title: &str) -> String {
    spelled(title, true)
}

/// Full pinyin for search: `时光代理人` → `shiguangdailiren`.
#[uniffi::export]
pub fn title_pinyin(title: &str) -> String {
    spelled(title, false)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_like_the_stable_app() {
        assert_eq!(normalize_title("時光代理人 第二季"), "时光代理人");
        assert_eq!(normalize_title("Ｌｏｋｉ　Season 2"), "loki");
        assert_eq!(normalize_title("The Office (2005)"), "theoffice");
        assert_eq!(normalize_title("流浪地球2【2023】"), "流浪地球2");
        assert_eq!(normalize_title("Seasoned 2"), "seasoned2");
        assert_eq!(normalize_title("第一次"), "第一次");
        assert_eq!(
            normalize_title("Spider-Man: No Way Home"),
            "spidermannowayhome"
        );
        assert_eq!(normalize_title("  "), "");
    }

    #[test]
    fn capped_readings_preserve_the_first_four_in_product_order() {
        // The early branches cannot displace combinations of the last two.
        // Tone-only variants and ASCII must not move that boundary.
        let title = "A长长-长长长长长Z";
        for convert in [title_pinyin, title_initials] {
            let syllables = convert("长");
            let choices: Vec<_> = syllables.split(' ').collect();
            let mut rows = vec![String::from("a")];
            for _ in 0..7 {
                rows = rows
                    .iter()
                    .flat_map(|r| choices.iter().map(move |s| format!("{r}{s}")))
                    .take(MAX_VARIANTS)
                    .collect();
            }
            let expected = rows
                .into_iter()
                .map(|r| format!("{r}z"))
                .collect::<Vec<_>>()
                .join(" ");
            assert_eq!(convert(title), expected);
        }
    }

    #[test]
    fn spells_titles() {
        assert_eq!(title_initials("时光代理人"), "sgdlr");
        assert_eq!(title_pinyin("时光代理人"), "shiguangdailiren");
        assert_eq!(title_initials("Iron Man 2"), "ironman2");
        assert_eq!(title_initials("流浪地球2"), "lldq2");
        let long = title_initials("漫长的季节");
        assert!(
            long.split(' ').any(|v| v == "mcdjj") && long.contains("mzdjj"),
            "{long}"
        );
        assert!(title_initials("行行行行行行行行").split(' ').count() <= MAX_VARIANTS);
    }
}
