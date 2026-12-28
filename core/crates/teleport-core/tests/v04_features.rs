use std::sync::{Arc, Mutex};
use std::time::Duration;

use base64::{engine::general_purpose::STANDARD as BASE64, Engine as _};
use image::{Rgb, RgbImage};
use teleport_core::transfer::hash_file_blake3;
use teleport_core::TeleportEngine;
use teleport_protocol::{
    AppSettings, CoreCommand, CoreEvent, EngineConfig, FolderMapping, PairResult, PeerPermission,
    ThumbnailPayload,
};

async fn make_paired_engines(
    events_a: Arc<Mutex<Vec<CoreEvent>>>,
    events_b: Arc<Mutex<Vec<CoreEvent>>>,
) -> (
    tempfile::TempDir,
    tempfile::TempDir,
    tempfile::TempDir,
    tempfile::TempDir,
    Arc<TeleportEngine>,
    Arc<TeleportEngine>,
    String,
    String,
) {
    let dir_a = tempfile::tempdir().unwrap();
    let share_a = tempfile::tempdir().unwrap();
    let dir_b = tempfile::tempdir().unwrap();
    let share_b = tempfile::tempdir().unwrap();

    let cb_a = events_a.clone();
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
        Arc::new(move |ev| cb_a.lock().unwrap().push(ev)),
    )
    .await
    .unwrap();

    let cb_b = events_b.clone();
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
        Arc::new(move |ev| cb_b.lock().unwrap().push(ev)),
    )
    .await
    .unwrap();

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
    let pair: PairResult = serde_json::from_value(pair_val).unwrap();
    assert!(pair.accepted);

    let alice_id = engine_a.endpoint_id().to_string();
    let bob_id = engine_b.endpoint_id().to_string();

    // Also set Bob's mapping for Alice to SharedRoot so both browse root cleanly
    engine_b
        .execute_command(CoreCommand::UpdatePeer {
            endpoint_id: alice_id.clone(),
            permission: PeerPermission::FullPortal,
            folder_mapping: FolderMapping::SharedRoot,
            display_name: Some("Alice".into()),
        })
        .await
        .unwrap();

    (dir_a, share_a, dir_b, share_b, engine_a, engine_b, alice_id, bob_id)
}

#[tokio::test]
async fn remote_thumbnail_and_text_beam_e2e() {
    let events_a = Arc::new(Mutex::new(Vec::new()));
    let events_b = Arc::new(Mutex::new(Vec::new()));
    let (_da, share_a, _db, _sb, engine_a, engine_b, alice_id, bob_id) =
        make_paired_engines(events_a.clone(), events_b.clone()).await;

    // Create a real PNG image in Alice's share folder
    let img_path = share_a.path().join("sample.png");
    let mut img = RgbImage::new(320, 200);
    for (x, y, px) in img.enumerate_pixels_mut() {
        *px = Rgb([(x % 256) as u8, (y % 256) as u8, 128]);
    }
    img.save(&img_path).unwrap();

    // Bob requests a server-side thumbnail from Alice
    let thumb_val = engine_b
        .execute_command(CoreCommand::GetRemoteThumbnail {
            endpoint_id: alice_id.clone(),
            rel_path: "sample.png".into(),
            max_px: 160,
        })
        .await
        .unwrap();
    let thumb: ThumbnailPayload = serde_json::from_value(thumb_val).unwrap();
    assert_eq!(thumb.mime, "image/jpeg");
    assert!(thumb.width > 0 && thumb.width <= 160);
    assert!(thumb.height > 0 && thumb.height <= 160);
    let jpeg = BASE64.decode(&thumb.data_b64).unwrap();
    assert!(jpeg.len() > 2 && jpeg[0] == 0xFF && jpeg[1] == 0xD8, "expected JPEG header");

    // Alice beams text directly to Bob
    engine_a
        .execute_command(CoreCommand::BeamText {
            endpoint_id: bob_id,
            text: "https://github.com/Cosmo697/teleport".into(),
        })
        .await
        .unwrap();

    let mut received = false;
    for _ in 0..30 {
        if events_b.lock().unwrap().iter().any(|ev| {
            matches!(ev, CoreEvent::TextBeamed { text, .. } if text == "https://github.com/Cosmo697/teleport")
        }) {
            received = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(received, "Bob should receive TextBeamed event from Alice");

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}

#[tokio::test]
async fn compressed_push_and_pull_round_trip() {
    let events_a = Arc::new(Mutex::new(Vec::new()));
    let events_b = Arc::new(Mutex::new(Vec::new()));
    let (_da, share_a, _db, share_b, engine_a, engine_b, alice_id, bob_id) =
        make_paired_engines(events_a, events_b).await;

    let src_dir = tempfile::tempdir().unwrap();
    let src_file = src_dir.path().join("payload.json");
    let big_json = format!(
        "{{\"items\":[{}]}}",
        (0..20_000)
            .map(|i| format!("{{\"id\":{i},\"name\":\"teleport-item-{i}\"}}"))
            .collect::<Vec<_>>()
            .join(",")
    );
    std::fs::write(&src_file, big_json.as_bytes()).unwrap();
    let expected_hash = hash_file_blake3(src_file.clone()).await.unwrap();

    // Compressed Push (Alice -> Bob)
    engine_a
        .execute_command(CoreCommand::PushFile {
            endpoint_id: bob_id,
            local_path: src_file.to_string_lossy().into(),
            remote_rel_path: "payload.json".into(),
            transfer_id: None,
        })
        .await
        .unwrap();

    let on_bob = share_b.path().join("payload.json");
    assert_eq!(hash_file_blake3(on_bob).await.unwrap(), expected_hash);

    // Compressed Pull (Alice pulls back from Bob)
    let pulled_dest = share_a.path().join("pulled_payload.json");
    engine_a
        .execute_command(CoreCommand::PullFile {
            endpoint_id: engine_b.endpoint_id().to_string(),
            remote_rel_path: "payload.json".into(),
            local_dest_path: pulled_dest.to_string_lossy().into(),
            transfer_id: None,
        })
        .await
        .unwrap();
    assert_eq!(hash_file_blake3(pulled_dest).await.unwrap(), expected_hash);

    // Also test pull from Bob's side just to keep alice_id used
    assert!(!alice_id.is_empty());

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}

#[tokio::test]
async fn incoming_transfer_confirmation_accept_and_decline() {
    let events_a = Arc::new(Mutex::new(Vec::new()));
    let events_b = Arc::new(Mutex::new(Vec::new()));
    let (_da, _sa, _db, share_b, engine_a, engine_b, _alice_id, bob_id) =
        make_paired_engines(events_a, events_b.clone()).await;

    // Enable require_incoming_confirm on Bob
    let mut settings: AppSettings =
        serde_json::from_value(engine_b.execute_command(CoreCommand::GetSettings).await.unwrap())
            .unwrap();
    settings.require_incoming_confirm = true;
    engine_b
        .execute_command(CoreCommand::UpdateSettings { settings })
        .await
        .unwrap();

    let src_dir = tempfile::tempdir().unwrap();
    let src_file = src_dir.path().join("confirm.txt");
    std::fs::write(&src_file, b"hello confirm").unwrap();

    // 1. Decline flow
    let eng_a_c = engine_a.clone();
    let bob_id_c = bob_id.clone();
    let src_c = src_file.clone();
    let push_decline = tokio::spawn(async move {
        eng_a_c
            .execute_command(CoreCommand::PushFile {
                endpoint_id: bob_id_c,
                local_path: src_c.to_string_lossy().into(),
                remote_rel_path: "declined.txt".into(),
                transfer_id: Some("tx-decline-1".into()),
            })
            .await
    });

    let mut saw_prompt = false;
    for _ in 0..30 {
        if events_b.lock().unwrap().iter().any(|ev| {
            matches!(ev, CoreEvent::IncomingTransferPrompt { transfer_id, .. } if transfer_id == "tx-decline-1")
        }) {
            saw_prompt = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(saw_prompt, "Bob should receive IncomingTransferPrompt for decline test");

    engine_b
        .execute_command(CoreCommand::RespondIncomingTransfer {
            transfer_id: "tx-decline-1".into(),
            accept: false,
        })
        .await
        .unwrap();
    assert!(push_decline.await.unwrap().is_err());
    assert!(!share_b.path().join("declined.txt").exists());

    // 2. Accept flow
    let eng_a_c2 = engine_a.clone();
    let bob_id_c2 = bob_id.clone();
    let src_c2 = src_file.clone();
    let push_accept = tokio::spawn(async move {
        eng_a_c2
            .execute_command(CoreCommand::PushFile {
                endpoint_id: bob_id_c2,
                local_path: src_c2.to_string_lossy().into(),
                remote_rel_path: "accepted.txt".into(),
                transfer_id: Some("tx-accept-1".into()),
            })
            .await
    });

    let mut saw_accept_prompt = false;
    for _ in 0..30 {
        if events_b.lock().unwrap().iter().any(|ev| {
            matches!(ev, CoreEvent::IncomingTransferPrompt { transfer_id, .. } if transfer_id == "tx-accept-1")
        }) {
            saw_accept_prompt = true;
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(saw_accept_prompt, "Bob should receive IncomingTransferPrompt for accept test");

    engine_b
        .execute_command(CoreCommand::RespondIncomingTransfer {
            transfer_id: "tx-accept-1".into(),
            accept: true,
        })
        .await
        .unwrap();
    assert!(push_accept.await.unwrap().is_ok());
    assert_eq!(std::fs::read(share_b.path().join("accepted.txt")).unwrap(), b"hello confirm");

    engine_a.shutdown().await;
    engine_b.shutdown().await;
}
