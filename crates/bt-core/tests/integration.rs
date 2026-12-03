use std::time::Duration;

use bt_core::{ConnectionPathKind, ConnectionState, CoopEngine, EngineConfig, TransportBackendKind};
use bt_protocol::{
    BridgeCommand, BridgeEvent, BridgeEventBatch, HostSaveSyncMode, MotionSnapshot, SceneId,
    WorldFlagValue,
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
