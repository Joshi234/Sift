//! Reading an index: memory map, zero-copy section views, dictionary lookups.

use super::format::*;
use crate::error::{Error, Result};
use crate::postings::PostingsRef;
use rayon::prelude::*;
use std::fs::File;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::Arc;
use zstd::bulk::Decompressor;
use zstd::dict::DecoderDictionary;

static NEXT_UID: AtomicU64 = AtomicU64::new(1);

/// Where the bytes of an index live.
pub enum Backing {
    Mmap(memmap2::Mmap),
    Mem(Vec<u8>),
}

impl std::ops::Deref for Backing {
    type Target = [u8];
    fn deref(&self) -> &[u8] {
        match self {
            Backing::Mmap(m) => m,
            Backing::Mem(v) => v,
        }
    }
}

/// A byte range of the backing store, usable as `AsRef<[u8]>` (for the FST).
#[derive(Clone)]
pub struct Slice {
    data: Arc<Backing>,
    off: usize,
    len: usize,
}

impl AsRef<[u8]> for Slice {
    fn as_ref(&self) -> &[u8] {
        &self.data[self.off..self.off + self.len]
    }
}

pub struct Index {
    backing: Arc<Backing>,
    pub header: Header,
    pub meta: IndexMeta,
    fst: fst::Map<Slice>,
    dict: Option<DecoderDictionary<'static>>,
    /// Unique per opened index in this process (cache keys).
    pub uid: u64,
    pub path: Option<PathBuf>,
}

fn sec_bounds(h: &Header, s: Sec, total: usize) -> Result<(usize, usize)> {
    let (off, len) = h.sections[s as usize];
    let (off, len) = (off as usize, len as usize);
    if off.checked_add(len).is_none_or(|e| e > total) {
        return Err(Error::Index(format!("section {s:?} out of bounds")));
    }
    Ok((off, len))
}

impl Index {
    /// Memory-map and validate the file at `path`.
    pub fn open(path: &Path) -> Result<Index> {
        let file = File::open(path)?;
        // SAFETY: index files are written to a temp file and renamed into place,
        // never modified in place, so the mapped bytes do not change under us.
        let mmap = unsafe { memmap2::Mmap::map(&file)? };
        let mut ix = Index::from_backing(Backing::Mmap(mmap))?;
        ix.path = Some(path.to_path_buf());
        Ok(ix)
    }

    /// Use an in-memory index image (persist = false).
    pub fn from_vec(v: Vec<u8>) -> Result<Index> {
        Index::from_backing(Backing::Mem(v))
    }

    pub fn from_backing(backing: Backing) -> Result<Index> {
        let total = backing.len();
        let header = Header::decode(&backing)?;
        if header.total_len as usize != total {
            return Err(Error::Index(format!(
                "length mismatch: header says {}, file is {}",
                header.total_len, total
            )));
        }
        if total < HEADER_LEN + TRAILER_LEN || &backing[total - 8..] != END_MAGIC {
            return Err(Error::Index("missing trailer".into()));
        }
        for s in ALL_SECTIONS {
            sec_bounds(&header, s, total - TRAILER_LEN)?;
        }
        let want = |s: Sec, n: u64, unit: usize| -> Result<()> {
            if header.sections[s as usize].1 != n * unit as u64 {
                return Err(Error::Index(format!("section {s:?} has wrong size")));
            }
            Ok(())
        };
        want(Sec::Files, header.n_files, FILE_REC)?;
        want(Sec::Chunks, header.n_chunks, CHUNK_REC)?;
        want(Sec::TokOffsets, header.n_tokens + 1, 4)?;
        want(Sec::PostOffsets, header.n_tokens + 1, 8)?;
        if header.sections[Sec::LongChunks as usize].1 % 4 != 0 {
            return Err(Error::Index("bad long-chunk list".into()));
        }
        let backing = Arc::new(backing);
        let (m_off, m_len) = sec_bounds(&header, Sec::Meta, total)?;
        let meta: IndexMeta = serde_json::from_slice(&backing[m_off..m_off + m_len])
            .map_err(|e| Error::Index(format!("bad meta: {e}")))?;
        let (f_off, f_len) = sec_bounds(&header, Sec::Fst, total)?;
        let fst = fst::Map::new(Slice {
            data: backing.clone(),
            off: f_off,
            len: f_len,
        })
        .map_err(|e| Error::Index(format!("bad fst: {e}")))?;
        let (d_off, d_len) = sec_bounds(&header, Sec::ZDict, total)?;
        let dict = if d_len > 0 {
            Some(DecoderDictionary::copy(&backing[d_off..d_off + d_len]))
        } else {
            None
        };
        let ix = Index {
            backing,
            header,
            meta,
            fst,
            dict,
            uid: NEXT_UID.fetch_add(1, Ordering::Relaxed),
            path: None,
        };
        // Cheap structural sanity checks on the ends of the tables.
        if ix.n_tokens() > 0 {
            let last = ix.tok_offset(ix.n_tokens());
            if last > ix.section(Sec::TokBlob).len() {
                return Err(Error::Index("token table out of range".into()));
            }
        }
        Ok(ix)
    }

    #[inline]
    pub fn section(&self, s: Sec) -> &[u8] {
        let (off, len) = self.header.sections[s as usize];
        &self.backing[off as usize..(off + len) as usize]
    }

    pub fn n_files(&self) -> usize {
        self.header.n_files as usize
    }
    pub fn n_chunks(&self) -> usize {
        self.header.n_chunks as usize
    }
    pub fn n_tokens(&self) -> usize {
        self.header.n_tokens as usize
    }
    pub fn disk_bytes(&self) -> u64 {
        self.header.total_len
    }
    pub fn raw_bytes(&self) -> u64 {
        self.header.raw_bytes
    }
    pub fn dict_len(&self) -> usize {
        self.section(Sec::ZDict).len()
    }

    pub fn file_rec(&self, i: usize) -> FileRec {
        let s = self.section(Sec::Files);
        FileRec::decode(&s[i * FILE_REC..(i + 1) * FILE_REC])
    }

    pub fn file_name_of(&self, rec: &FileRec) -> &str {
        let names = self.section(Sec::FileNames);
        let a = rec.name_off as usize;
        let b = a + rec.name_len as usize;
        names
            .get(a..b)
            .and_then(|x| std::str::from_utf8(x).ok())
            .unwrap_or("")
    }

    pub fn file_name(&self, i: usize) -> &str {
        self.file_name_of(&self.file_rec(i))
    }

    /// Binary search the (sorted) file table for a relative path.
    pub fn find_file(&self, rel: &str) -> Option<usize> {
        let (mut lo, mut hi) = (0usize, self.n_files());
        while lo < hi {
            let mid = (lo + hi) / 2;
            match self.file_name(mid).cmp(rel) {
                std::cmp::Ordering::Less => lo = mid + 1,
                std::cmp::Ordering::Greater => hi = mid,
                std::cmp::Ordering::Equal => return Some(mid),
            }
        }
        None
    }

    /// First file whose name is >= `rel`.
    pub fn lower_bound_file(&self, rel: &str) -> usize {
        let (mut lo, mut hi) = (0usize, self.n_files());
        while lo < hi {
            let mid = (lo + hi) / 2;
            if self.file_name(mid) < rel {
                lo = mid + 1;
            } else {
                hi = mid;
            }
        }
        lo
    }

    pub fn chunk_rec(&self, i: usize) -> ChunkRec {
        let s = self.section(Sec::Chunks);
        ChunkRec::decode(&s[i * CHUNK_REC..(i + 1) * CHUNK_REC])
    }

    #[inline]
    fn tok_offset(&self, i: usize) -> usize {
        let s = self.section(Sec::TokOffsets);
        get32(s, i * 4) as usize
    }

    /// Token bytes of dictionary id `i` (ids are frequency ranks).
    pub fn token(&self, i: usize) -> &[u8] {
        let blob = self.section(Sec::TokBlob);
        let a = self.tok_offset(i);
        let b = self.tok_offset(i + 1).saturating_sub(1);
        blob.get(a..b).unwrap_or(&[])
    }

    pub fn postings(&self, i: usize) -> PostingsRef<'_> {
        let offs = self.section(Sec::PostOffsets);
        let a = get64(offs, i * 8);
        let b = get64(offs, (i + 1) * 8);
        let bitmap = a >> 63 != 0;
        let (a, b) = ((a & !(1 << 63)) as usize, (b & !(1 << 63)) as usize);
        let data = self.section(Sec::PostData);
        PostingsRef {
            data: data.get(a..b).unwrap_or(&[]),
            bitmap,
            n_chunks: self.n_chunks(),
        }
    }

    /// Chunk ids flagged `has_long_token`, ascending.
    pub fn long_chunks(&self) -> impl Iterator<Item = u32> + '_ {
        self.section(Sec::LongChunks)
            .chunks_exact(4)
            .map(|c| u32::from_le_bytes(c.try_into().unwrap()))
    }

    // ---- dictionary lookups -------------------------------------------------

    /// Token id of an exact (already lowercased) token.
    pub fn lookup_exact(&self, tok: &[u8]) -> Option<u32> {
        self.fst.get(tok).map(|v| v as u32)
    }

    /// Ids of every token starting with `prefix`.
    pub fn lookup_prefix(&self, prefix: &[u8]) -> Vec<u32> {
        use fst::{IntoStreamer, Streamer};
        let mut out = Vec::new();
        let mut s = self.fst.range().ge(prefix).into_stream();
        while let Some((k, v)) = s.next() {
            if !k.starts_with(prefix) {
                break;
            }
            out.push(v as u32);
        }
        out
    }

    /// Ids of every token ending with `suffix` (`end_anchored`) or merely
    /// containing `pat`. Scans the token blob with memmem, in parallel.
    pub fn lookup_scan(&self, pat: &[u8], end_anchored: bool) -> Vec<u32> {
        if pat.is_empty() || pat.contains(&0) {
            return Vec::new();
        }
        let blob = self.section(Sec::TokBlob);
        let mut needle = pat.to_vec();
        if end_anchored {
            needle.push(0);
        }
        let finder = memchr::memmem::Finder::new(&needle).into_owned();
        // Split at separators so no token straddles two pieces.
        const PIECE: usize = 2 << 20;
        let mut cuts = vec![0usize];
        let mut pos = PIECE;
        while pos < blob.len() {
            match memchr::memchr(0, &blob[pos..]) {
                Some(i) => {
                    cuts.push(pos + i);
                    pos = pos + i + PIECE;
                }
                None => break,
            }
        }
        cuts.push(blob.len());
        let pieces: Vec<(usize, usize)> = cuts.windows(2).map(|w| (w[0], w[1])).collect();
        let per: Vec<Vec<u32>> = pieces
            .par_iter()
            .map(|&(a, b)| {
                let mut ids = Vec::new();
                for h in finder.find_iter(&blob[a..b]) {
                    let p = a + h;
                    // token containing byte p: last offset <= p
                    let id = self.token_at(p);
                    if ids.last() != Some(&id) {
                        ids.push(id);
                    }
                }
                ids
            })
            .collect();
        let mut out: Vec<u32> = Vec::new();
        for v in per {
            for id in v {
                if out.last() != Some(&id) {
                    out.push(id);
                }
            }
        }
        out
    }

    /// Id of the token containing blob offset `p` (binary search of the offsets).
    fn token_at(&self, p: usize) -> u32 {
        let (mut lo, mut hi) = (0usize, self.n_tokens());
        // find largest i with tok_offset(i) <= p
        while lo + 1 < hi {
            let mid = (lo + hi) / 2;
            if self.tok_offset(mid) <= p {
                lo = mid;
            } else {
                hi = mid;
            }
        }
        lo as u32
    }

    // ---- chunk data ----------------------------------------------------------

    /// The compressed frame of chunk `i`.
    pub fn chunk_frame(&self, rec: &ChunkRec) -> Result<&[u8]> {
        let data = self.section(Sec::ChunkData);
        let a = rec.comp_off as usize;
        let b = a + rec.comp_len as usize;
        data.get(a..b)
            .ok_or_else(|| Error::Index("chunk out of range".into()))
    }

    pub fn reader(&self) -> Result<ChunkReader<'_>> {
        let dec = match &self.dict {
            Some(d) => Decompressor::with_prepared_dictionary(d)?,
            None => Decompressor::new()?,
        };
        Ok(ChunkReader { index: self, dec })
    }

    pub fn dict_bytes(&self) -> &[u8] {
        self.section(Sec::ZDict)
    }
}

/// Decompresses chunks (one per thread: holds a zstd context).
pub struct ChunkReader<'a> {
    index: &'a Index,
    dec: Decompressor<'a>,
}

impl ChunkReader<'_> {
    /// Decompress chunk `id` into `out` (cleared first).
    pub fn read(&mut self, id: usize, out: &mut Vec<u8>) -> Result<ChunkRec> {
        let rec = self.index.chunk_rec(id);
        let frame = self.index.chunk_frame(&rec)?;
        out.clear();
        out.reserve(rec.raw_len as usize + 1);
        let n = self
            .dec
            .decompress_to_buffer(frame, out)
            .map_err(|e| Error::Index(format!("chunk {id}: {e}")))?;
        if n != rec.raw_len as usize {
            return Err(Error::Index(format!("chunk {id}: size mismatch")));
        }
        Ok(rec)
    }
}
