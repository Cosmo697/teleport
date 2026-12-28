use std::collections::BTreeSet;
use std::net::SocketAddr;
use std::sync::Arc;

use iroh::address_lookup::MemoryLookup;
use iroh::endpoint::presets;
use iroh::{Endpoint, EndpointAddr, RelayMode, TransportAddr};
use teleport_core::transfer::hash_file_blake3;
use teleport_core::TeleportEngine;
use teleport_protocol::{
    read_frame, write_frame, ControlMsg, CoreCommand, DiagnosticsReport, EngineConfig,
    FolderMapping, Hello, PairResult, PeerPermission, PullRequest, PushOffer, StreamHeader,
    PROTOCOL_VERSION, TELEPORT_ALPN,
};
use tokio::task::JoinSet;

async fn start_test_engine(name: &str) -> (Arc<TeleportEngine>, tempfile::TempDir, tempfile::TempDir) {
    let data = tempfile::tempdir().unwrap();
    let share = tempfile::tempdir().unwrap();
    let engine = TeleportEngine::start(
        EngineConfig {
            data_dir: data.path().to_string_lossy().into(),
            share_dir: share.path().to_string_lossy().into(),
            display_name: name.into(),
            use_dpapi: false,
            local_only: true,
            auto_accept_pairs: false,
            enable_mdns: Some(false),
        },
        Arc::new(|_| {}),
    )
    .await
    .unwrap();
    (engine, data, share)
}

#[tokio::test]
async fn unpaired_peer_cannot_list_push_or_pull() {
    let (engine_b, _db, share_b) = start_test_engine("Bob").await;
    std::fs::write(share_b.path().join("secret.txt"), b"top-secret").unwrap();

    let lookup = MemoryLookup::new();
    let mut addrs = BTreeSet::new();
    for sa_str in engine_b.direct_addrs() {
        if let Ok(sa) = sa_str.parse::<SocketAddr>() {
            addrs.insert(TransportAddr::Ip(sa));
        }
    }
    let bob_addr = EndpointAddr {
        id: engine_b.endpoint_id(),
        addrs,
    };
    lookup.add_endpoint_info(bob_addr.clone());

    let rogue_ep = Endpoint::builder(presets::Minimal)
        .alpns(vec![TELEPORT_ALPN.to_vec()])
        .relay_mode(RelayMode::Disabled)
        .address_lookup(lookup)
        .bind()
        .await
        .unwrap();

    let conn = rogue_ep.connect(bob_addr, TELEPORT_ALPN).await.unwrap();

    // 1. Control stream ListDir must be dropped/rejected for unpaired peer
    let (mut send, mut recv) = conn.open_bi().await.unwrap();
    write_frame(
        &mut send,
        &StreamHeader::Control(Hello {
            protocol_version: PROTOCOL_VERSION,
            display_name: "Rogue".into(),
            capabilities: vec![],
        }),
    )
    .await
    .unwrap();
    let _ = write_frame(
        &mut send,
        &ControlMsg::ListDirReq {
            req_id: 1,
            rel_path: "".into(),
        },
    )
    .await;
    let ctrl_resp: Result<Option<ControlMsg>, _> = read_frame(&mut recv).await;
    assert!(matches!(ctrl_resp, Ok(None) | Err(_)));

    // 2. PushFile must be rejected and leave nothing on disk
    let (mut psend, mut precv) = conn.open_bi().await.unwrap();
    let _ = write_frame(
        &mut psend,
        &StreamHeader::PushFile(PushOffer {
            transfer_id: "rogue-tx".into(),
            rel_path: "pwned.txt".into(),
            total_bytes: 5,
            blake3_hash: None,
            modified_unix_ms: 0,
            compression: None,
        }),
    )
    .await;
    let push_resp: Result<Option<teleport_protocol::PushReply>, _> = read_frame(&mut precv).await;
    assert!(matches!(push_resp, Ok(None) | Err(_)));
    assert!(!share_b.path().join("pwned.txt").exists());

    // 3. PullFile must be rejected
    let (mut rsend, mut rrecv) = conn.open_bi().await.unwrap();
    let _ = write_frame(
        &mut rsend,
        &StreamHeader::PullFile(PullRequest {
            transfer_id: "rogue-pull".into(),
            rel_path: "secret.txt".into(),
            offset: 0,
            accept_compression: false,
        }),
    )
    .await;
    let pull_resp: Result<Option<teleport_protocol::PullReply>, _> = read_frame(&mut rrecv).await;
    assert!(matches!(pull_resp, Ok(None) | Err(_)));

    rogue_ep.close().await;
    engine_b.shutdown().await;
}

#[tokio::test]
async fn permissions_and_stealth_mode_are_enforced() {
    let (engine_a, _da, share_a) = start_test_engine("Alice").await;
    let (engine_b, _db, share_b) = start_test_engine("Bob").await;

    let invite = engine_b
        .execute_command(CoreCommand::CreateInviteTicket)
        .await
        .unwrap();
    let pair_val = engine_a
        .execute_command(CoreCommand::PairWithTicket {
            ticket: invite["ticket"].as_str().unwrap().to_string(),
            permission: PeerPermission::FullPortal,
            folder_mapping: Some(FolderMapping::SharedRoot),
        })
        .await
        .unwrap();
    let pair: PairResult = serde_json::from_value(pair_val).unwrap();
    let bob_id = pair.endpoint_id;
    let alice_id = engine_a.endpoint_id().to_string();

    let bob_alice_dir = share_b.path().join("Alice");
    std::fs::create_dir_all(&bob_alice_dir).unwrap();
    std::fs::write(bob_alice_dir.join("seeded.txt"), b"hello").unwrap();

    let sample = share_a.path().join("sample.txt");
    std::fs::write(&sample, b"alice payload").unwrap();

    // 1. DropOnly: push succeeds, list & pull fail
    engine_b
        .execute_command(CoreCommand::UpdatePeer {
            endpoint_id: alice_id.clone(),
            permission: PeerPermission::DropOnly,
            folder_mapping: FolderMapping::DedicatedSubfolder {
                subfolder_name: "Alice".into(),
            },
            display_name: None,
        })
        .await
        .unwrap();

    assert!(engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id.clone(),
            local_path: sample.to_string_lossy().into(),
            remote_rel_path: "drop_ok.txt".into(),
            transfer_id: None,
        })
        .await
        .is_ok());
    assert!(bob_alice_dir.join("drop_ok.txt").exists());
    assert!(engine_a
        .execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: bob_id.clone(),
            rel_path: "".into(),
        })
        .await
        .is_err());
    assert!(engine_a
        .open_pull(&bob_id, "seeded.txt", 0)
        .await
        .is_err());

    // 2. ReadOnly: list & pull succeed, push fails
    engine_b
        .execute_command(CoreCommand::UpdatePeer {
            endpoint_id: alice_id.clone(),
            permission: PeerPermission::ReadOnly,
            folder_mapping: FolderMapping::DedicatedSubfolder {
                subfolder_name: "Alice".into(),
            },
            display_name: None,
        })
        .await
        .unwrap();

    assert!(engine_a
        .execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: bob_id.clone(),
            rel_path: "".into(),
        })
        .await
        .is_ok());
    assert!(engine_a.open_pull(&bob_id, "seeded.txt", 0).await.is_ok());
    assert!(engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id.clone(),
            local_path: sample.to_string_lossy().into(),
            remote_rel_path: "blocked_write.txt".into(),
            transfer_id: None,
        })
        .await
        .is_err());
    assert!(!bob_alice_dir.join("blocked_write.txt").exists());

    // 3. FullPortal + StealthMode ON -> list & push fail with stealth message
    engine_b
        .execute_command(CoreCommand::UpdatePeer {
            endpoint_id: alice_id,
            permission: PeerPermission::FullPortal,
            folder_mapping: FolderMapping::DedicatedSubfolder {
                subfolder_name: "Alice".into(),
            },
            display_name: None,
        })
        .await
        .unwrap();

    engine_b
        .execute_command(CoreCommand::SetStealthMode { enabled: true })
        .await
        .unwrap();

    let ls_err = engine_a
        .execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: bob_id.clone(),
            rel_path: "".into(),
        })
        .await
        .unwrap_err()
        .to_string();
    assert!(ls_err.to_lowercase().contains("stealth"), "got: {ls_err}");

    let push_err = engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id.clone(),
            local_path: sample.to_string_lossy().into(),
            remote_rel_path: "stealth_blocked.txt".into(),
            transfer_id: None,
        })
        .await
        .unwrap_err()
        .to_string();
    assert!(push_err.to_lowercase().contains("stealth"), "got: {push_err}");

    // 4. StealthMode OFF -> list succeeds again
    engine_b
        .execute_command(CoreCommand::SetStealthMode { enabled: false })
        .await
        .unwrap();
    assert!(engine_a
        .execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: bob_id,
            rel_path: "".into(),
        })
        .await
        .is_ok());

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}

#[tokio::test]
async fn concurrent_batch_push_and_diagnostics_redaction() {
    let (engine_a, _da, share_a) = start_test_engine("Alice").await;
    let (engine_b, _db, share_b) = start_test_engine("Bob").await;

    let invite = engine_b
        .execute_command(CoreCommand::CreateInviteTicket)
        .await
        .unwrap();
    let pair_val = engine_a
        .execute_command(CoreCommand::PairWithTicket {
            ticket: invite["ticket"].as_str().unwrap().to_string(),
            permission: PeerPermission::FullPortal,
            folder_mapping: Some(FolderMapping::SharedRoot),
        })
        .await
        .unwrap();
    let bob_id = pair_val["endpoint_id"].as_str().unwrap().to_string();

    let mut set = JoinSet::new();
    let mut expected = Vec::new();
    for i in 0..12usize {
        let name = format!("batch_secret_file_{i:02}.bin");
        let src = share_a.path().join(&name);
        let data: Vec<u8> = (0..(64 * 1024 + i * 137)).map(|b| ((b + i) % 251) as u8).collect();
        std::fs::write(&src, &data).unwrap();
        let hash = hash_file_blake3(src.clone()).await.unwrap();
        expected.push((name.clone(), hash));

        let ea = engine_a.clone();
        let bid = bob_id.clone();
        set.spawn(async move {
            ea.execute_command(CoreCommand::PushFile {
                endpoint_id: bid,
                local_path: src.to_string_lossy().into(),
                remote_rel_path: name,
                transfer_id: None,
            })
            .await
            .unwrap();
        });
    }

    while let Some(res) = set.join_next().await {
        res.unwrap();
    }

    let bob_alice_dir = share_b.path().join("Alice");
    for (name, exp_hash) in &expected {
        let actual_hash = hash_file_blake3(bob_alice_dir.join(name)).await.unwrap();
        assert_eq!(&actual_hash, exp_hash, "hash mismatch for {name}");
    }

    // Export diagnostics and verify redaction (no filenames, no full endpoint id)
    let diag_val = engine_b
        .execute_command(CoreCommand::ExportDiagnostics)
        .await
        .unwrap();
    let diag_json = serde_json::to_string(&diag_val).unwrap();
    let report: DiagnosticsReport = serde_json::from_value(diag_val).unwrap();

    assert_eq!(report.peer_count, 1);
    assert!(report.transfer_summary.completed >= 12);
    assert_eq!(report.endpoint_id_short.len(), 12);
    assert!(!diag_json.contains("batch_secret_file"));
    assert!(!diag_json.contains(&engine_b.endpoint_id().to_string()));
    assert!(!diag_json.contains("secret_key"));

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}
