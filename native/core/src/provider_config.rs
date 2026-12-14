//! Validate the non-secret routing fields of a new native provider record.
//! Not a legacy config importer, HTTP router, or credential parser.

use std::collections::HashSet;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Provider {
    Emby,
    Jellyfin,
    Plex,
    Fnos,
}

/// Diagnostics carry only a reason and, where applicable, a zero-based field
/// position. They do not echo an input value.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ProviderConfigError {
    UnknownProvider,
    NoLines,
    InvalidLineId(usize),
    DuplicateLineId(usize),
    InvalidPinnedLineId,
    PinnedLineMissing,
}

/// Provider and ordered, host-generated line IDs for one immutable config
/// snapshot. Keeping the slice borrowed prevents using a validated line index
/// after that snapshot is edited. Deliberately not a Debug/serialization type.
pub struct ProviderRouteV1<'a> {
    provider: Provider,
    line_ids: &'a [&'a str],
    pinned: Option<usize>,
}

impl<'a> ProviderRouteV1<'a> {
    /// Only pass non-secret fields of new native data, not legacy JSON or raw
    /// endpoint URLs. Names mirror stable Dart ServerType, but unknown values
    /// and stale pins require explicit handling rather than silent fallback.
    pub fn validate(
        provider: &str,
        line_ids: &'a [&'a str],
        pinned_line_id: Option<&str>,
    ) -> Result<Self, ProviderConfigError> {
        use ProviderConfigError as E;

        let provider = match provider {
            "emby" => Provider::Emby,
            "jellyfin" => Provider::Jellyfin,
            "plex" => Provider::Plex,
            "fnos" => Provider::Fnos,
            _ => return Err(E::UnknownProvider),
        };
        if line_ids.is_empty() {
            return Err(E::NoLines);
        }
        if pinned_line_id.is_some_and(|id| !valid_line_id(id)) {
            return Err(E::InvalidPinnedLineId);
        }

        let mut seen = HashSet::new();
        let mut pinned = None;
        for (i, &id) in line_ids.iter().enumerate() {
            if !valid_line_id(id) {
                return Err(E::InvalidLineId(i));
            }
            if !seen.insert(id) {
                return Err(E::DuplicateLineId(i));
            }
            if Some(id) == pinned_line_id {
                pinned = Some(i);
            }
        }
        if pinned.is_none() && pinned_line_id.is_some() {
            return Err(E::PinnedLineMissing);
        }
        Ok(Self {
            provider,
            line_ids,
            pinned,
        })
    }

    pub fn provider(&self) -> Provider {
        self.provider
    }

    /// Preserve registered order; deciding the automatic line is separate.
    pub fn line_ids(&self) -> &'a [&'a str] {
        self.line_ids
    }

    /// None means automatic, never an unknown or unvalidated pinned line.
    pub fn pinned_line_id(&self) -> Option<&'a str> {
        self.pinned.map(|i| self.line_ids[i])
    }
}

fn valid_line_id(id: &str) -> bool {
    !id.is_empty() && id.trim() == id && !id.chars().any(char::is_control)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn provider_identifiers_match_the_stable_enum_without_silent_default() {
        for (name, expected) in [
            ("emby", Provider::Emby),
            ("jellyfin", Provider::Jellyfin),
            ("plex", Provider::Plex),
            ("fnos", Provider::Fnos),
        ] {
            assert_eq!(
                ProviderRouteV1::validate(name, &["primary"], None)
                    .unwrap()
                    .provider(),
                expected
            );
        }
        for invalid in ["", "Plex", "jellyfin ", "future-provider"] {
            assert_eq!(
                ProviderRouteV1::validate(invalid, &["primary"], None).err(),
                Some(ProviderConfigError::UnknownProvider)
            );
        }
    }

    #[test]
    fn pinned_line_uses_identity_while_automatic_preserves_registered_order() {
        let lines = ["Primary", "primary", "备用"];
        let automatic = ProviderRouteV1::validate("emby", &lines, None).unwrap();
        assert_eq!(automatic.line_ids(), &lines);
        assert_eq!(automatic.pinned_line_id(), None);

        for order in [lines, ["备用", "Primary", "primary"]] {
            let pinned = ProviderRouteV1::validate("emby", &order, Some("primary")).unwrap();
            assert_eq!(pinned.pinned_line_id(), Some("primary"));
            assert_eq!(pinned.line_ids(), &order);
        }
        assert_eq!(
            ProviderRouteV1::validate("emby", &lines, Some("removed")).err(),
            Some(ProviderConfigError::PinnedLineMissing)
        );
    }

    #[test]
    fn ambiguity_or_invalid_lines_fail_the_entire_record() {
        use ProviderConfigError as E;
        for (lines, pin, error) in [
            (&[][..], None, E::NoLines),
            (&["primary", "primary"], None, E::DuplicateLineId(1)),
            (
                &["primary", "backup", "backup"],
                Some("primary"),
                E::DuplicateLineId(2),
            ),
            (&["", "primary"], Some("primary"), E::InvalidLineId(0)),
            (
                &["primary", "bad\u{1}line"],
                Some("primary"),
                E::InvalidLineId(1),
            ),
            (&["primary", "backup "], None, E::InvalidLineId(1)),
            (&["primary"], Some(""), E::InvalidPinnedLineId),
            (&["primary"], Some("primary\n"), E::InvalidPinnedLineId),
        ] {
            assert_eq!(
                ProviderRouteV1::validate("jellyfin", lines, pin).err(),
                Some(error)
            );
        }
    }
}
