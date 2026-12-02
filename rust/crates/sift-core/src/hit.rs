//! Result types and the formatting of a matching line (indent stripping,
//! trimming long lines, UTF-16 spans).

use serde::{Deserialize, Serialize};

/// Longest line shown, in characters.
pub const MAX_DISPLAY_LINE: usize = 400;
/// Characters of context kept before the first match when trimming.
pub const TRIM_LEAD: usize = 80;

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct Hit {
    /// 1-based line number.
    pub line: u32,
    /// 1-based UTF-16 column of the first match in the original line.
    pub col: u32,
    pub text: String,
    /// `[start, end)` UTF-16 offsets into `text`.
    pub spans: Vec<[u32; 2]>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct FileResult {
    pub path: String,
    pub matches: u64,
    pub truncated: bool,
    pub hits: Vec<Hit>,
}

pub fn utf16_len(s: &str) -> usize {
    if s.is_ascii() {
        s.len()
    } else {
        s.chars().map(char::len_utf16).sum()
    }
}

/// UTF-16 offsets of byte offsets `offs` into `text`.
fn to_utf16(text: &str, offs: &[usize]) -> Vec<u32> {
    if text.is_ascii() {
        return offs.iter().map(|&o| o as u32).collect();
    }
    let sorted = offs.windows(2).all(|w| w[0] <= w[1]);
    if !sorted {
        return offs
            .iter()
            .map(|&o| utf16_len(&text[..o.min(text.len())]) as u32)
            .collect();
    }
    let mut out = Vec::with_capacity(offs.len());
    let mut byte = 0usize;
    let mut units = 0u32;
    let mut it = text.char_indices().peekable();
    for &o in offs {
        while byte < o {
            match it.next() {
                Some((i, c)) => {
                    byte = i + c.len_utf8();
                    units += c.len_utf16() as u32;
                }
                None => break,
            }
        }
        out.push(units);
    }
    out
}

/// Format one matching line.
///
/// `line` is the line without its line break (a trailing `\r` already removed),
/// `spans` are the match ranges in bytes of `line` (ascending, non-empty list).
pub fn format_hit(line: &str, line_no: u32, spans: &[(usize, usize)]) -> Hit {
    debug_assert!(!spans.is_empty());
    let first = spans.first().map_or(0, |s| s.0).min(line.len());
    let col = utf16_len(&line[..first]) as u32 + 1;

    let indented = matches!(line.as_bytes().first(), Some(b' ' | b'\t'));
    let short = line.len() <= MAX_DISPLAY_LINE || line.chars().count() <= MAX_DISPLAY_LINE;
    if !indented && short {
        let flat: Vec<usize> = spans.iter().flat_map(|&(a, b)| [a, b]).collect();
        let u = to_utf16(line, &flat);
        return Hit {
            line: line_no,
            col,
            text: line.to_string(),
            spans: u.chunks(2).map(|c| [c[0], c[1]]).collect(),
        };
    }

    // Strip leading indentation.
    let ind = line
        .bytes()
        .take_while(|&b| b == b' ' || b == b'\t')
        .count();
    let body = &line[ind..];
    let shifted: Vec<(usize, usize)> = spans
        .iter()
        .map(|&(a, b)| (a.saturating_sub(ind), b.saturating_sub(ind)))
        .collect();

    let total_chars = body.chars().count();
    if total_chars <= MAX_DISPLAY_LINE {
        let flat: Vec<usize> = shifted.iter().flat_map(|&(a, b)| [a, b]).collect();
        let u = to_utf16(body, &flat);
        return Hit {
            line: line_no,
            col,
            text: body.to_string(),
            spans: u.chunks(2).map(|c| [c[0], c[1]]).collect(),
        };
    }

    // Trim to a window of MAX_DISPLAY_LINE chars around the first match.
    let first_b = shifted[0].0.min(body.len());
    let first_chars = body[..first_b].chars().count();
    let offset = first_chars.saturating_sub(TRIM_LEAD);
    let wstart = body
        .char_indices()
        .nth(offset)
        .map_or(body.len(), |(i, _)| i);
    let wend = if offset + MAX_DISPLAY_LINE >= total_chars {
        body.len()
    } else {
        body.char_indices()
            .nth(offset + MAX_DISPLAY_LINE)
            .map_or(body.len(), |(i, _)| i)
    };
    let prefix = if offset > 0 { "\u{2026}" } else { "" };
    let suffix = if offset + MAX_DISPLAY_LINE < total_chars {
        "\u{2026}"
    } else {
        ""
    };
    let window = &body[wstart..wend];
    let mut text = String::with_capacity(window.len() + 6);
    text.push_str(prefix);
    text.push_str(window);
    text.push_str(suffix);

    let mut flat = Vec::new();
    for &(a, b) in &shifted {
        let hi = b.min(wend);
        if a >= wstart && a < hi {
            flat.push(prefix.len() + (a - wstart));
            flat.push(prefix.len() + (hi - wstart));
        }
    }
    let u = to_utf16(&text, &flat);
    Hit {
        line: line_no,
        col,
        text,
        spans: u.chunks(2).map(|c| [c[0], c[1]]).collect(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn plain_line() {
        let h = format_hit("class Player : Mono", 12, &[(6, 12)]);
        assert_eq!(h.line, 12);
        assert_eq!(h.col, 7);
        assert_eq!(h.text, "class Player : Mono");
        assert_eq!(h.spans, vec![[6, 12]]);
    }

    #[test]
    fn indent_stripped_but_col_is_original() {
        let h = format_hit("        return 'hello hello'", 2, &[(16, 21), (22, 27)]);
        assert_eq!(h.text, "return 'hello hello'");
        assert_eq!(h.spans, vec![[8, 13], [14, 19]]);
        assert_eq!(h.col, 17);
    }

    #[test]
    fn tabs_stripped() {
        let h = format_hit("\t\tfoo", 1, &[(2, 5)]);
        assert_eq!(h.text, "foo");
        assert_eq!(h.spans, vec![[0, 3]]);
        assert_eq!(h.col, 3);
    }

    #[test]
    fn utf16_with_emoji_and_cjk() {
        // 😀 is 4 UTF-8 bytes, 2 UTF-16 units
        let line = "a😀b日本hello";
        let start = line.find("hello").unwrap();
        let h = format_hit(line, 1, &[(start, start + 5)]);
        // a(1) + emoji(2) + b(1) + 日本(2) = 6
        assert_eq!(h.spans, vec![[6, 11]]);
        assert_eq!(h.col, 7);
        let s = line.find('b').unwrap();
        let h = format_hit(line, 1, &[(s, s + 1)]);
        assert_eq!(h.spans, vec![[3, 4]]);
    }

    #[test]
    fn match_is_emoji() {
        let line = "x😀y😀z";
        let a = line.find('😀').unwrap();
        let b = line.rfind('😀').unwrap();
        let h = format_hit(line, 3, &[(a, a + 4), (b, b + 4)]);
        assert_eq!(h.spans, vec![[1, 3], [4, 6]]);
        assert_eq!(h.col, 2);
    }

    #[test]
    fn long_line_trimmed_around_match() {
        let line = format!("{}hello{}", "x".repeat(5000), "y".repeat(5000));
        let h = format_hit(&line, 1, &[(5000, 5005)]);
        assert!(h.text.starts_with('\u{2026}'));
        assert!(h.text.ends_with('\u{2026}'));
        // 1 + 400 + 1 chars
        assert_eq!(h.text.chars().count(), 402);
        let [a, b] = h.spans[0];
        let units: Vec<u16> = h.text.encode_utf16().collect();
        assert_eq!(
            String::from_utf16(&units[a as usize..b as usize]).unwrap(),
            "hello"
        );
        assert_eq!(a, 1 + 80);
        assert_eq!(h.col, 5001);
    }

    #[test]
    fn long_line_match_near_start_has_no_prefix() {
        let line = format!("ab hello{}", "y".repeat(1000));
        let h = format_hit(&line, 1, &[(3, 8)]);
        assert!(!h.text.starts_with('\u{2026}'));
        assert!(h.text.ends_with('\u{2026}'));
        assert_eq!(h.spans, vec![[3, 8]]);
        assert_eq!(h.text.chars().count(), 401);
    }

    #[test]
    fn long_line_match_near_end_has_no_suffix() {
        let line = format!("{}hello", "y".repeat(1000));
        let h = format_hit(&line, 1, &[(1000, 1005)]);
        assert!(h.text.starts_with('\u{2026}'));
        assert!(!h.text.ends_with('\u{2026}'));
        let [a, b] = h.spans[0];
        let units: Vec<u16> = h.text.encode_utf16().collect();
        assert_eq!(
            String::from_utf16(&units[a as usize..b as usize]).unwrap(),
            "hello"
        );
    }

    #[test]
    fn long_line_other_spans_clipped_to_window() {
        let line = format!("hello {} hello", "y".repeat(2000));
        let end = line.len();
        let h = format_hit(&line, 1, &[(0, 5), (end - 5, end)]);
        assert_eq!(h.spans.len(), 1);
        assert_eq!(h.spans[0], [0, 5]);
    }

    #[test]
    fn long_cjk_line_counts_chars_not_bytes() {
        // 300 CJK chars = 900 bytes but <= 400 chars: not trimmed
        let line = "日".repeat(300);
        let h = format_hit(&line, 1, &[(0, 3)]);
        assert_eq!(h.text, line);
        let line = "日".repeat(500);
        let h = format_hit(&line, 1, &[(0, 3)]);
        assert_eq!(h.text.chars().count(), 401);
        assert_eq!(h.spans, vec![[0, 1]]);
    }

    #[test]
    fn indent_and_long() {
        let line = format!("    {}needle{}", "a".repeat(600), "b".repeat(600));
        let s = 4 + 600;
        let h = format_hit(&line, 9, &[(s, s + 6)]);
        assert!(!h.text.starts_with(' '));
        let [a, b] = h.spans[0];
        let units: Vec<u16> = h.text.encode_utf16().collect();
        assert_eq!(
            String::from_utf16(&units[a as usize..b as usize]).unwrap(),
            "needle"
        );
        assert_eq!(h.col, 605);
    }

    #[test]
    fn serde_shape() {
        let r = FileResult {
            path: "a".into(),
            matches: 3,
            truncated: false,
            hits: vec![Hit {
                line: 1,
                col: 2,
                text: "t".into(),
                spans: vec![[0, 1]],
            }],
        };
        let v = serde_json::to_value(&r).unwrap();
        assert_eq!(v["hits"][0]["spans"][0][1], 1);
        assert_eq!(v["matches"], 3);
    }
}
