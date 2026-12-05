use std::time::Duration;

use bt_core::{ConnectionPathKind, ConnectionState, CoopEngine, EngineConfig, TransportBackendKind};
use bt_protocol::{
    BridgeCommand, BridgeEvent, BridgeEventBatch, HostSaveSyncMode, MotionSnapshot, SceneId,
    ToolCrestId, WorldFlagValue,
};

fn test_config() -> EngineConfig {
    EngineConfig {
        backend: TransportBackendKind::IrohP2p,
        use_relay: false,
        enable_lan_discovery: false,
        auto_reconnect: false,
        peer_timeout_ms: 15_000,
        interpolation_delay_ms: 20,
        max_players: 4,
        ..EngineConfig::default()
    }
}

fn pump_all(engines: &mut [&mut CoopEngine], start_ms: u64, steps: u64) -> Vec<Vec<BridgeCommand>> {
    let mut collected: Vec<Vec<BridgeCommand>> = vec![Vec::new(); engines.len()];
    for s in 0..steps {
        let now = start_ms + s * 16;
        for (i, eng) in engines.iter_mut().enumerate() {
            let batch = eng.tick(now);
            collected[i].extend(batch.commands);
        }
        std::thread::sleep(Duration::from_millis(8));
    }
    collected
}

#[test]
fn four_player_scene_isolation_and_world_flag_filtering() {
    let cfg = test_config();
    let mut host = CoopEngine::new(cfg.clone()).unwrap();
    let mut p2 = CoopEngine::new(cfg.clone()).unwrap();
    let mut p3 = CoopEngine::new(cfg.clone()).unwrap();
    let mut p4 = CoopEngine::new(cfg).unwrap();

    let ticket = host
        .host_room("Arena".into(), "8888".into(), "Host".into())
        .unwrap();
    p2.join_room(&ticket, None, "P2".into()).unwrap();
    p3.join_room(&ticket, None, "P3".into()).unwrap();
    p4.join_room(&ticket, None, "P4".into()).unwrap();

    // Wait for all 4 players to connect
    for step in 0..100u64 {
        let now = step * 16;
        let _ = host.tick(now);
        let _ = p2.tick(now);
        let _ = p3.tick(now);
        let _ = p4.tick(now);
        if host.status().peer_count == 4
            && p2.status().state == ConnectionState::Connected
            && p3.status().state == ConnectionState::Connected
            && p4.status().state == ConnectionState::Connected
        {
            break;
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    assert_eq!(host.status().peer_count, 4);
    assert_eq!(p2.status().path_kind, ConnectionPathKind::Direct);

    // Host, P2, P3 enter SceneA; P4 enters SceneB
    let scene_a = "Bellhart_01".to_string();
    let scene_a_id = SceneId::from_name(&scene_a);
    let scene_b = "DeepDocks_02".to_string();

    host.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene_a.clone(),
        }],
    });
    p2.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene_a.clone(),
        }],
    });
    p3.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene_a.clone(),
        }],
    });
    p4.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene_b,
        }],
    });

    let _ = pump_all(&mut [&mut host, &mut p2, &mut p3, &mut p4], 2000, 15);

    // P2 sends motion in SceneA + one personal flag (must be filtered) + one world flag (must reach P4 too!)
    p2.push_events(BridgeEventBatch {
        events: vec![
            BridgeEvent::LocalPlayerMotion {
                scene_id: scene_a_id,
                snapshot: MotionSnapshot {
                    seq: 1,
                    timestamp_ms: 2500,
                    x: 42.0,
                    y: 7.0,
                    vx: 0.0,
                    vy: 0.0,
                    scale_x: 1.0,
                },
            },
            BridgeEvent::LocalWorldFlag(WorldFlagValue::PlayerDataInt {
                field_name: "health".into(),
                value: 3,
            }),
            BridgeEvent::LocalWorldFlag(WorldFlagValue::PlayerDataBool {
                field_name: "openedBellGate".into(),
                value: true,
            }),
        ],
    });

    let cmds = pump_all(&mut [&mut host, &mut p2, &mut p3, &mut p4], 2500, 20);

    // P3 (in SceneA) MUST receive P2's pose; P4 (in SceneB) MUST NOT receive SceneA pose
    assert!(
        cmds[2]
            .iter()
            .any(|c| matches!(c, BridgeCommand::RemotePlayerPose { pose, .. } if (pose.x - 42.0).abs() < 0.1)),
        "P3 in SceneA should receive P2's pose"
    );
    assert!(
        !cmds[3]
            .iter()
            .any(|c| matches!(c, BridgeCommand::RemotePlayerPose { .. })),
        "P4 in SceneB must NOT receive SceneA motion"
    );

    // P4 MUST receive openedBellGate, and MUST NOT receive personal `health`
    assert!(
        cmds[3].iter().any(|c| matches!(
            c,
            BridgeCommand::ApplyWorldFlag(WorldFlagValue::PlayerDataBool { field_name, value: true })
            if field_name == "openedBellGate"
        )),
        "P4 should receive room-wide world progress flag"
    );
    assert!(
        !cmds[3].iter().any(|c| matches!(
            c,
            BridgeCommand::ApplyWorldFlag(WorldFlagValue::PlayerDataInt { field_name, .. })
            if field_name == "health"
        )),
        "Personal PlayerData field `health` must be filtered out"
    );

    p4.shutdown();
    p3.shutdown();
    p2.shutdown();
    host.shutdown();
}

#[test]
fn host_save_zstd_roundtrip_over_p2p() {
    let cfg = test_config();
    let mut host = CoopEngine::new(cfg.clone()).unwrap();
    let mut guest = CoopEngine::new(cfg).unwrap();

    let ticket = host
        .host_room("SaveRoom".into(), String::new(), "Host".into())
        .unwrap();
    guest.join_room(&ticket, None, "Guest".into()).unwrap();

    let _ = pump_all(&mut [&mut host, &mut guest], 0, 25);
    assert_eq!(guest.status().state, ConnectionState::Connected);
    let guest_id = guest.status().local_player_id;

    // Guest requests full host save
    guest.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::RequestHostSave {
            mode: HostSaveSyncMode::FullHostSave,
        }],
    });

    let cmds = pump_all(&mut [&mut host, &mut guest], 1000, 15);
    assert!(
        cmds[0].iter().any(|c| matches!(
            c,
            BridgeCommand::ServeHostSaveRequest { requester_id, mode: HostSaveSyncMode::FullHostSave }
            if *requester_id == guest_id
        )),
        "host should receive ServeHostSaveRequest"
    );

    // Host replies with a 64 KiB synthetic JSON save
    let big_save = "{\"scene\":\"Bellhart_01\",\"flags\":{\"gate\":true,\"boss\":false}}"
        .repeat(1024)
        .into_bytes();
    host.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::ProvideHostSave {
            target_player_id: guest_id,
            mode: HostSaveSyncMode::FullHostSave,
            scene_name: "Bellhart_01".into(),
            x: 15.5,
            y: -2.0,
            raw_save_json: big_save.clone(),
        }],
    });

    let cmds2 = pump_all(&mut [&mut host, &mut guest], 2000, 20);
    let received_save = cmds2[1].iter().find_map(|c| match c {
        BridgeCommand::ApplyHostSave {
            mode,
            scene_name,
            x,
            y,
            raw_save_json,
        } => Some((*mode, scene_name.clone(), *x, *y, raw_save_json.clone())),
        _ => None,
    });

    let (mode, scene, x, y, payload) = received_save.expect("guest should receive ApplyHostSave");
    assert_eq!(mode, HostSaveSyncMode::FullHostSave);
    assert_eq!(scene, "Bellhart_01");
    assert_eq!(x, 15.5);
    assert_eq!(y, -2.0);
    assert_eq!(payload, big_save);

    guest.shutdown();
    host.shutdown();
}

#[test]
fn peer_heartbeat_timeout_evicts_and_hands_over_scene_owner() {
    let mut host_cfg = test_config();
    host_cfg.peer_timeout_ms = 600;
    let client_cfg = test_config();

    let mut host = CoopEngine::new(host_cfg).unwrap();
    let mut p2 = CoopEngine::new(client_cfg.clone()).unwrap();
    let mut p3 = CoopEngine::new(client_cfg).unwrap();

    let ticket = host
        .host_room("TimeoutRoom".into(), String::new(), "Host".into())
        .unwrap();
    p2.join_room(&ticket, None, "P2".into()).unwrap();
    p3.join_room(&ticket, None, "P3".into()).unwrap();

    for step in 0..30u64 {
        let now = step * 10;
        let _ = host.tick(now);
        let _ = p2.tick(now);
        let _ = p3.tick(now);
        if host.status().peer_count == 3
            && p2.status().state == ConnectionState::Connected
            && p3.status().state == ConnectionState::Connected
        {
            break;
        }
        std::thread::sleep(Duration::from_millis(8));
    }
    assert_eq!(host.status().peer_count, 3);
    let p2_id = p2.status().local_player_id;
    let p3_id = p3.status().local_player_id;

    // P2 enters DeepDocks first -> becomes SceneOwner; then P3 enters DeepDocks
    let scene = "DeepDocks_Boss".to_string();
    let scene_id = SceneId::from_name(&scene);
    p2.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene.clone(),
        }],
    });
    let _ = pump_all(&mut [&mut host, &mut p2, &mut p3], 300, 8);

    p3.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged { scene_name: scene }],
    });
    let _ = pump_all(&mut [&mut host, &mut p2, &mut p3], 450, 8);

    // Freeze P2 (stop ticking/sending) while keeping P3 alive with motion snapshots,
    // advancing host clock past the 600ms peer_timeout_ms threshold.
    let mut p3_became_owner = false;
    for step in 0..40u64 {
        let now = 600 + step * 35;
        p3.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalPlayerMotion {
                scene_id,
                snapshot: MotionSnapshot {
                    seq: (step + 1) as u32,
                    timestamp_ms: now as u32,
                    x: 1.0,
                    y: 2.0,
                    vx: 0.0,
                    vy: 0.0,
                    scale_x: 1.0,
                },
            }],
        });
        let _ = host.tick(now);
        let p3_cmds = p3.tick(now);
        if p3_cmds.commands.iter().any(|c| {
            matches!(
                c,
                BridgeCommand::SceneOwnerUpdated { scene_id: sid, owner_id, .. }
                if *sid == scene_id && *owner_id == p3_id
            )
        }) {
            p3_became_owner = true;
            break;
        }
        std::thread::sleep(Duration::from_millis(8));
    }

    assert_ne!(p2_id, p3_id);
    assert!(p3_became_owner, "P3 should inherit SceneOwner after P2 times out");
    assert_eq!(host.status().peer_count, 2);

    p3.shutdown();
    p2.shutdown();
    host.shutdown();
}

#[test]
fn repeated_host_disconnect_shutdown_lifecycle_is_clean() {
    let cfg = test_config();
    let mut engine = CoopEngine::new(cfg).unwrap();
    for i in 0..3 {
        let ticket = engine
            .host_room(format!("Room{i}"), String::new(), "Host".into())
            .unwrap();
        assert!(ticket.starts_with("BT1-"));
        assert_eq!(engine.status().state, ConnectionState::Hosting);
        let _ = engine.tick((i * 100) as u64);
        engine.disconnect("cycle test");
        assert_eq!(engine.status().state, ConnectionState::Idle);
    }
    engine.shutdown();
}

#[test]
fn steam_bridge_handshake_retries_when_initial_hello_is_dropped() {
    let steam_cfg = EngineConfig {
        backend: TransportBackendKind::SteamSockets,
        use_relay: false,
        enable_lan_discovery: false,
        auto_reconnect: false,
        peer_timeout_ms: 15_000,
        interpolation_delay_ms: 20,
        max_players: 4,
        ..EngineConfig::default()
    };

    let host_steam_id = 76561198000000001u64;
    let guest_steam_id = 76561198000000002u64;

    let mut host = CoopEngine::new(steam_cfg.clone()).unwrap();
    let mut guest = CoopEngine::new(steam_cfg).unwrap();

    host.host_room("SteamRoom".into(), "1234".into(), "HostHornet".into())
        .unwrap();
    guest
        .join_room(
            &format!("STEAM:{host_steam_id}"),
            Some("1234".into()),
            "GuestHornet".into(),
        )
        .unwrap();

    // Simulate Valve SDR relay circuit still warming up: drop the initial Hello packet!
    let dropped = guest.steam_poll_outbound();
    assert_eq!(dropped.frames.len(), 1, "initial Hello should be queued");
    let _ = guest.tick(100);
    assert_eq!(guest.status().state, ConnectionState::Connecting);

    // Advance guest past HELLO_RETRY_INTERVAL_MS (1000ms) -> guest automatically re-sends Hello!
    let _ = guest.tick(1_150);
    let retry_batch = guest.steam_poll_outbound();
    assert_eq!(
        retry_batch.frames.len(),
        1,
        "guest should re-send Hello after 1000ms"
    );

    // Deliver retried Hello to host, and also deliver a duplicate Hello to verify host idempotency
    host.steam_on_peer_connected(guest_steam_id);
    for frame in &retry_batch.frames {
        host.steam_on_packet(guest_steam_id, frame.reliable, &frame.payload)
            .unwrap();
        host.steam_on_packet(guest_steam_id, frame.reliable, &frame.payload)
            .unwrap();
    }

    let host_cmds = host.tick(1_200);
    let peer_joined_count = host_cmds
        .commands
        .iter()
        .filter(|c| matches!(c, BridgeCommand::PeerJoined(_)))
        .count();
    assert_eq!(
        peer_joined_count, 1,
        "duplicate Hello must not register duplicate peers"
    );
    assert_eq!(host.status().peer_count, 2);

    // Deliver Welcome responses back to guest and ensure Connected fires exactly once
    let host_out = host.steam_poll_outbound();
    assert!(!host_out.frames.is_empty());
    guest.steam_on_peer_connected(host_steam_id);
    for frame in &host_out.frames {
        guest
            .steam_on_packet(host_steam_id, frame.reliable, &frame.payload)
            .unwrap();
    }

    let guest_cmds = guest.tick(1_250);
    let connected_count = guest_cmds
        .commands
        .iter()
        .filter(|c| matches!(c, BridgeCommand::Connected { .. }))
        .count();
    assert_eq!(
        connected_count, 1,
        "duplicate Welcome must emit Connected only once"
    );
    assert_eq!(guest.status().state, ConnectionState::Connected);

    guest.shutdown();
    host.shutdown();
}

/// Protocol v2: small unreliable packets queued in the same frame travel as one `Batch` datagram,
/// and `PlayerAnim` (now unreliable + repeated for ~250 ms) is applied exactly once per clip.
#[test]
fn coalesced_datagrams_and_repeated_anim_arrive_once() {
    let cfg = test_config();
    let mut host = CoopEngine::new(cfg.clone()).unwrap();
    let mut p2 = CoopEngine::new(cfg.clone()).unwrap();
    let mut p3 = CoopEngine::new(cfg.clone()).unwrap();
    let ticket = host.host_room("Batch".into(), String::new(), "Host".into()).unwrap();
    p2.join_room(&ticket, None, "P2".into()).unwrap();
    p3.join_room(&ticket, None, "P3".into()).unwrap();
    let _ = pump_all(&mut [&mut host, &mut p2, &mut p3], 0, 40);
    assert_eq!(host.status().peer_count, 3, "host + 2 guests");

    let scene = "Bellhart_01".to_string();
    let scene_id = SceneId::from_name(&scene);
    for e in [&mut p2, &mut p3] {
        e.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged { scene_name: scene.clone() }],
        });
    }
    let _ = pump_all(&mut [&mut host, &mut p2, &mut p3], 600, 20);

    // One frame of P2: three motion snapshots + an anim change (4 small unreliable packets).
    let motion = |seq: u32, x: f32| BridgeEvent::LocalPlayerMotion {
        scene_id,
        snapshot: MotionSnapshot {
            seq,
            timestamp_ms: 1000 + seq * 33,
            x,
            y: 0.0,
            vx: 0.0,
            vy: 0.0,
            scale_x: 1.0,
        },
    };
    p2.push_events(BridgeEventBatch {
        events: vec![
            motion(1, 10.0),
            motion(2, 20.0),
            motion(3, 30.0),
            BridgeEvent::LocalPlayerAnim {
                scene_id,
                clip_name: "Run".into(),
                crest: ToolCrestId::HunterV3,
                start_frame: 0,
                fps: 24.0,
            },
        ],
    });

    // Pump long enough for every anim repeat (250 ms window) to land and be de-duplicated.
    let mut anim_cmds = 0usize;
    let mut last_pose_x = f32::NAN;
    let mut ticks = 0usize;
    let mut host_coalesced = 0u64;
    let mut now_ms = 3000u64;
    for _ in 0..80 {
        now_ms += 16;
        let cmds = pump_all(&mut [&mut host, &mut p2, &mut p3], now_ms, 1);
        ticks += 1;
        for c in &cmds[2] {
            match c {
                BridgeCommand::RemotePlayerAnim { clip_name, .. } => {
                    assert_eq!(clip_name, "Run");
                    anim_cmds += 1;
                }
                BridgeCommand::RemotePlayerPose { pose, .. } => last_pose_x = pose.x,
                _ => {}
            }
        }
        host_coalesced = host_coalesced.max(host.status().link.coalesced_packets);
        std::thread::sleep(Duration::from_millis(8));
    }
    assert!(ticks >= 80);
    assert!(
        (last_pose_x - 30.0).abs() < 2.0,
        "P3 should interpolate towards the latest snapshot (x=30), got {last_pose_x}"
    );
    assert_eq!(anim_cmds, 1, "repeated anim packets must be de-duplicated by seq");
    assert!(
        host_coalesced >= 4,
        "host should have coalesced P2's frame into batch datagrams, got {host_coalesced}"
    );
    // The player stream must not have spent time extrapolating while data was live and stable.
    let link = p3.status().link;
    assert!(link.delay_ms >= cfg.interpolation_delay_ms, "delay floor respected: {:?}", link);

    p3.shutdown();
    p2.shutdown();
    host.shutdown();
}
