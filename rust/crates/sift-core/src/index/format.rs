//! Binary layout constants and header (see docs/INDEX_FORMAT.md).

use crate::error::{Error, Result};
use crate::filters::FileFilter;
use serde::{Deserialize, Serialize};

pub const MAGIC: &[u8; 8] = b"SIFTIDX2";
pub const END_MAGIC: &[u8; 8] = b"SIFTEND2";
pub const VERSION: u32 = 1;
pub const HEADER_LEN: usize = 320;
pub const FILE_REC: usize = 48;
pub const CHUNK_REC: usize = 40;
pub const TRAILER_LEN: usize = 16;
pub const N_SECTIONS: usize = 12;

/// File record flag: no text was indexed (binary, unreadable).
pub const FILE_BINARY: u32 = 1;
/// Chunk flag: the chunk contains a token longer than `MAX_TOKEN`.
pub const CHUNK_LONG: u32 = 1;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(usize)]
pub enum Sec {
    Meta = 0,
    Files,
    FileNames,
    Chunks,
    TokOffsets,
    TokBlob,
    Fst,
    PostOffsets,
    PostData,
    LongChunks,
    ZDict,
    ChunkData,
}

pub const ALL_SECTIONS: [Sec; N_SECTIONS] = [
    Sec::Meta,
    Sec::Files,
    Sec::FileNames,
    Sec::Chunks,
    Sec::TokOffsets,
    Sec::TokBlob,
    Sec::Fst,
    Sec::PostOffsets,
    Sec::PostData,
    Sec::LongChunks,
    Sec::ZDict,
    Sec::ChunkData,
];

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Header {
    pub version: u32,
    pub total_len: u64,
    pub n_files: u64,
    pub n_chunks: u64,
    pub n_tokens: u64,
    pub raw_bytes: u64,
    pub chunk_target: u32,
    pub zstd_level: i32,
    pub max_token: u32,
    pub root_hash: u64,
    pub created: u64,
    pub sections: [(u64, u64); N_SECTIONS],
}

/// FNV-1a 64.
pub fn fnv64(data: &[u8]) -> u64 {
    let mut h = 0xcbf2_9ce4_8422_2325u64;
    for &b in data {
        h ^= u64::from(b);
        h = h.wrapping_mul(0x0000_0100_0000_01b3);
    }
    h
}

fn put32(b: &mut [u8], off: usize, v: u32) {
    b[off..off + 4].copy_from_slice(&v.to_le_bytes());
}
fn put64(b: &mut [u8], off: usize, v: u64) {
    b[off..off + 8].copy_from_slice(&v.to_le_bytes());
}
pub fn get32(b: &[u8], off: usize) -> u32 {
    u32::from_le_bytes(b[off..off + 4].try_into().unwrap())
}
pub fn get64(b: &[u8], off: usize) -> u64 {
    u64::from_le_bytes(b[off..off + 8].try_into().unwrap())
}

impl Header {
    pub fn encode(&self) -> [u8; HEADER_LEN] {
        let mut b = [0u8; HEADER_LEN];
        b[..8].copy_from_slice(MAGIC);
        put32(&mut b, 8, self.version);
        put32(&mut b, 12, HEADER_LEN as u32);
        put64(&mut b, 24, self.total_len);
        put64(&mut b, 32, self.n_files);
        put64(&mut b, 40, self.n_chunks);
        put64(&mut b, 48, self.n_tokens);
        put64(&mut b, 56, self.raw_bytes);
        put32(&mut b, 64, self.chunk_target);
        put32(&mut b, 68, self.zstd_level as u32);
        put32(&mut b, 72, self.max_token);
        put64(&mut b, 80, self.root_hash);
        put64(&mut b, 88, self.created);
        for (i, (off, len)) in self.sections.iter().enumerate() {
            put64(&mut b, 96 + i * 16, *off);
            put64(&mut b, 104 + i * 16, *len);
        }
        let h = fnv64(&b[..288]);
        put64(&mut b, 288, h);
        b
    }

    pub fn decode(b: &[u8]) -> Result<Header> {
        if b.len() < HEADER_LEN {
            return Err(Error::Index("file too short".into()));
        }
        if &b[..8] != MAGIC {
            return Err(Error::Index("bad magic".into()));
        }
        let version = get32(b, 8);
        if version != VERSION {
            return Err(Error::Index(format!("unsupported version {version}")));
        }
        if get32(b, 12) as usize != HEADER_LEN {
            return Err(Error::Index("bad header length".into()));
        }
        if fnv64(&b[..288]) != get64(b, 288) {
            return Err(Error::Index("header checksum mismatch".into()));
        }
        let mut sections = [(0u64, 0u64); N_SECTIONS];
        for (i, s) in sections.iter_mut().enumerate() {
            *s = (get64(b, 96 + i * 16), get64(b, 104 + i * 16));
        }
        Ok(Header {
            version,
            total_len: get64(b, 24),
            n_files: get64(b, 32),
            n_chunks: get64(b, 40),
            n_tokens: get64(b, 48),
            raw_bytes: get64(b, 56),
            chunk_target: get32(b, 64),
            zstd_level: get32(b, 68) as i32,
            max_token: get32(b, 72),
            root_hash: get64(b, 80),
            created: get64(b, 88),
            sections,
        })
    }
}

/// The JSON in the `Meta` section.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct IndexMeta {
    /// Root folder this index belongs to (absolute, native separators).
    pub root: String,
    /// Union of every filter this index was built with.
    pub filter: FileFilter,
    pub builder: String,
}

/// A decoded file-table record.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FileRec {
    pub name_off: u32,
    pub name_len: u32,
    pub size: u64,
    pub mtime_ns: i64,
    pub first_chunk: u32,
    pub n_chunks: u32,
    pub text_len: u64,
    pub flags: u32,
}

impl FileRec {
    pub fn encode(&self, out: &mut Vec<u8>) {
        out.extend_from_slice(&self.name_off.to_le_bytes());
        out.extend_from_slice(&self.name_len.to_le_bytes());
        out.extend_from_slice(&self.size.to_le_bytes());
        out.extend_from_slice(&self.mtime_ns.to_le_bytes());
        out.extend_from_slice(&self.first_chunk.to_le_bytes());
        out.extend_from_slice(&self.n_chunks.to_le_bytes());
        out.extend_from_slice(&self.text_len.to_le_bytes());
        out.extend_from_slice(&self.flags.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
    }

    pub fn decode(b: &[u8]) -> FileRec {
        FileRec {
            name_off: get32(b, 0),
            name_len: get32(b, 4),
            size: get64(b, 8),
            mtime_ns: get64(b, 16) as i64,
            first_chunk: get32(b, 24),
            n_chunks: get32(b, 28),
            text_len: get64(b, 32),
            flags: get32(b, 40),
        }
    }
}

/// A decoded chunk-table record.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct ChunkRec {
    pub file_id: u32,
    pub flags: u32,
    pub first_line: u32,
    pub raw_len: u32,
    /// Offset of the chunk in the file's decoded text.
    pub byte_off: u64,
    /// Offset in the ChunkData section.
    pub comp_off: u64,
    pub comp_len: u32,
}

impl ChunkRec {
    pub fn encode(&self, out: &mut Vec<u8>) {
        out.extend_from_slice(&self.file_id.to_le_bytes());
        out.extend_from_slice(&self.flags.to_le_bytes());
        out.extend_from_slice(&self.first_line.to_le_bytes());
        out.extend_from_slice(&self.raw_len.to_le_bytes());
        out.extend_from_slice(&self.byte_off.to_le_bytes());
        out.extend_from_slice(&self.comp_off.to_le_bytes());
        out.extend_from_slice(&self.comp_len.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
    }

    pub fn decode(b: &[u8]) -> ChunkRec {
        ChunkRec {
            file_id: get32(b, 0),
            flags: get32(b, 4),
            first_line: get32(b, 8),
            raw_len: get32(b, 12),
            byte_off: get64(b, 16),
            comp_off: get64(b, 24),
            comp_len: get32(b, 32),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn header_roundtrip() {
        let mut sections = [(0u64, 0u64); N_SECTIONS];
        for (i, s) in sections.iter_mut().enumerate() {
            *s = (i as u64 * 8 + 320, i as u64 * 3);
        }
        let h = Header {
            version: VERSION,
            total_len: 123456,
            n_files: 3,
            n_chunks: 9,
            n_tokens: 77,
            raw_bytes: 1 << 40,
            chunk_target: 16384,
            zstd_level: -5,
            max_token: 64,
            root_hash: 0xdead_beef_cafe,
            created: 1_700_000_000,
            sections,
        };
        let b = h.encode();
        assert_eq!(Header::decode(&b).unwrap(), h);
    }

    #[test]
    fn header_rejects_damage() {
        let h = Header {
            version: VERSION,
            total_len: 1,
            n_files: 0,
            n_chunks: 0,
            n_tokens: 0,
            raw_bytes: 0,
            chunk_target: 1,
            zstd_level: 3,
            max_token: 64,
            root_hash: 0,
            created: 0,
            sections: [(0, 0); N_SECTIONS],
        };
        let mut b = h.encode();
        b[40] ^= 1;
        assert!(Header::decode(&b).is_err());
        let mut b = h.encode();
        b[0] = b'X';
        assert!(Header::decode(&b).is_err());
        let mut b = h.encode();
        b[8] = 9;
        assert!(Header::decode(&b).is_err());
        assert!(Header::decode(&b[..100]).is_err());
    }

    #[test]
    fn records_roundtrip() {
        let f = FileRec {
            name_off: 5,
            name_len: 9,
            size: 1 << 33,
            mtime_ns: -42,
            first_chunk: 7,
            n_chunks: 2,
            text_len: 99,
            flags: 1,
        };
        let mut v = Vec::new();
        f.encode(&mut v);
        assert_eq!(v.len(), FILE_REC);
        assert_eq!(FileRec::decode(&v), f);
        let c = ChunkRec {
            file_id: 1,
            flags: 1,
            first_line: 10,
            raw_len: 1000,
            byte_off: 1 << 34,
            comp_off: 1 << 35,
            comp_len: 55,
        };
        let mut v = Vec::new();
        c.encode(&mut v);
        assert_eq!(v.len(), CHUNK_REC);
        assert_eq!(ChunkRec::decode(&v), c);
    }
}
