//! Pictures for the seek bar: the frame at the place a viewer is about to
//! jump to. Servers make them ahead of time, in one of two shapes:
//! - Jellyfin 10.9+ "trickplay": JPEG sheets of columns x rows frames, each
//!   fetched when a place on it is first looked at;
//! - Emby and Plex: one BIF file (Roku's format), a run of small JPEGs.
//!
//! Decoding stays with the app; this says which JPEG and which part of it.
use std::time::Duration;

use serde_json::Value;

use crate::emby::EmbyClient;
use crate::Error;

/// A BIF of a long film is several megabytes; slower than an ordinary answer.
pub(crate) const BIF_TIMEOUT: Duration = Duration::from_secs(120);
/// Nobody's previews are this large; a wrong answer must not fill the memory.
pub(crate) const MAX_BYTES: usize = 128 * 1024 * 1024;
const WANTED_WIDTH: i64 = 320;

/// Where the frame of a moment is: JPEG number `sheet`, and the rectangle in
/// it. A zero `width` means the whole JPEG.
#[derive(Clone, Copy, Debug, PartialEq, Eq, uniffi::Record)]
pub struct PreviewCell {
    pub sheet: u32,
    pub x: u32,
    pub y: u32,
    pub width: u32,
    pub height: u32,
}

/// Jellyfin's TrickplayInfo of one width.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Tiles {
    pub width: u32,
    pub height: u32,
    pub columns: u32,
    pub rows: u32,
    pub count: u32,
    pub interval_ms: i64,
}

impl Tiles {
    /// Different cuts can have unrelated timelines. A legacy request without
    /// a source ID is unambiguous only if the server reports one version.
    pub fn parse(json: &Value, source_id: &str) -> Option<Self> {
        let sources = json.as_object()?;
        let source = if source_id.is_empty() && sources.len() == 1 {
            sources.values().next()?
        } else {
            sources.get(source_id)?
        };
        let number = |v: &Value, key: &str| {
            v[key]
                .as_i64()
                .filter(|n| (1..=i64::from(i32::MAX)).contains(n))
        };
        source
            .as_object()?
            .values()
            .filter_map(|v| {
                Some(Self {
                    width: number(v, "Width")? as u32,
                    height: number(v, "Height")? as u32,
                    columns: number(v, "TileWidth")? as u32,
                    rows: number(v, "TileHeight")? as u32,
                    count: number(v, "ThumbnailCount")? as u32,
                    interval_ms: number(v, "Interval")?,
                })
            })
            .min_by_key(|t| (i64::from(t.width) - WANTED_WIDTH).abs())
    }

    fn cell(&self, ms: i64) -> PreviewCell {
        let index = (ms.max(0) / self.interval_ms).min(i64::from(self.count) - 1) as u64;
        let per_sheet = u64::from(self.columns) * u64::from(self.rows);
        let within = index % per_sheet;
        let columns = u64::from(self.columns);
        PreviewCell {
            sheet: (index / per_sheet) as u32,
            x: ((within % columns) as u32).saturating_mul(self.width),
            y: ((within / columns) as u32).saturating_mul(self.height),
            width: self.width,
            height: self.height,
        }
    }
}

/// The frames of a BIF file: when each is from and where its JPEG lies.
pub struct Bif {
    bytes: Vec<u8>,
    times: Vec<i64>,
    /// One more than `times`: the last is where the data ends.
    offsets: Vec<usize>,
}

impl Bif {
    const MAGIC: [u8; 8] = [0x89, 0x42, 0x49, 0x46, 0x0d, 0x0a, 0x1a, 0x0a];

    /// 8 bytes of magic, version, count, milliseconds per time unit (0 means
    /// 1000), and from byte 64 the index: little-endian (time, offset) pairs,
    /// closed by one more that holds the end of the data. None for anything else.
    pub fn parse(bytes: Vec<u8>) -> Option<Self> {
        if bytes.get(..8)? != Self::MAGIC {
            return None;
        }
        let word = |at: usize| {
            let b = bytes.get(at..at.checked_add(4)?)?;
            Some(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
        };
        let count = word(12)? as usize;
        let unit = match word(16)? {
            0 => 1000,
            n => i64::from(n),
        };
        // The whole index has to be there before anything is set aside for it.
        if count == 0 || count.checked_add(1)?.checked_mul(8)?.checked_add(64)? > bytes.len() {
            return None;
        }
        let mut times = Vec::with_capacity(count);
        let mut offsets = Vec::with_capacity(count + 1);
        for i in 0..=count {
            let time = word(64 + i * 8)?;
            let offset = word(68 + i * 8)? as usize;
            if offset > bytes.len() || offsets.last().is_some_and(|last| offset < *last) {
                return None;
            }
            offsets.push(offset);
            if i < count {
                if time == u32::MAX {
                    return None;
                }
                let ms = i64::from(time).checked_mul(unit)?;
                // partition_point needs a nondecreasing timeline. Keep equal
                // timestamps: the last frame at that time wins.
                if times.last().is_some_and(|last| *last > ms) {
                    return None;
                }
                times.push(ms);
            }
        }
        Some(Self {
            bytes,
            times,
            offsets,
        })
    }

    /// The last frame not after `ms`.
    fn index(&self, ms: i64) -> usize {
        self.times.partition_point(|t| *t <= ms).saturating_sub(1)
    }

    fn frame(&self, index: usize) -> Option<&[u8]> {
        self.bytes
            .get(*self.offsets.get(index)?..*self.offsets.get(index + 1)?)
    }
}

enum Kind {
    Tiles {
        client: Box<EmbyClient>,
        item: String,
        source: String,
        tiles: Tiles,
    },
    Bif(Bif),
}

/// The preview pictures of one file. Keep it while the file plays.
#[derive(uniffi::Object)]
pub struct Previews(Kind);

impl Previews {
    pub(crate) fn tiles(client: EmbyClient, item: &str, source: &str, tiles: Tiles) -> Self {
        Self(Kind::Tiles {
            client: Box::new(client),
            item: item.to_owned(),
            source: source.to_owned(),
            tiles,
        })
    }

    pub(crate) fn bif(bif: Bif) -> Self {
        Self(Kind::Bif(bif))
    }
}

#[uniffi::export(async_runtime = "tokio")]
impl Previews {
    /// Which picture to show for a place in the file.
    pub fn cell(&self, position_ms: i64) -> PreviewCell {
        match &self.0 {
            Kind::Tiles { tiles, .. } => tiles.cell(position_ms),
            Kind::Bif(bif) => PreviewCell {
                sheet: bif.index(position_ms) as u32,
                x: 0,
                y: 0,
                width: 0,
                height: 0,
            },
        }
    }

    /// The JPEG `cell` named. Keep the last few: a sheet holds many frames.
    pub async fn sheet(&self, sheet: u32) -> Result<Vec<u8>, Error> {
        match &self.0 {
            Kind::Tiles {
                client,
                item,
                source,
                tiles,
            } => client.preview_sheet(item, source, tiles.width, sheet).await,
            Kind::Bif(bif) => bif
                .frame(sheet as usize)
                .map(<[u8]>::to_vec)
                .ok_or_else(|| Error::InvalidArgument(format!("no preview {sheet}"))),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    fn bif(unit: u32, frames: &[(u32, &[u8])]) -> Vec<u8> {
        let mut out = Bif::MAGIC.to_vec();
        out.extend(0u32.to_le_bytes());
        out.extend((frames.len() as u32).to_le_bytes());
        out.extend(unit.to_le_bytes());
        out.resize(64, 0);
        let mut at = 64 + (frames.len() + 1) * 8;
        for (time, data) in frames {
            out.extend(time.to_le_bytes());
            out.extend((at as u32).to_le_bytes());
            at += data.len();
        }
        out.extend(u32::MAX.to_le_bytes());
        out.extend((at as u32).to_le_bytes());
        for (_, data) in frames {
            out.extend(*data);
        }
        out
    }

    #[test]
    fn bif_frames_are_found_by_time() {
        let b = Bif::parse(bif(0, &[(0, b"a"), (10, b"bb"), (20, b"ccc")])).unwrap();
        assert_eq!(b.index(-5), 0);
        assert_eq!(b.index(9_999), 0);
        assert_eq!(b.index(10_000), 1);
        assert_eq!(b.index(9_000_000), 2);
        assert_eq!(b.frame(1), Some(&b"bb"[..]));
        assert_eq!(b.frame(2), Some(&b"ccc"[..]));
        assert_eq!(b.frame(3), None);
        let half = Bif::parse(bif(500, &[(0, b"a"), (3, b"b")])).unwrap();
        assert_eq!(half.index(1_499), 0);
        assert_eq!(half.index(1_500), 1);
    }

    #[test]
    fn bif_seeks_require_ordered_representable_timestamps() {
        let unsorted = bif(1000, &[(0, b"a"), (20, b"b"), (10, b"c")]);
        assert!(Bif::parse(unsorted).is_none());
        let boundary = 1u32 << 31;
        assert!(Bif::parse(bif(u32::MAX, &[(boundary + 1, b"a")])).is_none());
        let valid = bif(u32::MAX, &[(0, b"a"), (boundary, b"b"), (boundary, b"c")]);
        let b = Bif::parse(valid).unwrap();
        let at = i64::from(boundary) * i64::from(u32::MAX);
        assert_eq!(b.index(at - 1), 0);
        assert_eq!(b.index(at), 2);
    }

    #[test]
    fn a_broken_bif_is_refused() {
        let good = bif(0, &[(0, b"a"), (10, b"bb")]);
        assert!(Bif::parse(good.clone()).is_some());
        assert!(Bif::parse(vec![]).is_none());
        assert!(Bif::parse(b"<html>not found</html>".to_vec()).is_none());
        assert!(Bif::parse(good[..70].to_vec()).is_none()); // cut in the index
        assert!(Bif::parse(good[..good.len() - 1].to_vec()).is_none()); // cut in the data
        let mut many = good.clone();
        many[12..16].copy_from_slice(&u32::MAX.to_le_bytes());
        assert!(Bif::parse(many).is_none());
        let mut back = good;
        back[76..80].copy_from_slice(&1u32.to_le_bytes()); // offsets run backwards
        assert!(Bif::parse(back).is_none());
        assert!(Bif::parse(bif(0, &[])).is_none());
    }

    #[test]
    fn tiles_take_the_width_nearest_to_320_of_the_right_source() {
        let info = |w: i64| json!({"Width": w, "Height": w * 9 / 16, "TileWidth": 10, "TileHeight": 10, "ThumbnailCount": 250, "Interval": 10000});
        let field = json!({"other": {"160": info(160)}, "s1": {"640": info(640), "320": info(320), "0": {"Width": 0}}});
        let t = Tiles::parse(&field, "s1").unwrap();
        assert_eq!((t.width, t.height), (320, 180));
        assert!(Tiles::parse(&field, "gone").is_none());
        assert!(Tiles::parse(&field, "").is_none());
        assert_eq!(
            Tiles::parse(&json!({"only": {"160": info(160)}}), "")
                .unwrap()
                .width,
            160
        );
        for nothing in [
            json!(null),
            json!({}),
            json!({"s1": {}}),
            json!({"s1": {"320": {"Width": 320}}}),
        ] {
            assert!(Tiles::parse(&nothing, "s1").is_none(), "{nothing}");
        }
        let cell = |ms| {
            let c = t.cell(ms);
            (c.sheet, c.x, c.y)
        };
        assert_eq!(cell(-1), (0, 0, 0));
        assert_eq!(cell(9_999), (0, 0, 0));
        assert_eq!(cell(130_000), (0, 960, 180)); // the 14th frame: 2nd row, 4th
        assert_eq!(cell(1_000_000), (1, 0, 0));
        assert_eq!(cell(i64::MAX), (2, 2880, 720)); // the last of 250
    }
}
