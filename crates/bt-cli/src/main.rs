use std::path::PathBuf;
use std::time::{Duration, Instant};

use bt_core::{ConnectionPathKind, ConnectionState, CoopEngine, EngineConfig, TransportBackendKind};
use bt_protocol::{
    encode_raw, BridgeCommand, BridgeCommandBatch, BridgeEvent, BridgeEventBatch, EnemyDamageInfo,
    HostSaveSyncMode, InterpolatedPose, MotionSnapshot, NetEntityId, PeerSummary, PlayerId,
    SceneId, ToolCrestId, VfxInstanceId, WorldFlagValue,
};

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.is_empty() {
        print_usage();
        return;
    }

    match args[0].as_str() {
        "host" => run_host(&args[1..]),
        "join" => run_join(&args[1..]),
        "scan" => run_scan(&args[1..]),
        "bench" => run_bench(&args[1..]),
        "golden" => run_golden(&args[1..]),
        _ => print_usage(),
    }
}

fn print_usage() {
    eprintln!(
        "Better-Together P2P CLI (no game files required)\n\
         \n\
         Usage:\n\
           bt-cli host   [--direct] [--port 27102] [--name Room] [--pin 1234] [--player Host] [--scene Name] [--x 0] [--y 0] [--save path.json] [--no-relay]\n\
           bt-cli join   <BT1-TICKET|IP[:PORT]> [--pin 1234] [--player Guest] [--hz 30] [--no-relay] [--follow] [--offset 2.2] [--scene Name]\n\
           bt-cli scan   [--secs 5]\n\
           bt-cli bench  [--peers 3] [--secs 2] [--hz 60]\n\
           bt-cli golden <output_dir>"
    );
}

fn flag_value(args: &[String], flag: &str) -> Option<String> {
    args.windows(2)
        .find(|w| w[0] == flag)
        .map(|w| w[1].clone())
}

fn has_flag(args: &[String], flag: &str) -> bool {
    args.iter().any(|a| a == flag)
}

fn path_label(kind: ConnectionPathKind) -> &'static str {
    match kind {
        ConnectionPathKind::Unknown => "Unknown",
        ConnectionPathKind::Direct => "Direct(P2P)",
        ConnectionPathKind::Relay => "Relay",
        ConnectionPathKind::Mixed => "Mixed(Direct+Relay)",
    }
}

fn run_host(args: &[String]) {
    let direct = has_flag(args, "--direct");
    let direct_port: u16 = flag_value(args, "--port")
        .and_then(|s| s.parse().ok())
        .unwrap_or(0);
    let room_name = flag_value(args, "--name").unwrap_or_else(|| "Pharloom".into());
    let pin = flag_value(args, "--pin").unwrap_or_default();
    let player = flag_value(args, "--player").unwrap_or_else(|| "HostHornet".into());
    let host_scene = flag_value(args, "--scene").unwrap_or_else(|| "Tut_01".into());
    let host_x: f32 = flag_value(args, "--x").and_then(|s| s.parse().ok()).unwrap_or(0.0);
    let host_y: f32 = flag_value(args, "--y").and_then(|s| s.parse().ok()).unwrap_or(0.0);
    let save_bytes: Option<Vec<u8>> = flag_value(args, "--save").map(|p| {
        std::fs::read(&p).unwrap_or_else(|e| {
            eprintln!("Failed to read --save '{p}': {e}");
            std::process::exit(1);
        })
    });
    let use_relay = !has_flag(args, "--no-relay");

    let cfg = EngineConfig {
        backend: if direct {
            TransportBackendKind::DirectLan
        } else {
            TransportBackendKind::IrohP2p
        },
        use_relay: !direct && use_relay,
        enable_lan_discovery: true,
        auto_reconnect: false,
        direct_lan_port: direct_port,
        ..EngineConfig::default()
    };

    let mut engine = CoopEngine::new(cfg).expect("failed to create CoopEngine");
    let ticket = engine
        .host_room(room_name.clone(), pin.clone(), player)
        .expect("failed to host room");

    println!(
        "=== Hosting Better-Together {} Room ===",
        if direct { "Direct LAN TCP" } else { "P2P" }
    );
    println!("Room   : {room_name}");
    if direct {
        println!("Addr   : {ticket} (connect locally via 127.0.0.1:{})", ticket.rsplit_once(':').map(|(_, p)| p).unwrap_or("27102"));
    } else {
        println!("Relay  : {}", if use_relay { "enabled (internet P2P + Relay)" } else { "disabled (LAN/loopback only)" });
        println!("Ticket : {ticket}");
    }
    println!(
        "Scene  : {host_scene} ({host_x:.2}, {host_y:.2}) | Save payload: {}",
        save_bytes
            .as_ref()
            .map(|b| format!("{} bytes", b.len()))
            .unwrap_or_else(|| "none (will reply with PeerNotice)".into())
    );
    println!("Press Ctrl+C to stop.\n");

    engine.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: host_scene.clone(),
        }],
    });

    let start = Instant::now();
    let mut last_report = Instant::now();
    let mut pose_count: u64 = 0;

    loop {
        let now_ms = start.elapsed().as_millis() as u64;
        let batch = engine.tick(now_ms);
        for cmd in batch.commands {
            match cmd {
                BridgeCommand::PeerJoined(p) => {
                    println!("[+{:.1}s] Peer joined: {} (#{})", now_ms as f64 / 1000.0, p.name, p.player_id.0);
                }
                BridgeCommand::PeerLeft { player_id, .. } => {
                    println!("[+{:.1}s] Peer left: #{}", now_ms as f64 / 1000.0, player_id.0);
                }
                BridgeCommand::PeerSceneChanged { player_id, scene_name, .. } => {
                    println!("[+{:.1}s] Peer #{} entered scene '{scene_name}'", now_ms as f64 / 1000.0, player_id.0);
                }
                BridgeCommand::ServeHostSaveRequest { requester_id, mode } => {
                    if let Some(ref bytes) = save_bytes {
                        println!(
                            "[+{:.1}s] Serving HostSave ({}B, mode={mode:?}, scene='{host_scene}') to #{}",
                            now_ms as f64 / 1000.0,
                            bytes.len(),
                            requester_id.0
                        );
                        engine.push_events(BridgeEventBatch {
                            events: vec![BridgeEvent::ProvideHostSave {
                                target_player_id: requester_id,
                                mode,
                                scene_name: host_scene.clone(),
                                x: host_x,
                                y: host_y,
                                raw_save_json: bytes.clone(),
                            }],
                        });
                    } else {
                        println!(
                            "[+{:.1}s] No --save provided; sending PeerNotice to #{}",
                            now_ms as f64 / 1000.0,
                            requester_id.0
                        );
                        engine.push_events(BridgeEventBatch {
                            events: vec![BridgeEvent::SendPeerNotice {
                                target_player_id: requester_id,
                                message: "房主尚未进入游戏存档（bt-cli 未传入 --save）".into(),
                            }],
                        });
                    }
                }
                BridgeCommand::ServeTeleportRequest { requester_id } => {
                    println!(
                        "[+{:.1}s] Serving Teleport '{host_scene}' ({host_x:.2}, {host_y:.2}) to #{}",
                        now_ms as f64 / 1000.0,
                        requester_id.0
                    );
                    engine.push_events(BridgeEventBatch {
                        events: vec![BridgeEvent::ProvideTeleport {
                            target_player_id: requester_id,
                            scene_name: host_scene.clone(),
                            x: host_x,
                            y: host_y,
                        }],
                    });
                }
                BridgeCommand::RemotePlayerPose { .. } => {
                    pose_count += 1;
                }
                BridgeCommand::ErrorNotice { message } => {
                    eprintln!("[ERROR] {message}");
                }
                _ => {}
            }
        }

        if last_report.elapsed() >= Duration::from_secs(2) {
            let st = engine.status();
            println!(
                "[HOST] peers={} path={} poses_sampled={}",
                st.peer_count,
                path_label(st.path_kind),
                pose_count
            );
            last_report = Instant::now();
        }
        std::thread::sleep(Duration::from_millis(16));
    }
}

fn run_join(args: &[String]) {
    let Some(ticket) = args.first().cloned() else {
        eprintln!("Missing <BT1-TICKET>");
        print_usage();
        std::process::exit(1);
    };
    let pin = flag_value(args, "--pin");
    let player = flag_value(args, "--player").unwrap_or_else(|| "GuestHornet".into());
    let hz: u64 = flag_value(args, "--hz")
        .and_then(|s| s.parse().ok())
        .unwrap_or(30)
        .clamp(1, 120);
    let use_relay = !has_flag(args, "--no-relay");
    let follow = has_flag(args, "--follow");
    let follow_offset_x: f32 = flag_value(args, "--offset")
        .and_then(|s| s.parse().ok())
        .unwrap_or(2.2);
    let initial_scene = flag_value(args, "--scene").unwrap_or_else(|| "BenchScene_01".into());

    let cfg = EngineConfig {
        backend: TransportBackendKind::IrohP2p,
        use_relay,
        enable_lan_discovery: false,
        auto_reconnect: true,
        ..EngineConfig::default()
    };

    let mut engine = CoopEngine::new(cfg).expect("failed to create CoopEngine");
    engine
        .join_room(&ticket, pin, player)
        .expect("failed to initiate join");
    if follow {
        println!("Connecting to P2P room (FOLLOW mode: mirroring host scene, pose & anim at {hz} Hz). Press Ctrl+C to stop.");
    } else {
        println!("Connecting to P2P room... streaming synthetic motion in '{initial_scene}' at {hz} Hz. Press Ctrl+C to stop.");
    }

    let mut scene_name = initial_scene;
    let mut scene_id = SceneId::from_name(&scene_name);
    let mut host_id: Option<PlayerId> = None;
    let mut host_pose: Option<InterpolatedPose> = None;
    let start = Instant::now();
    let send_interval = Duration::from_millis(1000 / hz);
    let mut last_send = Instant::now();
    let mut last_report = Instant::now();
    let mut seq: u32 = 0;
    let mut sent_scene = false;

    loop {
        let now_ms = start.elapsed().as_millis() as u64;
        let batch = engine.tick(now_ms);
        for cmd in batch.commands {
            match cmd {
                BridgeCommand::Connected {
                    local_player_id,
                    host_player_id,
                    peers,
                    ..
                } => {
                    host_id = Some(host_player_id);
                    println!(
                        "[CONNECTED] assigned_id=#{} host=#{} peers={}",
                        local_player_id.0,
                        host_player_id.0,
                        peers.len()
                    );
                    if follow {
                        if let Some(host_peer) = peers.iter().find(|p| p.player_id == host_player_id) {
                            if !host_peer.scene_name.is_empty() {
                                scene_name = host_peer.scene_name.clone();
                                scene_id = host_peer.scene_id;
                                println!("[FOLLOW] Host is in scene '{scene_name}', joining same scene...");
                                engine.push_events(BridgeEventBatch {
                                    events: vec![BridgeEvent::LocalSceneChanged {
                                        scene_name: scene_name.clone(),
                                    }],
                                });
                                sent_scene = true;
                            } else {
                                println!("[FOLLOW] Waiting for host to enter a game scene...");
                            }
                        }
                    } else if !sent_scene {
                        engine.push_events(BridgeEventBatch {
                            events: vec![BridgeEvent::LocalSceneChanged {
                                scene_name: scene_name.clone(),
                            }],
                        });
                        sent_scene = true;
                    }
                }
                BridgeCommand::PeerSceneChanged {
                    player_id,
                    scene_name: peer_scene,
                    scene_id: peer_scene_id,
                } => {
                    println!("[SCENE] Peer #{} entered '{peer_scene}'", player_id.0);
                    if follow && Some(player_id) == host_id && !peer_scene.is_empty() {
                        scene_name = peer_scene.clone();
                        scene_id = peer_scene_id;
                        host_pose = None;
                        engine.push_events(BridgeEventBatch {
                            events: vec![BridgeEvent::LocalSceneChanged {
                                scene_name: scene_name.clone(),
                            }],
                        });
                        sent_scene = true;
                        println!("[FOLLOW] Switched to host scene '{scene_name}'");
                    }
                }
                BridgeCommand::RemotePlayerPose {
                    player_id,
                    scene_id: pose_scene_id,
                    pose,
                } => {
                    if follow && Some(player_id) == host_id && pose_scene_id == scene_id {
                        host_pose = Some(pose);
                    }
                }
                BridgeCommand::RemotePlayerAnim {
                    player_id,
                    scene_id: anim_scene_id,
                    clip_name,
                    crest,
                    start_frame,
                    fps,
                } => {
                    if follow && Some(player_id) == host_id && anim_scene_id == scene_id {
                        engine.push_events(BridgeEventBatch {
                            events: vec![BridgeEvent::LocalPlayerAnim {
                                scene_id,
                                clip_name,
                                crest,
                                start_frame,
                                fps,
                            }],
                        });
                    }
                }
                BridgeCommand::RemotePlayerSparHit {
                    attacker_id,
                    target_player_id,
                    hit_x,
                    hit_y,
                    direction,
                    attack_type,
                    ..
                } => {
                    println!(
                        "[SPAR] attacker=#{} -> target=#{} at ({hit_x:.2}, {hit_y:.2}) dir={direction:.0} type={attack_type}",
                        attacker_id.0, target_player_id.0
                    );
                }
                BridgeCommand::Disconnected { reason } => {
                    println!("[DISCONNECTED] {reason}");
                    sent_scene = false;
                    host_pose = None;
                }
                BridgeCommand::ErrorNotice { message } => {
                    eprintln!("[ERROR] {message}");
                }
                _ => {}
            }
        }

        if engine.status().state == ConnectionState::Connected && last_send.elapsed() >= send_interval {
            if follow {
                if let Some(hp) = host_pose {
                    seq = seq.wrapping_add(1);
                    engine.push_events(BridgeEventBatch {
                        events: vec![BridgeEvent::LocalPlayerMotion {
                            scene_id,
                            snapshot: MotionSnapshot {
                                seq,
                                timestamp_ms: now_ms as u32,
                                x: hp.x + follow_offset_x,
                                y: hp.y,
                                vx: 0.0,
                                vy: 0.0,
                                scale_x: hp.scale_x,
                            },
                        }],
                    });
                    last_send = Instant::now();
                }
            } else {
                seq = seq.wrapping_add(1);
                let t = start.elapsed().as_secs_f32();
                engine.push_events(BridgeEventBatch {
                    events: vec![BridgeEvent::LocalPlayerMotion {
                        scene_id,
                        snapshot: MotionSnapshot {
                            seq,
                            timestamp_ms: now_ms as u32,
                            x: t.cos() * 5.0,
                            y: t.sin() * 5.0,
                            vx: -t.sin() * 5.0,
                            vy: t.cos() * 5.0,
                            scale_x: if t.cos() >= 0.0 { 1.0 } else { -1.0 },
                        },
                    }],
                });
                last_send = Instant::now();
            }
        }

        if last_report.elapsed() >= Duration::from_secs(2) {
            let st = engine.status();
            if follow {
                if let Some(hp) = host_pose {
                    println!(
                        "[CLIENT] state={:?} id=#{} peers={} scene='{}' pos=({:.2},{:.2}) path={} rtt={}ms sent_motion={}",
                        st.state,
                        st.local_player_id.0,
                        st.peer_count,
                        scene_name,
                        hp.x + follow_offset_x,
                        hp.y,
                        path_label(st.path_kind),
                        st.rtt_ms,
                        seq
                    );
                } else {
                    println!(
                        "[CLIENT] state={:?} id=#{} peers={} scene='{}' (waiting for host pose) path={} rtt={}ms",
                        st.state,
                        st.local_player_id.0,
                        st.peer_count,
                        scene_name,
                        path_label(st.path_kind),
                        st.rtt_ms,
                    );
                }
            } else {
                println!(
                    "[CLIENT] state={:?} id=#{} peers={} path={} rtt={}ms sent_motion={}",
                    st.state,
                    st.local_player_id.0,
                    st.peer_count,
                    path_label(st.path_kind),
                    st.rtt_ms,
                    seq
                );
            }
            last_report = Instant::now();
        }
        std::thread::sleep(Duration::from_millis(8));
    }
}

fn run_scan(args: &[String]) {
    let secs: u64 = flag_value(args, "--secs")
        .and_then(|s| s.parse().ok())
        .unwrap_or(5);

    let cfg = EngineConfig {
        backend: TransportBackendKind::IrohP2p,
        use_relay: false,
        enable_lan_discovery: true,
        ..EngineConfig::default()
    };
    let mut engine = CoopEngine::new(cfg).expect("failed to create CoopEngine");
    println!("Scanning LAN UDP :{} for {secs}s...", bt_protocol::LAN_DISCOVERY_PORT);

    let start = Instant::now();
    let mut found = 0usize;
    while start.elapsed() < Duration::from_secs(secs) {
        let now_ms = start.elapsed().as_millis() as u64;
        let batch = engine.tick(now_ms);
        for cmd in batch.commands {
            if let BridgeCommand::LanRoomsUpdated { rooms } = cmd {
                found = rooms.len();
                for r in rooms {
                    println!(
                        "  - '{}' host={} ({}/{}) pin={} ticket={}",
                        r.room_name, r.host_name, r.player_count, r.max_players, r.has_pin, r.ticket
                    );
                }
            }
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    if found == 0 {
        println!("No LAN rooms discovered.");
    }
    engine.shutdown();
}

fn run_bench(args: &[String]) {
    let num_peers: usize = flag_value(args, "--peers")
        .and_then(|s| s.parse().ok())
        .unwrap_or(3)
        .clamp(1, 7);
    let secs: u64 = flag_value(args, "--secs")
        .and_then(|s| s.parse().ok())
        .unwrap_or(2)
        .clamp(1, 30);
    let hz: u64 = flag_value(args, "--hz")
        .and_then(|s| s.parse().ok())
        .unwrap_or(60)
        .clamp(10, 120);

    let cfg = EngineConfig {
        backend: TransportBackendKind::IrohP2p,
        use_relay: false,
        enable_lan_discovery: false,
        auto_reconnect: false,
        interpolation_delay_ms: 30,
        max_players: (num_peers + 1) as u8,
        ..EngineConfig::default()
    };

    let mut host = CoopEngine::new(cfg.clone()).unwrap();
    let ticket = host
        .host_room("Bench".into(), String::new(), "Host".into())
        .unwrap();

    let mut clients: Vec<CoopEngine> = (0..num_peers)
        .map(|i| {
            let mut c = CoopEngine::new(cfg.clone()).unwrap();
            c.join_room(&ticket, None, format!("Peer{}", i + 2))
                .unwrap();
            c
        })
        .collect();

    let scene = "BenchArena_01".to_string();
    let scene_id = SceneId::from_name(&scene);
    host.push_events(BridgeEventBatch {
        events: vec![BridgeEvent::LocalSceneChanged {
            scene_name: scene.clone(),
        }],
    });

    // Wait for all peers to connect
    let start = Instant::now();
    loop {
        let now_ms = start.elapsed().as_millis() as u64;
        let _ = host.tick(now_ms);
        let mut all_ready = true;
        for c in &mut clients {
            let _ = c.tick(now_ms);
            if c.status().state != ConnectionState::Connected {
                all_ready = false;
            }
        }
        if all_ready && usize::from(host.status().peer_count) == num_peers + 1 {
            break;
        }
        assert!(start.elapsed() < Duration::from_secs(10), "bench peers failed to connect");
        std::thread::sleep(Duration::from_millis(5));
    }

    for c in &mut clients {
        c.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalSceneChanged {
                scene_name: scene.clone(),
            }],
        });
    }

    let bench_start = Instant::now();
    let step_dur = Duration::from_micros(1_000_000 / hz);
    let mut seq = 0u32;
    let mut host_poses = 0u64;
    let mut client_poses = 0u64;

    while bench_start.elapsed() < Duration::from_secs(secs) {
        seq += 1;
        let now_ms = start.elapsed().as_millis() as u64;
        let t = bench_start.elapsed().as_secs_f32();

        host.push_events(BridgeEventBatch {
            events: vec![BridgeEvent::LocalPlayerMotion {
                scene_id,
                snapshot: MotionSnapshot {
                    seq,
                    timestamp_ms: now_ms as u32,
                    x: t,
                    y: 0.0,
                    vx: 1.0,
                    vy: 0.0,
                    scale_x: 1.0,
                },
            }],
        });
        for (i, c) in clients.iter_mut().enumerate() {
            c.push_events(BridgeEventBatch {
                events: vec![BridgeEvent::LocalPlayerMotion {
                    scene_id,
                    snapshot: MotionSnapshot {
                        seq,
                        timestamp_ms: now_ms as u32,
                        x: t + i as f32,
                        y: i as f32,
                        vx: 1.0,
                        vy: 0.0,
                        scale_x: -1.0,
                    },
                }],
            });
        }

        let hc = host.tick(now_ms);
        host_poses += hc
            .commands
            .iter()
            .filter(|c| matches!(c, BridgeCommand::RemotePlayerPose { .. }))
            .count() as u64;

        for c in &mut clients {
            let cc = c.tick(now_ms);
            client_poses += cc
                .commands
                .iter()
                .filter(|c| matches!(c, BridgeCommand::RemotePlayerPose { .. }))
                .count() as u64;
        }

        std::thread::sleep(step_dur);
    }

    let host_st = host.status();
    let c0_st = clients[0].status();
    println!(
        "=== P2P Loopback Benchmark ({} total players, {}Hz for {}s) ===",
        num_peers + 1,
        hz,
        secs
    );
    println!("Host path   : {}", path_label(host_st.path_kind));
    println!("Client0 path: {} | rtt={}ms", path_label(c0_st.path_kind), c0_st.rtt_ms);
    println!("Frames sent : {seq} per node");
    println!("Poses out   : host={host_poses}, clients_total={client_poses}");

    for c in clients {
        c.shutdown();
    }
    host.shutdown();
}

fn run_golden(args: &[String]) {
    let out_dir = PathBuf::from(
        args.first()
            .cloned()
            .unwrap_or_else(|| "tests/golden".into()),
    );
    std::fs::create_dir_all(&out_dir).expect("failed to create golden dir");

    let events = BridgeEventBatch {
        events: vec![
            BridgeEvent::LocalSceneChanged {
                scene_name: "MossGrotto_01".into(),
            },
            BridgeEvent::LocalPlayerMotion {
                scene_id: SceneId::from_name("MossGrotto_01"),
                snapshot: MotionSnapshot {
                    seq: 7,
                    timestamp_ms: 12345,
                    x: 10.5,
                    y: -3.25,
                    vx: 2.0,
                    vy: -1.5,
                    scale_x: -1.0,
                },
            },
            BridgeEvent::LocalPlayerAnim {
                scene_id: SceneId::from_name("MossGrotto_01"),
                clip_name: "Run".into(),
                crest: ToolCrestId::Reaper,
                start_frame: 2,
                fps: 24.0,
            },
            BridgeEvent::LocalVfxSpawn {
                scene_id: SceneId::from_name("MossGrotto_01"),
                instance_id: VfxInstanceId(9),
                prefab_name: "SlashEffect".into(),
                x: 1.0,
                y: 2.0,
                rot_z: 90.0,
                scale_x: 1.0,
                scale_y: 1.0,
            },
            BridgeEvent::LocalEnemyDamage(EnemyDamageInfo {
                scene_id: SceneId::from_name("MossGrotto_01"),
                entity_id: NetEntityId::from_spawn("MossGrotto_01", "MossGrub", 5.0, 2.0, 0),
                damage_dealt: 15,
                multiplier: 1.0,
                attack_type: 1,
                direction: 180.0,
                magnitude_multiplier: 1.25,
                special_type: 0,
            }),
            BridgeEvent::LocalWorldFlag(WorldFlagValue::PlayerDataBool {
                field_name: "defeatedLace1".into(),
                value: true,
            }),
            BridgeEvent::RequestHostSave {
                mode: HostSaveSyncMode::FullHostSave,
            },
        ],
    };

    let commands = BridgeCommandBatch {
        commands: vec![
            BridgeCommand::RoomHosted {
                local_player_id: PlayerId::HOST,
                ticket: "BT1-SAMPLE".into(),
                room_pin: "1234".into(),
            },
            BridgeCommand::Connected {
                local_player_id: PlayerId(2),
                host_player_id: PlayerId::HOST,
                peers: vec![PeerSummary {
                    player_id: PlayerId::HOST,
                    name: "HostHornet".into(),
                    scene_name: "MossGrotto_01".into(),
                    scene_id: SceneId::from_name("MossGrotto_01"),
                }],
                scene_owners: vec![(SceneId::from_name("MossGrotto_01"), PlayerId::HOST)],
            },
            BridgeCommand::RemotePlayerPose {
                player_id: PlayerId(2),
                scene_id: SceneId::from_name("MossGrotto_01"),
                pose: InterpolatedPose {
                    x: 10.5,
                    y: -3.25,
                    scale_x: -1.0,
                },
            },
            BridgeCommand::RttUpdated { rtt_ms: 18 },
        ],
    };

    let ev_bytes = encode_raw(&events).expect("encode events");
    let cmd_bytes = encode_raw(&commands).expect("encode commands");
    std::fs::write(out_dir.join("bridge_events.postcard"), &ev_bytes).unwrap();
    std::fs::write(out_dir.join("bridge_commands.postcard"), &cmd_bytes).unwrap();
    println!(
        "Wrote golden vectors to {} (events={}B, commands={}B)",
        out_dir.display(),
        ev_bytes.len(),
        cmd_bytes.len()
    );
}
