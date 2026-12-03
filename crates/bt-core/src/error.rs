use thiserror::Error;

#[derive(Debug, Error)]
pub enum CoreError {
    #[error("codec error: {0}")]
    Codec(#[from] bt_protocol::CodecError),
    #[error("invalid room ticket: {0}")]
    InvalidTicket(String),
    #[error("transport error: {0}")]
    Transport(String),
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
    #[error("invalid state: {0}")]
    InvalidState(String),
    #[error("backend not yet implemented: {0}")]
    UnsupportedBackend(&'static str),
}
