//! Validate non-secret drafts and routing fields for new native provider records.
//! Not a legacy config importer, HTTP router, or credential parser.

use std::collections::HashSet;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Provider {
    Emby,
    Jellyfin,
    Plex,
    Fnos,
}

/// Fixed error values used by the scalar C draft boundary.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum ProviderDraftError {
    UnknownProvider = -1,
    InvalidLabelLength = -2,
}

/// Accept only the explicit V1 provider codes and a trimmed label of 1–256
/// UTF-8 bytes. The host must validate encoding, trimming and controls first;
/// it sends only the length, never the label itself. Success is metadata-only,
/// not a ready-to-connect provider; registered lines require ProviderRouteV1.
pub fn validate_provider_draft_v1(
    provider_code: i32,
    label_utf8_bytes: i32,
) -> Result<Provider, ProviderDraftError> {
    let provider = match provider_code {
        1 => Provider::Emby,
        2 => Provider::Jellyfin,
        3 => Provider::Plex,
        4 => Provider::Fnos,
        _ => return Err(ProviderDraftError::UnknownProvider),
    };
    if !(1..=256).contains(&label_utf8_bytes) {
        return Err(ProviderDraftError::InvalidLabelLength);
    }
    Ok(provider)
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
    fn draft_codes_are_exact_and_do_not_imply_a_route() {
        for (code, stable_name, provider) in [
            (1, "emby", Provider::Emby),
            (2, "jellyfin", Provider::Jellyfin),
            (3, "plex", Provider::Plex),
            (4, "fnos", Provider::Fnos),
        ] {
            assert_eq!(validate_provider_draft_v1(code, 1), Ok(provider));
            assert_eq!(
                ProviderRouteV1::validate(stable_name, &[], None).err(),
                Some(ProviderConfigError::NoLines)
            );
            assert_eq!(
                ProviderRouteV1::validate(stable_name, &["primary"], None)
                    .unwrap()
                    .provider(),
                provider
            );
        }
        for code in [i32::MIN, -1, 0, 5, i32::MAX] {
            assert_eq!(
                validate_provider_draft_v1(code, 1),
                Err(ProviderDraftError::UnknownProvider)
            );
        }
    }

    #[test]
    fn draft_label_boundary_is_utf8_bytes_and_never_wraps() {
        let label = "放".repeat(85);
        assert_eq!(label.len(), 255);
        for size in [1, label.len() as i32, 256] {
            assert_eq!(validate_provider_draft_v1(1, size), Ok(Provider::Emby));
        }
        for size in [i32::MIN, -1, 0, 257, i32::MAX] {
            assert_eq!(
                validate_provider_draft_v1(1, size),
                Err(ProviderDraftError::InvalidLabelLength)
            );
        }
    }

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
