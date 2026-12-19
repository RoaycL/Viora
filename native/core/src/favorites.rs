//! Bounded single-account Favorites snapshot bridge. The host authenticates,
//! validates every page and normalizes display titles before calling us.
use crate::grouping::{group_titles, Kind, Title};
use std::collections::HashSet;

pub(crate) const MAX_FAVORITES: usize = 1000;
pub(crate) const MAX_FAVORITE_BYTES: usize = 256 * 1024;
const SCOPE: &str = "validated-snapshot";

fn byte(input: &mut &[u8]) -> Option<u8> {
    let (value, rest) = input.split_first()?;
    *input = rest;
    Some(*value)
}

fn word(input: &mut &[u8]) -> Option<u16> {
    let (value, rest) = input.split_first_chunk::<2>()?;
    *input = rest;
    Some(u16::from_le_bytes(*value))
}

fn text<'a>(input: &mut &'a [u8]) -> Option<&'a str> {
    let len = usize::from(word(input)?);
    let (value, rest) = input.split_at_checked(len)?;
    *input = rest;
    let value = std::str::from_utf8(value).ok()?;
    if value.trim() != value || value.chars().any(char::is_control) {
        return None;
    }
    Some(value)
}

pub(crate) fn primary_indices(mut input: &[u8]) -> Option<Vec<usize>> {
    if input.len() > MAX_FAVORITE_BYTES {
        return None;
    }
    let count = usize::from(word(&mut input)?);
    if count > MAX_FAVORITES {
        return None;
    }
    let mut rows = Vec::with_capacity(count);
    let mut seen = HashSet::with_capacity(count);
    for _ in 0..count {
        let kind = match byte(&mut input)? {
            1 => Kind::Movie,
            2 => Kind::Series,
            _ => return None,
        };
        let year = match word(&mut input)? {
            0 => None,
            n @ 1..=9999 => Some(i32::from(n)),
            _ => return None,
        };
        let item = text(&mut input)?;
        let normalized = text(&mut input)?;
        if item.is_empty() || normalized.is_empty() || !seen.insert(item) {
            return None;
        }
        let ids = [text(&mut input)?, text(&mut input)?, text(&mut input)?]
            .map(|id| (!id.is_empty()).then_some(id));
        rows.push(Title {
            scope: SCOPE,
            item,
            kind,
            normalized,
            year,
            ids,
        });
    }
    if !input.is_empty() {
        return None;
    }
    let groups = group_titles(&rows).ok()?;
    Some(groups.into_iter().map(|g| g[0]).collect())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::abi::viora_favorite_primary_v1 as ffi;

    fn pack<'a>(rows: impl ExactSizeIterator<Item = (u8, u16, [&'a str; 5])>) -> Vec<u8> {
        let mut out = u16::try_from(rows.len()).unwrap().to_le_bytes().to_vec();
        for (kind, year, fields) in rows {
            out.push(kind);
            out.extend(year.to_le_bytes());
            for value in fields {
                out.extend(u16::try_from(value.len()).unwrap().to_le_bytes());
                out.extend(value.as_bytes());
            }
        }
        out
    }

    #[test]
    fn groups_favorite_copies_by_alias_and_kind() {
        let rows = [
            (1, 2024, ["a", "same", "11", "tt1", ""]),
            (1, 2024, ["b", "same", "12", "tt1", ""]),
            (1, 2024, ["c", "same", "", "tt1", ""]),
            (2, 2024, ["d", "same", "11", "tt1", ""]),
            (1, 2020, ["e", "电影", "", "", ""]),
            (1, 2021, ["f", "电影", "", "", ""]),
            (1, 2025, ["g", "电影", "", "", ""]),
        ];
        assert_eq!(
            primary_indices(&pack(rows.into_iter())),
            Some(vec![0, 1, 3, 4, 6])
        );
    }

    #[test]
    fn groups_across_pages_and_preserves_indices_past_u8() {
        let ids: Vec<_> = (0..MAX_FAVORITES).map(|i| i.to_string()).collect();
        let rows = ids.iter().enumerate().map(|(i, id)| {
            let provider_id = if i == 100 { "0" } else { id.as_str() };
            (1, 0, [id.as_str(), "one", provider_id, "", ""])
        });
        let result = primary_indices(&pack(rows)).unwrap();
        assert_eq!(result.len(), MAX_FAVORITES - 1);
        assert!(!result.contains(&100));
        assert_eq!(result.last(), Some(&(MAX_FAVORITES - 1)));
    }

    #[test]
    fn rejects_invalid_packets() {
        let one = pack([(1, 0, ["id", "名", "", "", ""])].into_iter());
        for end in 0..one.len() {
            assert_eq!(primary_indices(&one[..end]), None, "prefix {end}");
        }
        let mut trailing = one.clone();
        trailing.push(0);
        let mut invalid_utf8 = one;
        invalid_utf8[7] = 0xff;
        for bad in [
            trailing,
            invalid_utf8,
            pack(
                [
                    (1, 0, ["id", "a", "", "", ""]),
                    (2, 0, ["id", "b", "", "", ""]),
                ]
                .into_iter(),
            ),
            pack([(3, 0, ["id", "a", "", "", ""])].into_iter()),
            pack([(1, 10_000, ["id", "a", "", "", ""])].into_iter()),
            pack([(1, 0, ["id", "a", " bad", "", ""])].into_iter()),
            u16::try_from(MAX_FAVORITES + 1)
                .unwrap()
                .to_le_bytes()
                .to_vec(),
            vec![0; MAX_FAVORITE_BYTES + 1],
        ] {
            assert_eq!(primary_indices(&bad), None);
        }
        assert_eq!(primary_indices(&[0, 0]), Some(vec![]));
    }

    #[test]
    fn ffi_preserves_output_on_failure() {
        let body = pack(
            [
                (1, 0, ["one", "one", "", "", ""]),
                (2, 0, ["two", "two", "", "", ""]),
            ]
            .into_iter(),
        );
        let mut output = [0xAA; 6];
        let len = body.len() as u32;
        assert_eq!(
            unsafe { ffi(body.as_ptr(), len, output.as_mut_ptr(), 3) },
            -2
        );
        assert_eq!(
            unsafe { ffi(body.as_ptr(), len - 1, output.as_mut_ptr(), 6) },
            -1
        );
        assert_eq!(output, [0xAA; 6]);
        assert_eq!(
            unsafe { ffi(body.as_ptr(), len, output.as_mut_ptr(), 6) },
            2
        );
        assert_eq!(output, [0, 0, 1, 0, 0xAA, 0xAA]);
    }
}
