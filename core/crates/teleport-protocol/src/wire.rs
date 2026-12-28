use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine};
use serde::{Deserialize, Serialize};
use thiserror::Error;

pub const INVITE_PREFIX: &str = "teleport://pair/";

#[derive(Debug, Error)]
pub enum TicketError {
    #[error("invite ticket must start with '{INVITE_PREFIX}'")]
    InvalidPrefix,
    #[error("invalid base64 payload: {0}")]
    Base64(#[from] base64::DecodeError),
    #[error("invalid ticket json: {0}")]
    Json(#[from] serde_json::Error),
    #[error("ticket missing required field: {0}")]
    MissingField(&'static str),
}

/// Shareable invite ticket for zero-account WAN/LAN pairing.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct InviteTicket {
    pub endpoint_id: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub relay_url: Option<String>,
    #[serde(default)]
    pub direct_addrs: Vec<String>,
    pub display_name: String,
    pub pair_secret: String,
}

impl InviteTicket {
    pub fn encode(&self) -> Result<String, TicketError> {
        let json = serde_json::to_vec(self)?;
        Ok(format!("{INVITE_PREFIX}{}", URL_SAFE_NO_PAD.encode(json)))
    }

    pub fn decode(raw: &str) -> Result<Self, TicketError> {
        let trimmed = raw.trim();
        let b64 = trimmed
            .strip_prefix(INVITE_PREFIX)
            .ok_or(TicketError::InvalidPrefix)?;
        let bytes = URL_SAFE_NO_PAD.decode(b64)?;
        let ticket: InviteTicket = serde_json::from_slice(&bytes)?;
        if ticket.endpoint_id.trim().is_empty() {
            return Err(TicketError::MissingField("endpoint_id"));
        }
        if ticket.pair_secret.trim().is_empty() {
            return Err(TicketError::MissingField("pair_secret"));
        }
        Ok(ticket)
    }
}

/// First frame sent on every newly opened bidirectional QUIC stream.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum StreamHeader {
    PairHandshake(PairRequest),
    Control(Hello),
    PushFile(PushOffer),
    PullFile(PullRequest),
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct Hello {
    pub protocol_version: u32,
    pub display_name: String,
    #[serde(default)]
    pub capabilities: Vec<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PairRequest {
    pub display_name: String,
    pub pair_secret: String,
    pub protocol_version: u32,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PairResponse {
    pub accepted: bool,
    pub display_name: String,
    pub sas_code: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
}

/// Directory entry returned over the control stream and exposed to the UI.
#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct DirEntry {
    pub name: String,
    pub rel_path: String,
    pub is_dir: bool,
    pub size_bytes: u64,
    pub modified_unix_ms: u64,
}

#[derive(Debug, Clone, Copy, Serialize, Deserialize, PartialEq, Eq)]
#[serde(rename_all = "snake_case")]
pub enum FsDeltaKind {
    Created,
    Modified,
    Removed,
}

#[derive(Debug, Clone, Serialize, Deserialize, PartialEq, Eq)]
pub struct FsDelta {
    pub kind: FsDeltaKind,
    pub rel_path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub entry: Option<DirEntry>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "msg", rename_all = "snake_case")]
pub enum ControlMsg {
    ListDirReq {
        req_id: u64,
        rel_path: String,
    },
    ListDirResp {
        req_id: u64,
        rel_path: String,
        entries: Vec<DirEntry>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    },
    SubscribeWatch,
    FsDeltaEvent(FsDelta),
    CreateDirReq {
        req_id: u64,
        rel_path: String,
    },
    CreateDirResp {
        req_id: u64,
        ok: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    },
    DeleteReq {
        req_id: u64,
        rel_path: String,
    },
    DeleteResp {
        req_id: u64,
        ok: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    },
    GetThumbnailReq {
        req_id: u64,
        rel_path: String,
        max_px: u32,
    },
    GetThumbnailResp {
        req_id: u64,
        mime: String,
        data_b64: String,
        width: u32,
        height: u32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        error: Option<String>,
    },
    BeamText {
        id: String,
        text: String,
        sender_name: String,
        timestamp_unix_ms: u64,
    },
    StealthStatus {
        enabled: bool,
    },
    Ping {
        ts_ms: u64,
    },
    Pong {
        ts_ms: u64,
    },
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PushOffer {
    pub transfer_id: String,
    pub rel_path: String,
    pub total_bytes: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub blake3_hash: Option<String>,
    pub modified_unix_ms: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub compression: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PushReply {
    pub accepted: bool,
    pub resume_offset: u64,
    pub resolved_rel_path: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub compression: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PullRequest {
    pub transfer_id: String,
    pub rel_path: String,
    pub offset: u64,
    #[serde(default)]
    pub accept_compression: bool,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct PullReply {
    pub accepted: bool,
    pub total_bytes: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub blake3_hash: Option<String>,
    pub modified_unix_ms: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reason: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub compression: Option<String>,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TransferComplete {
    pub blake3_hash: String,
    pub total_bytes: u64,
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TransferAck {
    pub verified: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub resolved_rel_path: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub error: Option<String>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn invite_ticket_round_trip() {
        let ticket = InviteTicket {
            endpoint_id: "abc123def456".into(),
            relay_url: Some("https://use1-1.relay.n0.iroh.link.".into()),
            direct_addrs: vec!["192.168.1.10:54321".into(), "100.64.0.5:54321".into()],
            display_name: "Mike's PC".into(),
            pair_secret: "secret-nonce-999".into(),
        };
        let encoded = ticket.encode().unwrap();
        assert!(encoded.starts_with(INVITE_PREFIX));
        let decoded = InviteTicket::decode(&encoded).unwrap();
        assert_eq!(decoded, ticket);
    }

    #[test]
    fn invite_ticket_rejects_bad_prefix() {
        assert!(InviteTicket::decode("http://evil.com/pair").is_err());
    }
}
