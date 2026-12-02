//! Sift 2 search engine core.
//!
//! A dictionary index over zstd-compressed chunks of the project's text
//! ("compression in reverse", see docs/DESIGN.md and docs/INDEX_FORMAT.md).

#![allow(
    clippy::too_many_arguments,
    clippy::type_complexity,
    clippy::large_enum_variant,
    clippy::needless_range_loop,
    clippy::needless_late_init,
    clippy::chunks_exact_to_as_chunks
)]

pub mod cache;
pub mod cache_dir;
pub mod chunk;
pub mod decode;
pub mod engine;
pub mod error;
pub mod filters;
pub mod hit;
pub mod index;
pub mod matcher;
pub mod plan;
pub mod postings;
pub mod search;
pub mod server;
pub mod tokenize;
pub mod walk;

pub use engine::{Config, Engine};
pub use error::{Error, Result};
pub use filters::FileFilter;
pub use hit::{FileResult, Hit};
pub use matcher::QuerySpec;
pub use search::{SearchParams, Summary};
