use data_encoding::BASE32_NOPAD;
use iroh::EndpointAddr;
use serde::{Deserialize, Serialize};

use crate::error::CoreError;

const TICKET_PREFIX: &str = "BT1-";

/// Self-contained P2P room ticket shared between Host and joining peers.
///
/// Encodes the host's `iroh::EndpointAddr` (public key + optional relay URL + direct LAN addresses)
/// together with room metadata into a compact, case-insensitive Base32 string (`BT1-...`).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct RoomTicket {
    pub addr: EndpointAddr,
    pub room_name: String,
    pub room_pin: String,
}

impl RoomTicket {
    pub fn new(addr: EndpointAddr, room_name: impl Into<String>, room_pin: impl Into<String>) -> Self {
        Self {
            addr,
            room_name: room_name.into(),
            room_pin: room_pin.into(),
        }
    }

    /// Encode this ticket as a compact copy-pasteable string (`BT1-...`).
    pub fn encode(&self) -> Result<String, CoreError> {
        let bytes = bt_protocol::encode_raw(self)?;
        let encoded = BASE32_NOPAD.encode(&bytes);
        Ok(format!("{TICKET_PREFIX}{encoded}"))
    }

    /// Decode a `BT1-...` ticket string (whitespace- and case-insensitive).
    pub fn decode(input: &str) -> Result<Self, CoreError> {
        let cleaned: String = input
            .chars()
            .filter(|c| !c.is_whitespace())
            .collect();
        let upper = cleaned.to_ascii_uppercase();
        let payload = upper
            .strip_prefix(TICKET_PREFIX)
            .ok_or_else(|| CoreError::InvalidTicket("missing BT1- prefix".into()))?;
        let bytes = BASE32_NOPAD
            .decode(payload.as_bytes())
            .map_err(|e| CoreError::InvalidTicket(format!("base32 decode failed: {e}")))?;
        let ticket: Self = bt_protocol::decode_raw(&bytes)
            .map_err(|e| CoreError::InvalidTicket(format!("payload decode failed: {e}")))?;
        Ok(ticket)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use iroh::SecretKey;
    use std::net::{IpAddr, Ipv4Addr, SocketAddr};

    #[test]
    fn ticket_roundtrip_case_and_whitespace_insensitive() {
        let key = SecretKey::from_bytes(&[7u8; 32]);
        let mut addr = EndpointAddr::new(key.public());
        addr = addr.with_ip_addr(SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), 27100));

        let ticket = RoomTicket::new(addr, "Pharloom", "1234");
        let encoded = ticket.encode().unwrap();
        assert!(encoded.starts_with("BT1-"));

        let messy = format!("  {} \n", encoded.to_ascii_lowercase());
        let decoded = RoomTicket::decode(&messy).unwrap();
        assert_eq!(decoded, ticket);
    }
}
