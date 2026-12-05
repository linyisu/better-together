use serde::{de::DeserializeOwned, Serialize};
use thiserror::Error;

use crate::messages::{MAX_DATAGRAM_BYTES, MAX_RELIABLE_FRAME_BYTES};

const FLAG_RAW: u8 = 0;
const FLAG_ZSTD: u8 = 1;
/// Compress reliable frames larger than this threshold.
const COMPRESS_THRESHOLD_BYTES: usize = 512;
const ZSTD_COMPRESSION_LEVEL: i32 = 3;

#[derive(Debug, Error)]
pub enum CodecError {
    #[error("postcard serialization error: {0}")]
    Postcard(#[from] postcard::Error),
    #[error("zstd compression/decompression error: {0}")]
    Zstd(#[from] std::io::Error),
    #[error("frame length {0} exceeds maximum allowed {1}")]
    FrameTooLarge(usize, usize),
    #[error("frame is truncated or empty")]
    Truncated,
    #[error("unknown compression flag: {0}")]
    UnknownFlag(u8),
}

/// Encode a value with postcard into a raw byte vector.
pub fn encode_raw<T: Serialize>(value: &T) -> Result<Vec<u8>, CodecError> {
    Ok(postcard::to_allocvec(value)?)
}

/// Decode a value from raw postcard bytes.
pub fn decode_raw<T: DeserializeOwned>(bytes: &[u8]) -> Result<T, CodecError> {
    Ok(postcard::from_bytes(bytes)?)
}

/// Encode a datagram payload (uncompressed, bounded by `MAX_DATAGRAM_BYTES`).
pub fn encode_datagram<T: Serialize>(value: &T) -> Result<Vec<u8>, CodecError> {
    let raw = encode_raw(value)?;
    if raw.len() > MAX_DATAGRAM_BYTES {
        return Err(CodecError::FrameTooLarge(raw.len(), MAX_DATAGRAM_BYTES));
    }
    Ok(raw)
}

/// Decode a datagram payload.
pub fn decode_datagram<T: DeserializeOwned>(bytes: &[u8]) -> Result<T, CodecError> {
    if bytes.is_empty() {
        return Err(CodecError::Truncated);
    }
    if bytes.len() > MAX_DATAGRAM_BYTES {
        return Err(CodecError::FrameTooLarge(bytes.len(), MAX_DATAGRAM_BYTES));
    }
    decode_raw(bytes)
}

/// Encode a reliable stream frame: `[u32_le body_len][u8 flag][payload]`.
/// Automatically applies zstd compression when beneficial.
pub fn encode_reliable_frame<T: Serialize>(value: &T) -> Result<Vec<u8>, CodecError> {
    let raw = encode_raw(value)?;
    if raw.len() > MAX_RELIABLE_FRAME_BYTES {
        return Err(CodecError::FrameTooLarge(raw.len(), MAX_RELIABLE_FRAME_BYTES));
    }

    let (flag, payload) = if raw.len() >= COMPRESS_THRESHOLD_BYTES {
        let compressed = zstd::bulk::compress(&raw, ZSTD_COMPRESSION_LEVEL)?;
        if compressed.len() < raw.len() {
            (FLAG_ZSTD, compressed)
        } else {
            (FLAG_RAW, raw)
        }
    } else {
        (FLAG_RAW, raw)
    };

    let body_len = 1 + payload.len();
    if body_len > MAX_RELIABLE_FRAME_BYTES {
        return Err(CodecError::FrameTooLarge(body_len, MAX_RELIABLE_FRAME_BYTES));
    }

    let mut frame = Vec::with_capacity(4 + body_len);
    frame.extend_from_slice(&(body_len as u32).to_le_bytes());
    frame.push(flag);
    frame.extend_from_slice(&payload);
    Ok(frame)
}

/// Decode the body of a reliable stream frame (after the 4-byte length prefix has been read).
pub fn decode_reliable_body<T: DeserializeOwned>(body: &[u8]) -> Result<T, CodecError> {
    if body.is_empty() {
        return Err(CodecError::Truncated);
    }
    if body.len() > MAX_RELIABLE_FRAME_BYTES {
        return Err(CodecError::FrameTooLarge(body.len(), MAX_RELIABLE_FRAME_BYTES));
    }

    let flag = body[0];
    let payload = &body[1..];
    match flag {
        FLAG_RAW => decode_raw(payload),
        FLAG_ZSTD => {
            let decompressed = decompress_bounded(payload, MAX_RELIABLE_FRAME_BYTES)?;
            decode_raw(&decompressed)
        }
        other => Err(CodecError::UnknownFlag(other)),
    }
}

/// Compress arbitrary bytes (e.g. host JSON save data) with zstd.
pub fn compress_bytes(input: &[u8]) -> Result<Vec<u8>, CodecError> {
    Ok(zstd::bulk::compress(input, ZSTD_COMPRESSION_LEVEL)?)
}

/// Decompress zstd bytes with a strict upper bound to guard against decompression bombs.
pub fn decompress_bounded(input: &[u8], max_bytes: usize) -> Result<Vec<u8>, CodecError> {
    use std::io::Read;
    let decoder = zstd::stream::read::Decoder::new(input)?;
    let mut limited = decoder.take((max_bytes as u64) + 1);
    let mut out = Vec::new();
    limited.read_to_end(&mut out)?;
    if out.len() > max_bytes {
        return Err(CodecError::FrameTooLarge(out.len(), max_bytes));
    }
    Ok(out)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{MotionSnapshot, PlayerId, SceneId, WireEnvelope, WirePacket};

    #[test]
    fn roundtrip_datagram() {
        let env = WireEnvelope {
            sender: PlayerId(2),
            packet: WirePacket::PlayerMotion {
                scene_id: SceneId::from_name("Bellhart_01"),
                snapshot: MotionSnapshot {
                    seq: 42,
                    timestamp_ms: 12345,
                    x: 10.5,
                    y: -3.25,
                    vx: 4.0,
                    vy: 0.0,
                    scale_x: -1.0,
                },
            },
        };
        let bytes = encode_datagram(&env).unwrap();
        assert!(bytes.len() < 64, "motion datagram should be tiny: {} bytes", bytes.len());
        let decoded: WireEnvelope = decode_datagram(&bytes).unwrap();
        assert_eq!(decoded, env);
    }

    #[test]
    fn roundtrip_reliable_frame_with_compression() {
        let large_json = "{\"visited\":true,\"progress\":123456}".repeat(200);
        let compressed_save = compress_bytes(large_json.as_bytes()).unwrap();
        let env = WireEnvelope {
            sender: PlayerId::HOST,
            packet: WirePacket::HostSaveData {
                target_player_id: PlayerId(2),
                mode: crate::HostSaveSyncMode::FullHostSave,
                scene_name: "MossGrotto_01".into(),
                x: 1.0,
                y: 2.0,
                zstd_save_json: compressed_save,
            },
        };
        let frame = encode_reliable_frame(&env).unwrap();
        let len = u32::from_le_bytes(frame[0..4].try_into().unwrap()) as usize;
        assert_eq!(len, frame.len() - 4);
        let decoded: WireEnvelope = decode_reliable_body(&frame[4..]).unwrap();
        assert_eq!(decoded, env);
    }
}
