//! The `.sidx` index: format, writer and reader.

pub mod build;
pub mod format;
pub mod read;

pub use build::{
    build_to_temp, build_to_vec, build_to_writer, commit, BuildFile, BuildOptions, BuildStats,
    Source,
};
pub use format::{ChunkRec, FileRec, IndexMeta, CHUNK_LONG, FILE_BINARY};
pub use read::{ChunkReader, Index};

#[cfg(test)]
mod tests;
