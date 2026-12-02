//! Bytes -> text. UTF-8 (lossy) with a Latin-1 fallback, UTF-8/UTF-16 BOMs.

use crate::filters::looks_binary;
use std::borrow::Cow;

/// Decode file bytes. `None` means the file looks binary.
///
/// * UTF-8 BOM is dropped; UTF-16 BOMs switch to UTF-16 (lossy).
/// * NUL in the first 8 KiB -> binary.
/// * Valid UTF-8 is used as is; invalid sequences become U+FFFD, unless more
///   than 1 % of the bytes are invalid, then the whole file is read as Latin-1.
pub fn decode(data: &[u8]) -> Option<Cow<'_, str>> {
    if let Some(rest) = data.strip_prefix(b"\xef\xbb\xbf") {
        return Some(decode_utf8_or_latin1(rest));
    }
    if data.starts_with(b"\xff\xfe") {
        return Some(Cow::Owned(decode_utf16(&data[2..], true)));
    }
    if data.starts_with(b"\xfe\xff") {
        return Some(Cow::Owned(decode_utf16(&data[2..], false)));
    }
    if looks_binary(data) {
        return None;
    }
    Some(decode_utf8_or_latin1(data))
}

/// True if the file starts with a UTF-16 BOM (its bytes are not ASCII-compatible).
pub fn is_utf16(data: &[u8]) -> bool {
    data.starts_with(b"\xff\xfe") || data.starts_with(b"\xfe\xff")
}

fn decode_utf8_or_latin1(data: &[u8]) -> Cow<'_, str> {
    match std::str::from_utf8(data) {
        Ok(s) => Cow::Borrowed(s),
        Err(_) => {
            let invalid: usize = data.utf8_chunks().map(|c| c.invalid().len()).sum();
            if invalid * 100 > data.len() {
                Cow::Owned(data.iter().map(|&b| b as char).collect())
            } else {
                String::from_utf8_lossy(data)
            }
        }
    }
}

fn decode_utf16(data: &[u8], little: bool) -> String {
    let units = data.chunks_exact(2).map(|c| {
        if little {
            u16::from_le_bytes([c[0], c[1]])
        } else {
            u16::from_be_bytes([c[0], c[1]])
        }
    });
    char::decode_utf16(units)
        .map(|r| r.unwrap_or(char::REPLACEMENT_CHARACTER))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plain_utf8_borrowed() {
        let d = decode("héllo\n".as_bytes()).unwrap();
        assert!(matches!(d, Cow::Borrowed(_)));
        assert_eq!(d, "héllo\n");
    }

    #[test]
    fn utf8_bom_dropped() {
        assert_eq!(decode(b"\xef\xbb\xbfabc").unwrap(), "abc");
    }

    #[test]
    fn utf16_boms() {
        let le: Vec<u8> = [0xff, 0xfe]
            .into_iter()
            .chain("hi é".encode_utf16().flat_map(|u| u.to_le_bytes()))
            .collect();
        assert_eq!(decode(&le).unwrap(), "hi é");
        let be: Vec<u8> = [0xfe, 0xff]
            .into_iter()
            .chain("hi é".encode_utf16().flat_map(|u| u.to_be_bytes()))
            .collect();
        assert_eq!(decode(&be).unwrap(), "hi é");
        assert!(is_utf16(&le) && is_utf16(&be) && !is_utf16(b"ab"));
    }

    #[test]
    fn binary_is_none() {
        assert!(decode(b"abc\0def").is_none());
    }

    #[test]
    fn latin1_fallback_when_mostly_invalid() {
        let data = b"caf\xe9 caf\xe9 caf\xe9";
        let s = decode(data).unwrap();
        assert_eq!(s, "café café café");
    }

    #[test]
    fn lossy_when_few_invalid() {
        let mut data = vec![b'a'; 1000];
        data[500] = 0xff;
        let s = decode(&data).unwrap();
        assert!(s.contains('\u{fffd}'));
        assert_eq!(s.chars().count(), 1000);
    }

    #[test]
    fn exactly_one_percent_stays_lossy() {
        let mut data = vec![b'a'; 100];
        data[10] = 0xff; // 1 of 100 = 1 %, not more than 1 %
        let s = decode(&data).unwrap();
        assert!(s.contains('\u{fffd}'));
        let mut data = vec![b'a'; 99];
        data[10] = 0xff; // > 1 %
        assert!(!decode(&data).unwrap().contains('\u{fffd}'));
    }

    #[test]
    fn empty_and_odd_utf16() {
        assert_eq!(decode(b"").unwrap(), "");
        assert_eq!(decode(b"\xff\xfea\x00b").unwrap(), "a");
    }
}
