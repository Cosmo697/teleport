use std::sync::{Arc, Mutex};
use std::time::Duration;

use teleport_core::sandbox::{PartFilePaths, PartMeta};
use teleport_core::transfer::hash_file_blake3;
use teleport_core::TeleportEngine;
use teleport_protocol::{
    ConnectionMode, CoreCommand, CoreEvent, DirListingResult, EngineConfig, FolderMapping,
    PairResult, PathTelemetry, PeerPermission,
};

#[tokio::test]
async fn two_engines_pair_list_watch_push_resume_and_pull() {
    let dir_a = tempfile::tempdir().unwrap();
    let share_a = tempfile::tempdir().unwrap();
    let dir_b = tempfile::tempdir().unwrap();
    let share_b = tempfile::tempdir().unwrap();

    let events_a: Arc<Mutex<Vec<CoreEvent>>> = Arc::new(Mutex::new(Vec::new()));
    let events_a_cb = events_a.clone();

    let engine_a = TeleportEngine::start(
        EngineConfig {
            data_dir: dir_a.path().to_string_lossy().into(),
            share_dir: share_a.path().to_string_lossy().into(),
            display_name: "Alice".into(),
            use_dpapi: false,
            local_only: true,
            auto_accept_pairs: false,
            enable_mdns: Some(false),
        },
        Arc::new(move |ev| {
            events_a_cb.lock().unwrap().push(ev);
        }),
    )
    .await
    .unwrap();

    let engine_b = TeleportEngine::start(
        EngineConfig {
            data_dir: dir_b.path().to_string_lossy().into(),
            share_dir: share_b.path().to_string_lossy().into(),
            display_name: "Bob".into(),
            use_dpapi: false,
            local_only: true,
            auto_accept_pairs: false,
            enable_mdns: Some(false),
        },
        Arc::new(|_| {}),
    )
    .await
    .unwrap();

    // 1. Bob creates an invite ticket; Alice pairs using it.
    let ticket_val = engine_b
        .execute_command(CoreCommand::CreateInviteTicket)
        .await
        .unwrap();
    let ticket = ticket_val["ticket"].as_str().unwrap().to_string();

    let pair_val = engine_a
        .execute_command(CoreCommand::PairWithTicket {
            ticket,
            permission: PeerPermission::FullPortal,
            folder_mapping: Some(FolderMapping::SharedRoot),
        })
        .await
        .unwrap();
    let pair_res: PairResult = serde_json::from_value(pair_val).unwrap();
    assert!(pair_res.accepted);
    assert_eq!(pair_res.sas_code.len(), 6);
    let bob_id = pair_res.endpoint_id;

    // 2. Verify telemetry classifies loopback as DirectLan
    let tel_val = engine_a
        .execute_command(CoreCommand::GetPeerTelemetry {
            endpoint_id: bob_id.clone(),
        })
        .await
        .unwrap();
    let tel: PathTelemetry = serde_json::from_value(tel_val).unwrap();
    assert_eq!(tel.mode, ConnectionMode::DirectLan);

    // Bob assigns Alice to DedicatedSubfolder("Alice") on auto-accept via invite secret.
    let bob_alice_root = share_b.path().join("Alice");
    std::fs::create_dir_all(&bob_alice_root).unwrap();
    std::fs::write(bob_alice_root.join("welcome.txt"), b"Hello from Bob!").unwrap();

    // 3. Alice subscribes to Bob's watch stream and lists Bob's folder
    engine_a
        .execute_command(CoreCommand::SubscribeRemoteWatch {
            endpoint_id: bob_id.clone(),
        })
        .await
        .unwrap();

    let ls_val = engine_a
        .execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: bob_id.clone(),
            rel_path: "".into(),
        })
        .await
        .unwrap();
    let listing: DirListingResult = serde_json::from_value(ls_val).unwrap();
    assert_eq!(listing.entries.len(), 1);
    assert_eq!(listing.entries[0].name, "welcome.txt");

    // 4. Create a file on Bob's side and verify live FsDelta arrives at Alice
    tokio::time::sleep(Duration::from_millis(200)).await;
    std::fs::write(bob_alice_root.join("live_note.txt"), b"live delta!").unwrap();

    let mut saw_delta = false;
    for _ in 0..30 {
        tokio::time::sleep(Duration::from_millis(100)).await;
        let evs = events_a.lock().unwrap();
        if evs.iter().any(|e| match e {
            CoreEvent::RemoteFsDelta { delta, .. } => delta.rel_path.contains("live_note.txt"),
            _ => false,
        }) {
            saw_delta = true;
            break;
        }
    }
    assert!(saw_delta, "expected live RemoteFsDelta for live_note.txt");

    // 5. Push a 4 MB file from Alice -> Bob and verify BLAKE3 equality
    let big_src = share_a.path().join("big_payload.bin");
    let big_data: Vec<u8> = (0..(4 * 1024 * 1024)).map(|i| (i % 251) as u8).collect();
    std::fs::write(&big_src, &big_data).unwrap();
    let expected_hash = hash_file_blake3(big_src.clone()).await.unwrap();

    let push_val = engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id.clone(),
            local_path: big_src.to_string_lossy().into(),
            remote_rel_path: "big_payload.bin".into(),
            transfer_id: Some("tx-big-1".into()),
        })
        .await
        .unwrap();
    assert_eq!(push_val["blake3_hash"].as_str().unwrap(), expected_hash);

    let bob_big = bob_alice_root.join("big_payload.bin");
    let bob_hash = hash_file_blake3(bob_big).await.unwrap();
    assert_eq!(bob_hash, expected_hash);

    // 6. Test resume from a pre-seeded partial `.part` file
    let resume_src = share_a.path().join("resume_me.bin");
    let resume_data: Vec<u8> = (0..(1024 * 1024)).map(|i| ((i * 7) % 253) as u8).collect();
    std::fs::write(&resume_src, &resume_data).unwrap();
    let resume_expected_hash = hash_file_blake3(resume_src.clone()).await.unwrap();

    let part_paths = PartFilePaths::for_transfer(&bob_alice_root, "tx-resume-1").unwrap();
    std::fs::write(&part_paths.part_path, &resume_data[..300_000]).unwrap();
    part_paths
        .write_meta(&PartMeta {
            transfer_id: "tx-resume-1".into(),
            rel_path: "resume_me.bin".into(),
            total_bytes: resume_data.len() as u64,
            expected_hash: Some(resume_expected_hash.clone()),
        })
        .unwrap();

    let resume_val = engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id.clone(),
            local_path: resume_src.to_string_lossy().into(),
            remote_rel_path: "resume_me.bin".into(),
            transfer_id: Some("tx-resume-1".into()),
        })
        .await
        .unwrap();
    assert_eq!(
        resume_val["blake3_hash"].as_str().unwrap(),
        resume_expected_hash
    );
    let bob_resumed_hash = hash_file_blake3(bob_alice_root.join("resume_me.bin"))
        .await
        .unwrap();
    assert_eq!(bob_resumed_hash, resume_expected_hash);

    // 7. Test PullHandle streaming read (used by Win32 OLE IStream drag-out)
    let mut handle = engine_a.open_pull(&bob_id, "welcome.txt", 0).await.unwrap();
    assert_eq!(handle.total_bytes, 15);
    let mut collected = Vec::new();
    let mut buf = [0u8; 64];
    loop {
        let n = handle.read_chunk(&mut buf).await.unwrap();
        if n == 0 {
            break;
        }
        collected.extend_from_slice(&buf[..n]);
    }
    assert_eq!(collected, b"Hello from Bob!");

    // 8. Test PullFile to disk
    let pull_dest = share_a.path().join("pulled_big.bin");
    let pull_val = engine_a
        .execute_command(CoreCommand::PullFile {
            endpoint_id: bob_id,
            remote_rel_path: "big_payload.bin".into(),
            local_dest_path: pull_dest.to_string_lossy().into(),
            transfer_id: None,
        })
        .await
        .unwrap();
    assert_eq!(pull_val["blake3_hash"].as_str().unwrap(), expected_hash);
    assert_eq!(hash_file_blake3(pull_dest).await.unwrap(), expected_hash);

    // 9. Verify ListLocalDir scoped to peer returns Bob's mapped Alice subfolder and local_path is recorded in history
    let alice_id = engine_a.endpoint_id().to_string();
    let local_val = engine_b
        .execute_command(CoreCommand::ListLocalDir {
            rel_path: "".into(),
            endpoint_id: Some(alice_id),
        })
        .await
        .unwrap();
    let local_listing: DirListingResult = serde_json::from_value(local_val).unwrap();
    assert!(local_listing.root_path.ends_with("Alice"), "root_path was {}", local_listing.root_path);
    assert!(local_listing.entries.iter().any(|e| e.name == "big_payload.bin"));

    let hist_val = engine_b
        .execute_command(CoreCommand::GetTransferHistory { limit: 10 })
        .await
        .unwrap();
    let hist: Vec<teleport_protocol::TransferHistoryRecord> = serde_json::from_value(hist_val).unwrap();
    assert!(hist.iter().any(|h| h.local_path.as_deref().map(|p| p.ends_with("big_payload.bin")).unwrap_or(false)));

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}

#[tokio::test]
async fn accepter_can_list_push_and_pull_from_dialer() {
    let dir_a = tempfile::tempdir().unwrap();
    let share_a = tempfile::tempdir().unwrap();
    let dir_b = tempfile::tempdir().unwrap();
    let share_b = tempfile::tempdir().unwrap();

    let engine_a = TeleportEngine::start(
        EngineConfig {
            data_dir: dir_a.path().to_string_lossy().into(),
            share_dir: share_a.path().to_string_lossy().into(),
            display_name: "Alice".into(),
            use_dpapi: false,
            local_only: true,
            auto_accept_pairs: false,
            enable_mdns: Some(false),
        },
        Arc::new(|_| {}),
    )
    .await
    .unwrap();

    let engine_b = TeleportEngine::start(
        EngineConfig {
            data_dir: dir_b.path().to_string_lossy().into(),
            share_dir: share_b.path().to_string_lossy().into(),
            display_name: "Bob".into(),
            use_dpapi: false,
            local_only: true,
            auto_accept_pairs: false,
            enable_mdns: Some(false),
        },
        Arc::new(|_| {}),
    )
    .await
    .unwrap();

    // Alice (dialer) connects to Bob (accepter) using Bob's invite ticket.
    let ticket_val = engine_b
        .execute_command(CoreCommand::CreateInviteTicket)
        .await
        .unwrap();
    let ticket = ticket_val["ticket"].as_str().unwrap().to_string();

    let pair_val = engine_a
        .execute_command(CoreCommand::PairWithTicket {
            ticket,
            permission: PeerPermission::FullPortal,
            folder_mapping: Some(FolderMapping::SharedRoot),
        })
        .await
        .unwrap();
    let pair_res: PairResult = serde_json::from_value(pair_val).unwrap();
    assert!(pair_res.accepted);
    let alice_id = engine_a.endpoint_id().to_string();

    // Seed a file inside Alice's share folder
    let alice_file = share_a.path().join("from_alice.bin");
    let alice_data: Vec<u8> = (0..(128 * 1024)).map(|i| (i % 247) as u8).collect();
    std::fs::write(&alice_file, &alice_data).unwrap();
    let alice_hash = hash_file_blake3(alice_file).await.unwrap();

    // Bob (the accepter) lists Alice's share folder over the EXISTING connection!
    let ls_val = tokio::time::timeout(
        Duration::from_secs(3),
        engine_b.execute_command(CoreCommand::ListRemoteDir {
            endpoint_id: alice_id.clone(),
            rel_path: "".into(),
        }),
    )
    .await
    .expect("reverse ListRemoteDir must not hang/timeout")
    .unwrap();
    let listing: DirListingResult = serde_json::from_value(ls_val).unwrap();
    assert_eq!(listing.entries.len(), 1);
    assert_eq!(listing.entries[0].name, "from_alice.bin");

    // Bob pushes a file back to Alice
    let bob_src = share_b.path().join("from_bob.txt");
    std::fs::write(&bob_src, b"Reverse push works!").unwrap();
    engine_b
        .execute_command(CoreCommand::PushFile {
            endpoint_id: alice_id.clone(),
            local_path: bob_src.to_string_lossy().into(),
            remote_rel_path: "from_bob.txt".into(),
            transfer_id: None,
        })
        .await
        .unwrap();
    assert_eq!(
        std::fs::read_to_string(share_a.path().join("from_bob.txt")).unwrap(),
        "Reverse push works!"
    );

    // Bob pulls from_alice.bin over the existing connection
    let mut handle = engine_b.open_pull(&alice_id, "from_alice.bin", 0).await.unwrap();
    assert_eq!(handle.total_bytes, alice_data.len() as u64);
    let mut got = Vec::new();
    let mut buf = [0u8; 8192];
    loop {
        let n = handle.read_chunk(&mut buf).await.unwrap();
        if n == 0 {
            break;
        }
        got.extend_from_slice(&buf[..n]);
    }
    assert_eq!(got.len(), alice_data.len());
    assert_eq!(blake3::hash(&got).to_hex().to_string(), alice_hash);

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}
