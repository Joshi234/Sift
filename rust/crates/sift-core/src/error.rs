//! Error type shared by the engine.

use std::fmt;

#[derive(Debug)]
pub enum Error {
    /// The query itself is invalid (bad regex, empty search...).
    Query(String),
    /// A filesystem problem.
    Io(std::io::Error),
    /// The index file is damaged, truncated or from another version.
    Index(String),
    /// Anything else.
    Other(String),
}

pub type Result<T> = std::result::Result<T, Error>;

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Error::Query(m) => write!(f, "{m}"),
            Error::Io(e) => write!(f, "{e}"),
            Error::Index(m) => write!(f, "index: {m}"),
            Error::Other(m) => write!(f, "{m}"),
        }
    }
}

impl std::error::Error for Error {}

impl From<std::io::Error> for Error {
    fn from(e: std::io::Error) -> Self {
        Error::Io(e)
    }
}

impl Error {
    pub fn kind(&self) -> &'static str {
        match self {
            Error::Query(_) => "query",
            Error::Io(_) => "io",
            Error::Index(_) => "index",
            Error::Other(_) => "internal",
        }
    }
}
