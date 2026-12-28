use serde::{de::DeserializeOwned, Serialize};
use thiserror::Error;
use tokio::io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt};

use crate::MAX_FRAME_BYTES;

#[derive(Debug, Error)]
pub enum FramingError {
    #[error("frame length {0} exceeds maximum {1}")]
    FrameTooLarge(usize, usize),
    #[error("unexpected EOF while reading frame")]
    UnexpectedEof,
    #[error("json error: {0}")]
    Json(#[from] serde_json::Error),
    #[error("io error: {0}")]
    Io(#[from] std::io::Error),
}

/// Write a single 4-byte big-endian length-prefixed JSON frame.
pub async fn write_frame<W, T>(writer: &mut W, value: &T) -> Result<(), FramingError>
where
    W: AsyncWrite + Unpin,
    T: Serialize,
{
    let payload = serde_json::to_vec(value)?;
    if payload.len() > MAX_FRAME_BYTES {
        return Err(FramingError::FrameTooLarge(payload.len(), MAX_FRAME_BYTES));
    }
    let len = payload.len() as u32;
    writer.write_all(&len.to_be_bytes()).await?;
    writer.write_all(&payload).await?;
    writer.flush().await?;
    Ok(())
}

/// Read a single 4-byte big-endian length-prefixed JSON frame.
/// Returns `Ok(None)` on clean EOF before the length header.
pub async fn read_frame<R, T>(reader: &mut R) -> Result<Option<T>, FramingError>
where
    R: AsyncRead + Unpin,
    T: DeserializeOwned,
{
    let mut len_buf = [0u8; 4];
    match reader.read_exact(&mut len_buf).await {
        Ok(_) => {}
        Err(e) if e.kind() == std::io::ErrorKind::UnexpectedEof => return Ok(None),
        Err(e) => return Err(FramingError::Io(e)),
    }
    let len = u32::from_be_bytes(len_buf) as usize;
    if len == 0 || len > MAX_FRAME_BYTES {
        return Err(FramingError::FrameTooLarge(len, MAX_FRAME_BYTES));
    }
    let mut buf = vec![0u8; len];
    reader.read_exact(&mut buf).await.map_err(|e| {
        if e.kind() == std::io::ErrorKind::UnexpectedEof {
            FramingError::UnexpectedEof
        } else {
            FramingError::Io(e)
        }
    })?;
    let val = serde_json::from_slice(&buf)?;
    Ok(Some(val))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::wire::{ControlMsg, StreamHeader};

    #[tokio::test]
    async fn round_trip_frame() {
        let (mut tx, mut rx) = tokio::io::duplex(4096);
        let msg = StreamHeader::Control(crate::wire::Hello {
            protocol_version: 1,
            display_name: "Alice".into(),
            capabilities: vec!["watch".into(), "resume".into()],
        });
        write_frame(&mut tx, &msg).await.unwrap();
        let decoded: StreamHeader = read_frame(&mut rx).await.unwrap().unwrap();
        match decoded {
            StreamHeader::Control(h) => assert_eq!(h.display_name, "Alice"),
            _ => panic!("unexpected variant"),
        }

        let ping = ControlMsg::Ping { ts_ms: 42 };
        write_frame(&mut tx, &ping).await.unwrap();
        let decoded_ping: ControlMsg = read_frame(&mut rx).await.unwrap().unwrap();
        match decoded_ping {
            ControlMsg::Ping { ts_ms } => assert_eq!(ts_ms, 42),
            _ => panic!("unexpected variant"),
        }
    }

    #[tokio::test]
    async fn clean_eof_returns_none() {
        let (tx, mut rx) = tokio::io::duplex(64);
        drop(tx);
        let res: Option<ControlMsg> = read_frame(&mut rx).await.unwrap();
        assert!(res.is_none());
    }
}
