//! QR codes for the pages a phone opens (接收配置): the host only draws squares.
use qrcodegen::{QrCode, QrCodeEcc};

use crate::Error;

#[derive(Clone, Debug, PartialEq, uniffi::Record)]
pub struct QrMatrix {
    /// Squares per side, without the quiet zone around them.
    pub size: i32,
    /// Row by row; true = dark.
    pub dark: Vec<bool>,
}

#[uniffi::export]
pub fn qr_matrix(text: String) -> Result<QrMatrix, Error> {
    let code = QrCode::encode_text(&text, QrCodeEcc::Medium)
        .map_err(|e| Error::InvalidArgument(format!("qr: {e}")))?;
    let size = code.size();
    let dark = (0..size * size)
        .map(|i| code.get_module(i % size, i / size))
        .collect();
    Ok(QrMatrix { size, dark })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finder_patterns_stand_in_three_corners() {
        let q = qr_matrix("http://192.168.1.10:8090/?c=1234".into()).unwrap();
        assert_eq!(q.dark.len() as i32, q.size * q.size);
        let at = |x: i32, y: i32| q.dark[(y * q.size + x) as usize];
        for (x, y) in [(0, 0), (q.size - 7, 0), (0, q.size - 7)] {
            assert!(at(x, y) && at(x + 6, y + 6) && at(x + 3, y + 3) && !at(x + 1, y + 1));
        }
        assert!(qr_matrix("x".repeat(5000)).is_err());
    }
}
