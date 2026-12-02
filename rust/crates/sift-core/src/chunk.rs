//! Splitting decoded text into chunks on line boundaries.

/// Default chunk size.
pub const CHUNK_TARGET: usize = 16 * 1024;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ChunkSpan {
    pub start: usize,
    pub end: usize,
    /// 0-based number of the chunk's first line within the file.
    pub first_line: u32,
}

/// Cut `text` into chunks of at most `target` bytes on line boundaries. A line
/// longer than `target` becomes a chunk of its own. Chunks include the
/// trailing `\n`. Empty text gives no chunks.
pub fn split_chunks(text: &[u8], target: usize) -> Vec<ChunkSpan> {
    let target = target.max(1);
    let n = text.len();
    let mut out = Vec::new();
    let mut start = 0usize;
    let mut pos = 0usize;
    let mut chunk_first_line = 0u32;
    let mut lines_in_chunk = 0u32;
    while pos < n {
        let line_end = match memchr::memchr(b'\n', &text[pos..]) {
            Some(i) => pos + i + 1,
            None => n,
        };
        let line_len = line_end - pos;
        if pos > start && (pos - start) + line_len > target {
            out.push(ChunkSpan {
                start,
                end: pos,
                first_line: chunk_first_line,
            });
            chunk_first_line += lines_in_chunk;
            lines_in_chunk = 0;
            start = pos;
        }
        lines_in_chunk += 1;
        pos = line_end;
    }
    if pos > start {
        out.push(ChunkSpan {
            start,
            end: pos,
            first_line: chunk_first_line,
        });
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    fn check(text: &str, target: usize) -> Vec<ChunkSpan> {
        let c = split_chunks(text.as_bytes(), target);
        let mut pos = 0;
        let mut line = 0u32;
        for ch in &c {
            assert_eq!(ch.start, pos);
            assert!(ch.end > ch.start);
            assert_eq!(ch.first_line, line);
            let piece = &text.as_bytes()[ch.start..ch.end];
            line += piece.iter().filter(|&&b| b == b'\n').count() as u32
                + u32::from(*piece.last().unwrap() != b'\n');
            pos = ch.end;
            if ch.end < text.len() {
                assert_eq!(text.as_bytes()[ch.end - 1], b'\n');
            }
        }
        assert_eq!(pos, text.len());
        c
    }

    #[test]
    fn empty() {
        assert!(split_chunks(b"", 10).is_empty());
    }

    #[test]
    fn single_small() {
        let c = check("hello\nworld\n", 100);
        assert_eq!(c.len(), 1);
    }

    #[test]
    fn splits_on_lines() {
        let text = "aaaa\nbbbb\ncccc\ndddd\n";
        let c = check(text, 10);
        assert_eq!(c.len(), 2);
        assert_eq!(c[1].first_line, 2);
    }

    #[test]
    fn no_trailing_newline() {
        let c = check("one\ntwo\nthree", 5);
        assert_eq!(c.last().unwrap().end, 13);
    }

    #[test]
    fn crlf() {
        let c = check("a\r\nb\r\nc\r\n", 4);
        assert!(c.len() >= 3);
        for ch in &c {
            assert!(ch.end - ch.start <= 4);
        }
    }

    #[test]
    fn huge_single_line() {
        let text = format!("short\n{}\nafter\n", "x".repeat(1000));
        let c = check(&text, 16);
        assert_eq!(c.len(), 3);
        assert_eq!(c[1].end - c[1].start, 1001);
        assert_eq!(c[2].first_line, 2);
    }

    #[test]
    fn single_huge_line_no_newline() {
        let text = "y".repeat(500);
        let c = check(&text, 16);
        assert_eq!(c.len(), 1);
    }

    #[test]
    fn blank_lines() {
        let c = check("\n\n\n\n", 2);
        assert_eq!(c.len(), 2);
    }

    #[test]
    fn exact_fit() {
        let c = check("1234\n1234\n", 5);
        assert_eq!(c.len(), 2);
        let c = check("1234\n1234\n", 10);
        assert_eq!(c.len(), 1);
    }
}
