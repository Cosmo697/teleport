pub mod framing;
pub mod types;
pub mod wire;

/// QUIC Application-Layer Protocol Negotiation identifier for Teleport v1.
pub const TELEPORT_ALPN: &[u8] = b"/teleport/v1";

/// Wire protocol version.
pub const PROTOCOL_VERSION: u32 = 1;

/// Maximum size of a single length-prefixed control/metadata frame (4 MiB).
pub const MAX_FRAME_BYTES: usize = 4 * 1024 * 1024;

/// Streaming chunk size for file transfers (256 KiB).
pub const CHUNK_SIZE: usize = 256 * 1024;

/// Internal temp folder inside share roots for atomic writes and resume state.
pub const TEMP_DIR_NAME: &str = ".teleport-tmp";

pub use framing::{read_frame, write_frame, FramingError};
pub use types::*;
pub use wire::*;
