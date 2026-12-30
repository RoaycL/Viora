//! Browsing a library is separate from building a complete index snapshot.
use crate::models::{ItemKind, MediaItem};
use crate::Error;
use std::collections::HashSet;
use std::future::Future;

const LOCAL_SORT_LIMIT: i32 = 1_000;

#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Enum)]
pub enum LibrarySort {
    Added,
    Name,
    Release,
    Rating,
}

impl LibrarySort {
    pub(crate) fn emby(self) -> (&'static str, &'static str) {
        match self {
            Self::Added => ("DateCreated,SortName", "Descending"),
            Self::Name => ("SortName", "Ascending"),
            Self::Release => ("PremiereDate,SortName", "Descending"),
            Self::Rating => ("CommunityRating,SortName", "Descending"),
        }
    }

    pub(crate) fn plex(self) -> &'static str {
        match self {
            Self::Added => "addedAt:desc,titleSort:desc",
            Self::Name => "titleSort",
            Self::Release => "originallyAvailableAt:desc,titleSort:desc",
            Self::Rating => "audienceRating:desc,titleSort:desc",
        }
    }

    pub(crate) fn fnos(self) -> (&'static str, &'static str) {
        match self {
            Self::Added => ("create_time", "DESC"),
            Self::Name => ("sort_title", "ASC"),
            Self::Release => ("release_date", "DESC"),
            Self::Rating => ("vote_average", "DESC"),
        }
    }
}

#[derive(uniffi::Record)]
pub struct LibraryPage {
    pub items: Vec<MediaItem>,
    /// Raw server count. Hosts display the visible count for complete local lists.
    pub total: i32,
    /// Offset before parental filtering. None when the library is exhausted.
    pub next_start: Option<i32>,
    pub paged: bool,
}

pub(crate) async fn browse<F, Fut>(
    start: i32,
    limit: i32,
    fetch: F,
    filter: impl Fn(Vec<MediaItem>) -> Vec<MediaItem>,
) -> Result<LibraryPage, Error>
where
    F: Fn(i32) -> Fut,
    Fut: Future<Output = Result<(Vec<MediaItem>, i32), Error>>,
{
    let mut offset = start;
    let mut expected = None;
    let mut items = Vec::new();
    let mut seen = HashSet::new();
    let mut bytes = 0;
    loop {
        let (rows, total) = fetch(offset).await?;
        let count = i32::try_from(rows.len()).unwrap_or(i32::MAX);
        if count > limit || expected.is_some_and(|n| n != total) {
            return Err(Error::InvalidResponse("library: inconsistent page".into()));
        }
        let next = viora_core::catalog::next_library_page(
            offset,
            if offset == 0 { -1 } else { total },
            total,
            count,
        )?;
        for row in &rows {
            if !matches!(row.kind, ItemKind::Movie | ItemKind::Series)
                || !seen.insert(row.id.clone())
            {
                return Err(Error::InvalidResponse(
                    "library: invalid or repeated item".into(),
                ));
            }
            row.charge_catalog(&mut bytes)?;
        }
        items.extend(filter(rows));
        let paged = start != 0 || total > LOCAL_SORT_LIMIT;
        // Fetch the remainder of a small library once. For a large one only
        // advance past entirely hidden pages, so there is always a scroll target.
        if next.is_none() || (paged && !items.is_empty()) {
            return Ok(LibraryPage {
                items,
                total,
                next_start: next,
                paged,
            });
        }
        expected = Some(total);
        offset += count;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::future::ready;

    fn rows(start: i32, count: i32) -> Vec<MediaItem> {
        (start..start + count)
            .map(|n| {
                serde_json::from_value(serde_json::json!({
                    "id":n.to_string(), "name":"Movie", "kind": ItemKind::Movie, "genres":[]
                }))
                .unwrap()
            })
            .collect()
    }

    #[tokio::test]
    async fn local_sort_includes_the_threshold_but_large_libraries_return_one_page() {
        for total in [0, 1, 100, 1000, 1001, 120_000] {
            let page = browse(
                0,
                100,
                |start| ready(Ok((rows(start, (total - start).min(100)), total))),
                |v| v,
            )
            .await
            .unwrap();
            assert_eq!(page.total, total);
            assert_eq!(page.paged, total > 1000);
            assert_eq!(
                page.items.len(),
                if total > 1000 { 100 } else { total as usize }
            );
            assert_eq!(page.next_start, (total > 1000).then_some(100));
        }
    }

    #[tokio::test]
    async fn advance_by_raw_count_skip_hidden_pages_and_retry_the_failed_offset() {
        let attempt = |fail| {
            browse(
                100,
                100,
                move |start| {
                    ready(match start {
                        100 => Ok((rows(100, 80), 1001)),
                        180 if fail => Err(Error::Timeout(String::new())),
                        180 => Ok((rows(180, 100), 1001)),
                        _ => panic!("unexpected offset {start}"),
                    })
                },
                |items| items.into_iter().filter(|it| it.id == "200").collect(),
            )
        };
        assert!(attempt(true).await.is_err());
        let page = attempt(false).await.unwrap();
        assert_eq!(page.items.len(), 1);
        assert_eq!(page.next_start, Some(280));
        let last = browse(
            1000,
            100,
            |start| ready(Ok((rows(start, 1), 1001))),
            |_| vec![],
        )
        .await
        .unwrap();
        assert!(last.items.is_empty() && last.next_start.is_none());
    }

    #[tokio::test]
    async fn reject_repeated_and_inconsistent_small_pages() {
        assert!(browse(0, 100, |_| ready(Ok((rows(0, 100), 200))), |v| v)
            .await
            .is_err());
        assert!(browse(
            0,
            100,
            |start| ready(Ok((rows(start, 100), 200 + start))),
            |v| v
        )
        .await
        .is_err());
    }

    #[test]
    fn server_sort_fields_follow_the_stable_clients() {
        use LibrarySort::*;
        assert_eq!(Added.emby(), ("DateCreated,SortName", "Descending"));
        assert_eq!(Name.emby(), ("SortName", "Ascending"));
        assert_eq!(Release.emby().0, "PremiereDate,SortName");
        assert_eq!(Rating.emby().0, "CommunityRating,SortName");
        assert_eq!(
            [Added, Name, Release, Rating].map(|s| s.plex().split(',').next().unwrap()),
            [
                "addedAt:desc",
                "titleSort",
                "originallyAvailableAt:desc",
                "audienceRating:desc"
            ]
        );
        assert_eq!(
            [Added, Name, Release, Rating].map(LibrarySort::fnos),
            [
                ("create_time", "DESC"),
                ("sort_title", "ASC"),
                ("release_date", "DESC"),
                ("vote_average", "DESC")
            ]
        );
    }
}
