//! Varints, bitsets and posting-list encoding.
//!
//! A posting list is the sorted set of global chunk ids a token occurs in.
//! * list form:   `varint(df) varint(first) varint(delta)*`   (delta = next - prev)
//! * bitmap form: `varint(df) bits[ceil(n_chunks/8)]`          (bit i of byte i/8 = chunk i)
//!
//! Which form is used is flagged in the top bit of the offset table entry.
//! A bitmap is used when the list would be larger than the bitmap, i.e. when
//! the token is in more than about 1/8 of all chunks.

#[inline]
pub fn put_varint(buf: &mut Vec<u8>, mut v: u64) {
    while v >= 0x80 {
        buf.push((v as u8) | 0x80);
        v >>= 7;
    }
    buf.push(v as u8);
}

/// Read a varint at `*pos`, advancing it. `None` on truncation/overflow.
#[inline]
pub fn get_varint(buf: &[u8], pos: &mut usize) -> Option<u64> {
    let mut v = 0u64;
    let mut shift = 0u32;
    loop {
        let b = *buf.get(*pos)?;
        *pos += 1;
        v |= u64::from(b & 0x7f) << shift;
        if b & 0x80 == 0 {
            return Some(v);
        }
        shift += 7;
        if shift > 63 {
            return None;
        }
    }
}

/// Fixed-size bitset over chunk ids.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct BitSet {
    pub words: Vec<u64>,
    pub n: usize,
}

impl BitSet {
    pub fn new(n: usize) -> BitSet {
        BitSet {
            words: vec![0; n.div_ceil(64)],
            n,
        }
    }

    pub fn full(n: usize) -> BitSet {
        let mut b = BitSet::new(n);
        for w in b.words.iter_mut() {
            *w = !0;
        }
        b.trim();
        b
    }

    fn trim(&mut self) {
        let rem = self.n % 64;
        if rem != 0 {
            if let Some(last) = self.words.last_mut() {
                *last &= (1u64 << rem) - 1;
            }
        }
    }

    #[inline]
    pub fn set(&mut self, i: usize) {
        self.words[i >> 6] |= 1u64 << (i & 63);
    }

    #[inline]
    pub fn get(&self, i: usize) -> bool {
        i < self.n && self.words[i >> 6] & (1u64 << (i & 63)) != 0
    }

    pub fn count(&self) -> usize {
        self.words.iter().map(|w| w.count_ones() as usize).sum()
    }

    pub fn is_empty(&self) -> bool {
        self.words.iter().all(|&w| w == 0)
    }

    pub fn and_with(&mut self, other: &BitSet) {
        for (a, b) in self.words.iter_mut().zip(&other.words) {
            *a &= *b;
        }
    }

    pub fn or_with(&mut self, other: &BitSet) {
        for (a, b) in self.words.iter_mut().zip(&other.words) {
            *a |= *b;
        }
    }

    pub fn iter_ones(&self) -> impl Iterator<Item = usize> + '_ {
        self.words.iter().enumerate().flat_map(|(wi, &w)| {
            let mut w = w;
            std::iter::from_fn(move || {
                if w == 0 {
                    None
                } else {
                    let t = w.trailing_zeros() as usize;
                    w &= w - 1;
                    Some(wi * 64 + t)
                }
            })
        })
    }
}

/// Append the encoding of `ids` (sorted, distinct, all < `n_chunks`) to `out`.
/// Returns true if the bitmap form was used.
pub fn encode_postings(ids: &[u32], n_chunks: usize, out: &mut Vec<u8>) -> bool {
    debug_assert!(ids.windows(2).all(|w| w[0] < w[1]));
    if ids.len() * 8 > n_chunks && n_chunks > 0 {
        put_varint(out, ids.len() as u64);
        let start = out.len();
        out.resize(start + n_chunks.div_ceil(8), 0);
        for &id in ids {
            out[start + (id as usize >> 3)] |= 1 << (id & 7);
        }
        true
    } else {
        put_varint(out, ids.len() as u64);
        let mut prev = 0u32;
        for (i, &id) in ids.iter().enumerate() {
            let d = if i == 0 { id } else { id - prev };
            put_varint(out, u64::from(d));
            prev = id;
        }
        false
    }
}

/// A borrowed encoded posting list.
#[derive(Clone, Copy, Debug)]
pub struct PostingsRef<'a> {
    pub data: &'a [u8],
    pub bitmap: bool,
    pub n_chunks: usize,
}

impl<'a> PostingsRef<'a> {
    /// Number of chunks in the list.
    pub fn df(&self) -> usize {
        let mut p = 0;
        get_varint(self.data, &mut p).unwrap_or(0) as usize
    }

    /// OR the list into `bits`. Returns false if the data is malformed.
    pub fn or_into(&self, bits: &mut BitSet) -> bool {
        let mut p = 0;
        let Some(df) = get_varint(self.data, &mut p) else {
            return false;
        };
        if self.bitmap {
            let body = &self.data[p..];
            if body.len() < self.n_chunks.div_ceil(8) {
                return false;
            }
            for (i, w) in bits.words.iter_mut().enumerate() {
                let s = i * 8;
                let e = (s + 8).min(body.len());
                let mut buf = [0u8; 8];
                buf[..e - s].copy_from_slice(&body[s..e]);
                *w |= u64::from_le_bytes(buf);
            }
            true
        } else {
            let mut cur = 0u64;
            for i in 0..df {
                let Some(d) = get_varint(self.data, &mut p) else {
                    return false;
                };
                cur = if i == 0 { d } else { cur + d };
                if cur as usize >= bits.n {
                    return false;
                }
                bits.set(cur as usize);
            }
            true
        }
    }

    /// Decode into a vector (tests, diagnostics).
    pub fn to_vec(&self) -> Vec<u32> {
        let mut b = BitSet::new(self.n_chunks);
        self.or_into(&mut b);
        b.iter_ones().map(|i| i as u32).collect()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn varint_roundtrip() {
        for &v in &[
            0u64,
            1,
            127,
            128,
            255,
            300,
            16383,
            16384,
            u32::MAX as u64,
            u64::MAX,
        ] {
            let mut b = Vec::new();
            put_varint(&mut b, v);
            let mut p = 0;
            assert_eq!(get_varint(&b, &mut p), Some(v));
            assert_eq!(p, b.len());
        }
    }

    #[test]
    fn varint_truncated() {
        let mut p = 0;
        assert_eq!(get_varint(&[0x80], &mut p), None);
        let mut p = 0;
        assert_eq!(get_varint(&[], &mut p), None);
        let mut p = 0;
        assert_eq!(get_varint(&[0xff; 12], &mut p), None);
    }

    #[test]
    fn list_roundtrip() {
        let ids = vec![0u32, 1, 5, 100, 1000, 70000];
        let mut out = Vec::new();
        let bm = encode_postings(&ids, 1_000_000, &mut out);
        assert!(!bm);
        let r = PostingsRef {
            data: &out,
            bitmap: bm,
            n_chunks: 1_000_000,
        };
        assert_eq!(r.df(), 6);
        assert_eq!(r.to_vec(), ids);
    }

    #[test]
    fn bitmap_roundtrip_and_threshold() {
        let n = 800;
        let ids: Vec<u32> = (0..n as u32).filter(|i| i % 3 == 0).collect();
        let mut out = Vec::new();
        let bm = encode_postings(&ids, n, &mut out);
        assert!(bm);
        let r = PostingsRef {
            data: &out,
            bitmap: bm,
            n_chunks: n,
        };
        assert_eq!(r.df(), ids.len());
        assert_eq!(r.to_vec(), ids);
        // exactly n/8 entries stays a list
        let ids: Vec<u32> = (0..100u32).collect();
        let mut out = Vec::new();
        assert!(!encode_postings(&ids, 800, &mut out));
        let ids: Vec<u32> = (0..101u32).collect();
        let mut out = Vec::new();
        assert!(encode_postings(&ids, 800, &mut out));
    }

    #[test]
    fn single_and_edges() {
        for n in [1usize, 7, 8, 9, 63, 64, 65, 1000] {
            for &id in &[0u32, (n as u32) - 1] {
                let mut out = Vec::new();
                let bm = encode_postings(&[id], n, &mut out);
                let r = PostingsRef {
                    data: &out,
                    bitmap: bm,
                    n_chunks: n,
                };
                assert_eq!(r.to_vec(), vec![id], "n={n}");
            }
            let all: Vec<u32> = (0..n as u32).collect();
            let mut out = Vec::new();
            let bm = encode_postings(&all, n, &mut out);
            let r = PostingsRef {
                data: &out,
                bitmap: bm,
                n_chunks: n,
            };
            assert_eq!(r.to_vec(), all, "n={n}");
        }
    }

    #[test]
    fn malformed_is_rejected() {
        let r = PostingsRef {
            data: &[5, 1, 1],
            bitmap: false,
            n_chunks: 10,
        };
        let mut b = BitSet::new(10);
        assert!(!r.or_into(&mut b));
        let r = PostingsRef {
            data: &[1, 200, 1],
            bitmap: false,
            n_chunks: 10,
        };
        let mut b = BitSet::new(10);
        assert!(!r.or_into(&mut b));
        let r = PostingsRef {
            data: &[1, 0xff],
            bitmap: true,
            n_chunks: 100,
        };
        assert!(!r.or_into(&mut BitSet::new(100)));
    }

    #[test]
    fn bitset_ops() {
        let mut a = BitSet::new(130);
        a.set(0);
        a.set(64);
        a.set(129);
        let mut b = BitSet::new(130);
        b.set(64);
        b.set(100);
        let mut c = a.clone();
        c.and_with(&b);
        assert_eq!(c.iter_ones().collect::<Vec<_>>(), vec![64]);
        c = a.clone();
        c.or_with(&b);
        assert_eq!(c.iter_ones().collect::<Vec<_>>(), vec![0, 64, 100, 129]);
        assert_eq!(c.count(), 4);
        assert!(c.get(129) && !c.get(130) && !c.get(1));
        let f = BitSet::full(70);
        assert_eq!(f.count(), 70);
        assert!(BitSet::new(0).is_empty());
    }
}
