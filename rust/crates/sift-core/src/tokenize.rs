//! Tokenizer. See docs/DESIGN.md: a token is a maximal run of `[A-Za-z0-9_]`
//! bytes or a maximal run of non-ASCII bytes (`>= 0x80`), lowercased with ASCII
//! rules. Tokens longer than `MAX_TOKEN` bytes are not put in the dictionary.

pub const MAX_TOKEN: usize = 64;

pub const CLASS_NONE: u8 = 0;
pub const CLASS_ASCII: u8 = 1;
pub const CLASS_HIGH: u8 = 2;

const fn build_table() -> [u8; 256] {
    let mut t = [0u8; 256];
    let mut i = 0;
    while i < 256 {
        let b = i as u8;
        t[i] = if b.is_ascii_alphanumeric() || b == b'_' {
            CLASS_ASCII
        } else if b >= 0x80 {
            CLASS_HIGH
        } else {
            CLASS_NONE
        };
        i += 1;
    }
    t
}

static CLASS: [u8; 256] = build_table();

#[inline(always)]
pub fn class_of(b: u8) -> u8 {
    CLASS[b as usize]
}

/// Call `f(token)` for each token of `text` (slices of `text`, case untouched).
#[inline]
pub fn for_each_token<'a>(text: &'a [u8], mut f: impl FnMut(&'a [u8])) {
    let n = text.len();
    let mut i = 0;
    while i < n {
        let c = CLASS[text[i] as usize];
        if c == CLASS_NONE {
            i += 1;
            continue;
        }
        let mut j = i + 1;
        while j < n && CLASS[text[j] as usize] == c {
            j += 1;
        }
        f(&text[i..j]);
        i = j;
    }
}

/// Token spans `(start, end, class)` of `text`.
pub fn token_spans(text: &[u8]) -> Vec<(usize, usize, u8)> {
    let mut out = Vec::new();
    let n = text.len();
    let mut i = 0;
    while i < n {
        let c = CLASS[text[i] as usize];
        if c == CLASS_NONE {
            i += 1;
            continue;
        }
        let mut j = i + 1;
        while j < n && CLASS[text[j] as usize] == c {
            j += 1;
        }
        out.push((i, j, c));
        i = j;
    }
    out
}

/// ASCII-lowercase `src` into `dst` (replacing its contents). Offsets are
/// preserved (ASCII lowercasing never changes a byte count).
pub fn lowercase_into(src: &[u8], dst: &mut Vec<u8>) {
    dst.clear();
    dst.extend_from_slice(src);
    dst.make_ascii_lowercase();
}

/// Lowercased tokens (owned) - convenient for tests and the planner.
pub fn tokens_of(text: &[u8]) -> Vec<Vec<u8>> {
    let mut v = Vec::new();
    for_each_token(text, |t| v.push(t.to_ascii_lowercase()));
    v
}

#[cfg(test)]
mod tests {
    use super::*;

    fn toks(s: &str) -> Vec<String> {
        tokens_of(s.as_bytes())
            .into_iter()
            .map(|t| String::from_utf8(t).unwrap())
            .collect()
    }

    #[test]
    fn basic() {
        assert_eq!(
            toks("PlayerController.Update(x)"),
            ["playercontroller", "update", "x"]
        );
    }

    #[test]
    fn digits_underscores() {
        assert_eq!(toks("foo_bar9 _x 12"), ["foo_bar9", "_x", "12"]);
    }

    #[test]
    fn unicode_runs_are_separate_tokens() {
        assert_eq!(toks("café"), ["caf", "é"]);
        assert_eq!(toks("日本語 text"), ["日本語", "text"]);
        assert_eq!(toks("a→b"), ["a", "→", "b"]);
        assert_eq!(toks("ÉA"), ["É", "a"]);
    }

    #[test]
    fn empty_and_punct() {
        assert!(toks("").is_empty());
        assert!(toks("->{}()  \n\t").is_empty());
    }

    #[test]
    fn long_tokens_reported() {
        let t64 = "a".repeat(64);
        let t65 = "b".repeat(65);
        let text = format!("{t64} {t65}");
        let mut lens = vec![];
        for_each_token(text.as_bytes(), |t| lens.push(t.len()));
        assert_eq!(lens, vec![64, 65]);
        assert!(lens[0] <= MAX_TOKEN && lens[1] > MAX_TOKEN);
    }

    #[test]
    fn spans() {
        let s = token_spans(b"ab-cd");
        assert_eq!(s, vec![(0, 2, CLASS_ASCII), (3, 5, CLASS_ASCII)]);
        let s = token_spans("é1".as_bytes());
        assert_eq!(s, vec![(0, 2, CLASS_HIGH), (2, 3, CLASS_ASCII)]);
    }

    #[test]
    fn lowercase_preserves_offsets() {
        let mut d = Vec::new();
        lowercase_into("ABÇ".as_bytes(), &mut d);
        assert_eq!(d, "abÇ".as_bytes());
    }
}
