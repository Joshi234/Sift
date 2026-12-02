//! Matching text for a query, line by line.
//!
//! Semantics (identical for every code path, and the contract of the
//! differential tests):
//! * the text is split at `\n`; one trailing `\r` is not part of the line;
//! * a match never spans lines; empty matches are ignored;
//! * literal, case-insensitive with an ASCII query: ASCII case folding;
//!   with a non-ASCII query: Unicode case folding (compiled as a regex);
//! * whole word: the characters around the match must not be alphanumeric or
//!   `_` (Unicode), the same as `(?<!\w)(?:q)(?!\w)`;
//! * matches are non-overlapping, leftmost first.

use crate::error::{Error, Result};
use crate::plan::{clause_score, needs};
use crate::tokenize::lowercase_into;
use aho_corasick::AhoCorasick;
use regex::{Regex, RegexBuilder};

/// Most spans collected for one line (matches are still all counted).
pub const SPAN_CAP: usize = 512;

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct QuerySpec {
    pub query: String,
    /// Match case.
    pub case: bool,
    /// Whole word.
    pub word: bool,
    pub regex: bool,
}

/// A matching line handed to the caller.
pub struct LineMatch<'a> {
    /// 1-based line number in the file.
    pub line_no: u32,
    /// The line without line break / trailing `\r`.
    pub line: &'a str,
    /// Match ranges in bytes of `line` (at most `SPAN_CAP`).
    pub spans: &'a [(usize, usize)],
    /// Number of matches in the line.
    pub count: u64,
}

/// Per-thread scratch buffers.
#[derive(Default)]
pub struct Scratch {
    lower: Vec<u8>,
    spans: Vec<(usize, usize)>,
}

pub struct Lit {
    needle: Vec<u8>,
    ci: bool,
    word: bool,
    never: bool,
    finder: memchr::memmem::Finder<'static>,
}

pub struct Rx {
    re: Regex,
    word: bool,
    prefilter: Option<AhoCorasick>,
}

pub enum Matcher {
    Literal(Lit),
    Regex(Rx),
}

#[inline]
pub fn is_word_char(c: char) -> bool {
    // the same definition as the regex engine's Unicode `\w`
    regex_syntax::is_word_character(c)
}

fn regex_error(e: &regex::Error) -> Error {
    let s = e.to_string();
    let msg = s.rsplit("error: ").next().unwrap_or(&s).trim().to_string();
    Error::Query(format!("invalid regex: {msg}"))
}

fn build_regex(src: &str, case: bool) -> Result<Regex> {
    RegexBuilder::new(src)
        .case_insensitive(!case)
        .size_limit(64 << 20)
        .dfa_size_limit(64 << 20)
        .build()
        .map_err(|e| regex_error(&e))
}

impl Matcher {
    pub fn new(spec: &QuerySpec) -> Result<Matcher> {
        if spec.query.is_empty() {
            return Err(Error::Query("Empty search".into()));
        }
        if !spec.regex && (spec.case || spec.query.is_ascii()) {
            let mut needle = spec.query.as_bytes().to_vec();
            let ci = !spec.case;
            if ci {
                needle.make_ascii_lowercase();
            }
            let finder = memchr::memmem::Finder::new(&needle).into_owned();
            return Ok(Matcher::Literal(Lit {
                never: needle.contains(&b'\n'),
                needle,
                ci,
                word: spec.word,
                finder,
            }));
        }
        let src = if spec.regex {
            spec.query.clone()
        } else {
            regex::escape(&spec.query)
        };
        build_regex(&src, spec.case)?; // validates the user's pattern on its own
        let re = if spec.word {
            build_regex(&format!("({src})(?:\\W|$)"), spec.case)?
        } else {
            build_regex(&src, spec.case)?
        };
        // Literal prefilter: every match contains one alternative of the best clause.
        let mut prefilter = None;
        if let Ok(n) = needs(spec) {
            let best = n
                .clauses
                .iter()
                .map(|c| (clause_score_alts(c), c))
                .max_by_key(|(s, c)| (*s, std::cmp::Reverse(c.len())));
            if let Some((_, clause)) = best {
                let min_len = clause.iter().map(|a| a.bytes.len()).min().unwrap_or(0);
                if min_len >= 2 && clause.len() <= 32 {
                    prefilter = AhoCorasick::builder()
                        .ascii_case_insensitive(true)
                        .build(clause.iter().map(|a| a.bytes.clone()))
                        .ok();
                }
            }
        }
        Ok(Matcher::Regex(Rx {
            re,
            word: spec.word,
            prefilter,
        }))
    }

    /// Scan `text` (a whole file or a chunk starting at a line boundary).
    /// `first_line` is the 0-based index of the text's first line in the file.
    pub fn scan(
        &self,
        text: &str,
        first_line: u32,
        scratch: &mut Scratch,
        f: &mut dyn FnMut(LineMatch<'_>),
    ) {
        match self {
            Matcher::Literal(l) => scan_literal(l, text, first_line, scratch, f),
            Matcher::Regex(r) => scan_regex(r, text, first_line, scratch, f),
        }
    }

    /// First byte string a raw file must contain (ASCII needles only), used to
    /// reject files before decoding them.
    pub fn raw_prefilter(&self) -> Option<RawFilter<'_>> {
        match self {
            Matcher::Literal(l) if l.needle.is_ascii() && !l.never => Some(RawFilter::Literal(l)),
            Matcher::Regex(r) => r.prefilter.as_ref().map(RawFilter::Ac),
            _ => None,
        }
    }
}

fn clause_score_alts(c: &[crate::plan::Alt]) -> usize {
    clause_score(&c.iter().map(|a| a.bytes.clone()).collect::<Vec<_>>())
}

/// A cheap check on undecoded bytes: false means the file cannot match.
/// (Only valid for files that are not UTF-16.)
pub enum RawFilter<'a> {
    Literal(&'a Lit),
    Ac(&'a AhoCorasick),
}

impl RawFilter<'_> {
    pub fn may_match(&self, data: &[u8], scratch: &mut Scratch) -> bool {
        match self {
            RawFilter::Literal(l) => {
                if l.ci {
                    lowercase_into(data, &mut scratch.lower);
                    l.finder.find(&scratch.lower).is_some()
                } else {
                    l.finder.find(data).is_some()
                }
            }
            RawFilter::Ac(ac) => ac.find(data).is_some(),
        }
    }
}

#[inline]
fn line_start(tb: &[u8], s: usize) -> usize {
    memchr::memrchr(b'\n', &tb[..s]).map_or(0, |p| p + 1)
}

/// `(line end excluding `\n`, content end excluding a trailing `\r`)`.
#[inline]
fn line_ends(tb: &[u8], from: usize, ls: usize) -> (usize, usize) {
    let raw = memchr::memchr(b'\n', &tb[from..]).map_or(tb.len(), |p| from + p);
    let le = if raw > ls && tb[raw - 1] == b'\r' {
        raw - 1
    } else {
        raw
    };
    (raw, le)
}

fn boundary_ok(text: &str, s: usize, e: usize) -> bool {
    let before = text[..s].chars().next_back();
    let after = text[e..].chars().next();
    !before.is_some_and(is_word_char) && !after.is_some_and(is_word_char)
}

fn scan_literal(
    l: &Lit,
    text: &str,
    first_line: u32,
    scratch: &mut Scratch,
    f: &mut dyn FnMut(LineMatch<'_>),
) {
    if l.never {
        return;
    }
    let tb = text.as_bytes();
    let mut spans = std::mem::take(&mut scratch.spans);
    spans.clear();
    let n = l.needle.len();
    {
        let hay: &[u8] = if l.ci {
            lowercase_into(tb, &mut scratch.lower);
            &scratch.lower
        } else {
            tb
        };
        let mut pos = 0usize;
        let mut cur_ls = usize::MAX;
        let mut cur_raw = 0usize;
        let mut cur_le = 0usize;
        let mut count = 0u64;
        let mut num_pos = 0usize;
        let mut line_idx = 0u32;
        while pos + n <= hay.len() {
            let Some(i) = l.finder.find(&hay[pos..]) else {
                break;
            };
            let s = pos + i;
            let e = s + n;
            if cur_ls == usize::MAX || s > cur_raw {
                if count > 0 {
                    f(LineMatch {
                        line_no: first_line + line_idx + 1,
                        line: &text[cur_ls..cur_le],
                        spans: &spans,
                        count,
                    });
                }
                count = 0;
                spans.clear();
                cur_ls = line_start(tb, s);
                let (raw, le) = line_ends(tb, s, cur_ls);
                cur_raw = raw;
                cur_le = le;
                line_idx += memchr::memchr_iter(b'\n', &tb[num_pos..cur_ls]).count() as u32;
                num_pos = cur_ls;
            }
            if e > cur_le || (l.word && !boundary_ok(text, s, e)) {
                pos = s + 1;
                continue;
            }
            count += 1;
            if spans.len() < SPAN_CAP {
                spans.push((s - cur_ls, e - cur_ls));
            }
            pos = e;
        }
        if count > 0 {
            f(LineMatch {
                line_no: first_line + line_idx + 1,
                line: &text[cur_ls..cur_le],
                spans: &spans,
                count,
            });
        }
    }
    scratch.spans = spans;
}

impl Rx {
    /// Collect the matches of one line; returns how many there are.
    fn match_line(&self, line: &str, spans: &mut Vec<(usize, usize)>) -> u64 {
        let mut count = 0u64;
        if !self.word {
            for m in self.re.find_iter(line) {
                if m.is_empty() {
                    continue;
                }
                count += 1;
                if spans.len() < SPAN_CAP {
                    spans.push((m.start(), m.end()));
                }
            }
            return count;
        }
        // Whole word: `re` is `(src)(?:\W|$)`; the start boundary is checked here.
        let mut pos = 0usize;
        while pos <= line.len() {
            let Some(c) = self.re.captures_at(line, pos) else {
                break;
            };
            let Some(g) = c.get(1) else { break };
            let (s, e) = (g.start(), g.end());
            if s == e {
                match line[s..].chars().next() {
                    Some(ch) => pos = s + ch.len_utf8(),
                    None => break,
                }
                continue;
            }
            if line[..s].chars().next_back().is_some_and(is_word_char) {
                pos = s + line[s..].chars().next().map_or(1, char::len_utf8);
                continue;
            }
            count += 1;
            if spans.len() < SPAN_CAP {
                spans.push((s, e));
            }
            pos = e;
        }
        count
    }
}

fn scan_regex(
    r: &Rx,
    text: &str,
    first_line: u32,
    scratch: &mut Scratch,
    f: &mut dyn FnMut(LineMatch<'_>),
) {
    let tb = text.as_bytes();
    let mut spans = std::mem::take(&mut scratch.spans);
    let mut num_pos = 0usize;
    let mut line_idx = 0u32;
    let mut handle = |ls: usize, raw: usize, le: usize, spans: &mut Vec<(usize, usize)>| {
        if le == ls {
            return;
        }
        spans.clear();
        let line = &text[ls..le];
        let count = r.match_line(line, spans);
        if count > 0 {
            line_idx += memchr::memchr_iter(b'\n', &tb[num_pos..ls]).count() as u32;
            num_pos = ls;
            f(LineMatch {
                line_no: first_line + line_idx + 1,
                line,
                spans,
                count,
            });
        }
        let _ = raw;
    };
    match &r.prefilter {
        Some(ac) => {
            let mut pos = 0usize;
            while pos < tb.len() {
                let Some(m) = ac.find(&tb[pos..]) else { break };
                let s = pos + m.start();
                let ls = line_start(tb, s);
                let (raw, le) = line_ends(tb, s, ls);
                handle(ls, raw, le, &mut spans);
                pos = raw + 1;
            }
        }
        None => {
            let mut ls = 0usize;
            while ls < tb.len() {
                let (raw, le) = line_ends(tb, ls, ls);
                handle(ls, raw, le, &mut spans);
                ls = raw + 1;
            }
        }
    }
    scratch.spans = spans;
}

#[cfg(test)]
mod tests {
    use super::*;

    type Found = Vec<(u32, String, Vec<(usize, usize)>, u64)>;

    fn run(q: &str, case: bool, word: bool, regex: bool, text: &str) -> Found {
        let m = Matcher::new(&QuerySpec {
            query: q.into(),
            case,
            word,
            regex,
        })
        .unwrap();
        let mut out = Vec::new();
        let mut sc = Scratch::default();
        m.scan(text, 0, &mut sc, &mut |lm| {
            out.push((lm.line_no, lm.line.to_string(), lm.spans.to_vec(), lm.count));
        });
        out
    }

    #[test]
    fn literal_basic() {
        let r = run(
            "hello",
            false,
            false,
            false,
            "Hello world\nnothing\nsay HELLO hello\n",
        );
        assert_eq!(r.len(), 2);
        assert_eq!(r[0], (1, "Hello world".into(), vec![(0, 5)], 1));
        assert_eq!(r[1].0, 3);
        assert_eq!(r[1].2, vec![(4, 9), (10, 15)]);
        assert_eq!(r[1].3, 2);
    }

    #[test]
    fn literal_case_sensitive() {
        let r = run("Hello", true, false, false, "Hello\nhello\nHELLO\n");
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].0, 1);
    }

    #[test]
    fn literal_non_overlapping() {
        let r = run("aa", true, false, false, "aaaaa\n");
        assert_eq!(r[0].2, vec![(0, 2), (2, 4)]);
        assert_eq!(r[0].3, 2);
    }

    #[test]
    fn crlf_and_no_trailing_newline() {
        let r = run("x", true, false, false, "ax\r\nbx\r\ncx");
        assert_eq!(r.len(), 3);
        assert_eq!(r[0].1, "ax");
        assert_eq!(r[2], (3, "cx".into(), vec![(1, 2)], 1));
    }

    #[test]
    fn needle_cannot_cross_lines_or_match_cr() {
        assert!(run("a\nb", true, false, false, "a\nb\n").is_empty());
        assert!(run("a\r", true, false, false, "a\r\nb\n").is_empty());
        let r = run("a\rb", true, false, false, "xa\rby\n");
        assert_eq!(r.len(), 1);
    }

    #[test]
    fn whole_word_literal() {
        let t = "foo foobar barfoo foo_ foo-bar\n(foo)\nfoo\n";
        let r = run("foo", true, true, false, t);
        assert_eq!(r[0].2, vec![(0, 3), (23, 26)]);
        assert_eq!(r.len(), 3);
        assert_eq!(r[1].2, vec![(1, 4)]);
        assert_eq!(r[2].0, 3);
    }

    #[test]
    fn whole_word_unicode_neighbors() {
        // é is alphanumeric -> not a boundary; → is not a word char -> boundary
        assert!(run("foo", true, true, false, "éfoo\nfooé\n").is_empty());
        assert_eq!(run("foo", true, true, false, "→foo→\n").len(), 1);
    }

    #[test]
    fn whole_word_nonword_needle() {
        let r = run("->", true, true, false, "a->b -> c\n");
        // "a->b": before 'a' is a word char -> rejected? no: before '->' is 'a'
        assert_eq!(r.len(), 1);
        assert_eq!(r[0].2, vec![(5, 7)]);
    }

    #[test]
    fn non_ascii_ci_literal_folds_unicode() {
        let r = run("école", false, false, false, "École\nécole\nECOLE\n");
        assert_eq!(r.len(), 2);
    }

    #[test]
    fn ascii_ci_literal_is_ascii_only() {
        // KELVIN SIGN does not match 'k' for literal queries
        assert!(run("k", false, false, false, "\u{212A}\n").is_empty());
    }

    #[test]
    fn regex_basic_and_lines() {
        let r = run(
            r"Find\w+\(\d+\)",
            true,
            false,
            true,
            "FindFoo(12)\nFind(1)\nxFindBar(3) FindBaz(4)\n",
        );
        assert_eq!(r.len(), 2);
        assert_eq!(r[0].0, 1);
        assert_eq!(r[1].0, 3);
        assert_eq!(r[1].3, 2);
        assert_eq!(r[1].2, vec![(1, 11), (12, 22)]);
    }

    #[test]
    fn regex_anchors_per_line() {
        let r = run("^foo$", true, false, true, "foo\r\nxfoo\nfoo\n");
        assert_eq!(r.iter().map(|x| x.0).collect::<Vec<_>>(), vec![1, 3]);
    }

    #[test]
    fn regex_never_crosses_lines() {
        assert!(run(r"a\sb", true, false, true, "a\nb\n").is_empty());
        assert!(run(r"a[^x]b", true, false, true, "a\nb\n").is_empty());
    }

    #[test]
    fn regex_empty_matches_ignored() {
        assert!(run("x*", true, false, true, "abc\n").is_empty());
        let r = run("x*", true, false, true, "axxb\n");
        assert_eq!(r[0].2, vec![(1, 3)]);
    }

    #[test]
    fn regex_whole_word() {
        let r = run(r"fo+", true, true, true, "fo foo xfoo foox fooo\n");
        assert_eq!(r[0].2, vec![(0, 2), (3, 6), (17, 21)]);
    }

    #[test]
    fn regex_whole_word_adjacent_matches() {
        let r = run(r"->", true, true, true, "->->\n");
        assert_eq!(r[0].2, vec![(0, 2), (2, 4)]);
    }

    #[test]
    fn regex_alternation_backtracks_for_word() {
        // `a|ab` must still find "ab" as a whole word
        let r = run("a|ab", true, true, true, "ab\n");
        assert_eq!(r[0].2, vec![(0, 2)]);
    }

    #[test]
    fn line_numbers_with_first_line_offset() {
        let m = Matcher::new(&QuerySpec {
            query: "x".into(),
            case: true,
            word: false,
            regex: false,
        })
        .unwrap();
        let mut sc = Scratch::default();
        let mut got = vec![];
        m.scan("a\nx\nb\nx\n", 10, &mut sc, &mut |lm| got.push(lm.line_no));
        assert_eq!(got, vec![12, 14]);
        let m = Matcher::new(&QuerySpec {
            query: "x".into(),
            case: true,
            word: false,
            regex: true,
        })
        .unwrap();
        let mut got = vec![];
        m.scan("a\nx\nb\nx\n", 10, &mut sc, &mut |lm| got.push(lm.line_no));
        assert_eq!(got, vec![12, 14]);
    }

    #[test]
    fn invalid_regex_message() {
        let e = Matcher::new(&QuerySpec {
            query: "(unclosed".into(),
            case: false,
            word: false,
            regex: true,
        });
        match e {
            Err(Error::Query(m)) => assert!(m.starts_with("invalid regex: "), "{m}"),
            _ => panic!("expected query error"),
        }
        assert!(Matcher::new(&QuerySpec {
            query: "".into(),
            case: false,
            word: false,
            regex: false
        })
        .is_err());
    }

    #[test]
    fn many_matches_in_line_are_all_counted() {
        let text = format!("{}\n", "a".repeat(2000));
        let r = run("a", true, false, false, &text);
        assert_eq!(r[0].3, 2000);
        assert_eq!(r[0].2.len(), SPAN_CAP);
    }

    #[test]
    fn raw_prefilter() {
        let m = Matcher::new(&QuerySpec {
            query: "Needle".into(),
            case: false,
            word: false,
            regex: false,
        })
        .unwrap();
        let mut sc = Scratch::default();
        let rf = m.raw_prefilter().unwrap();
        assert!(rf.may_match(b"xx NEEDLE yy", &mut sc));
        assert!(!rf.may_match(b"haystack", &mut sc));
        let m = Matcher::new(&QuerySpec {
            query: "é".into(),
            case: true,
            word: false,
            regex: false,
        })
        .unwrap();
        assert!(m.raw_prefilter().is_none());
    }
}
