use std::collections::{BTreeMap, HashMap, HashSet};

use bt_protocol::{
    ForwardScope, NetEntityId, PeerSummary, PlayerId, SceneId, WireEnvelope, WirePacket,
    PROTOCOL_VERSION,
};

/// Authoritative per-scene tracking maintained by the room host.
#[derive(Debug, Default, Clone)]
pub struct SceneAuthority {
    pub owner_id: PlayerId,
    pub dead_entities: HashSet<NetEntityId>,
    pub enemy_hp: HashMap<NetEntityId, i32>,
    pub battle_waves: HashMap<String, i32>,
    /// Triggered contraptions / breakables in this active scene (replayed to late entrants,
    /// cleared when the scene empties to match Silksong's non-persistent reset behavior).
    pub triggered_objects: BTreeMap<String, u8>,
}

/// Outbound packet produced by `RoomState` to be sent to specific peers.
#[derive(Debug, Clone, PartialEq)]
pub struct RoomDispatch {
    pub targets: Vec<PlayerId>,
    pub envelope: WireEnvelope,
}

/// Deterministic, transport-agnostic Host room state machine.
///
/// Manages player membership, PIN verification, SceneOwner election & automatic handover,
/// authoritative scene enemy/wave records, and scope-based packet forwarding.
#[derive(Debug)]
pub struct RoomState {
    pub room_name: String,
    pub room_pin: String,
    pub max_players: u8,
    pub host_player_id: PlayerId,
    next_player_id: u32,
    peers: BTreeMap<PlayerId, PeerSummary>,
    scenes: HashMap<SceneId, SceneAuthority>,
    paused_peers: HashSet<PlayerId>,
}

impl RoomState {
    pub fn new(
        room_name: impl Into<String>,
        room_pin: impl Into<String>,
        host_name: impl Into<String>,
        max_players: u8,
    ) -> Self {
        let mut peers = BTreeMap::new();
        peers.insert(
            PlayerId::HOST,
            PeerSummary {
                player_id: PlayerId::HOST,
                name: host_name.into(),
                scene_name: String::new(),
                scene_id: SceneId::NONE,
            },
        );
        Self {
            room_name: room_name.into(),
            room_pin: room_pin.into(),
            max_players: max_players.max(2),
            host_player_id: PlayerId::HOST,
            next_player_id: 2,
            peers,
            scenes: HashMap::new(),
            paused_peers: HashSet::new(),
        }
    }

    pub fn player_count(&self) -> usize {
        self.peers.len()
    }

    pub fn peers(&self) -> impl Iterator<Item = &PeerSummary> {
        self.peers.values()
    }

    pub fn peer_scene(&self, player_id: PlayerId) -> SceneId {
        self.peers
            .get(&player_id)
            .map(|p| p.scene_id)
            .unwrap_or(SceneId::NONE)
    }

    pub fn scene_owner(&self, scene_id: SceneId) -> PlayerId {
        self.scenes
            .get(&scene_id)
            .map(|s| s.owner_id)
            .unwrap_or(PlayerId::NONE)
    }

    pub fn all_scene_owners(&self) -> Vec<(SceneId, PlayerId)> {
        self.scenes
            .iter()
            .filter(|(_, s)| s.owner_id.is_valid())
            .map(|(&scene_id, s)| (scene_id, s.owner_id))
            .collect()
    }

    /// Validate a peer's `Hello` handshake and register the player on success.
    /// Returns `(assigned_id, dispatches)` or `Err(rejection_reason)`.
    pub fn accept_hello(
        &mut self,
        protocol_version: u16,
        room_pin: &str,
        player_name: String,
        server_tick_ms: u64,
    ) -> Result<(PlayerId, Vec<RoomDispatch>), String> {
        if protocol_version != PROTOCOL_VERSION {
            return Err(format!(
                "protocol mismatch: client v{protocol_version}, host v{PROTOCOL_VERSION}"
            ));
        }
        if !self.room_pin.is_empty() && self.room_pin != room_pin {
            return Err("invalid room PIN".into());
        }
        if self.peers.len() >= usize::from(self.max_players) {
            return Err(format!("room is full ({}/{})", self.peers.len(), self.max_players));
        }

        let assigned = PlayerId(self.next_player_id);
        self.next_player_id += 1;

        let clean_name = if player_name.trim().is_empty() {
            format!("Hornet#{}", assigned.0)
        } else {
            player_name
        };

        let new_peer = PeerSummary {
            player_id: assigned,
            name: clean_name,
            scene_name: String::new(),
            scene_id: SceneId::NONE,
        };
        self.peers.insert(assigned, new_peer.clone());

        let mut dispatches = Vec::new();

        // 1. Send Welcome to the joining peer
        dispatches.push(RoomDispatch {
            targets: vec![assigned],
            envelope: self.build_welcome(assigned, server_tick_ms),
        });

        // 2. Notify all existing peers (including host if needed via local handler)
        let others: Vec<PlayerId> = self
            .peers
            .keys()
            .copied()
            .filter(|&id| id != assigned)
            .collect();
        if !others.is_empty() {
            dispatches.push(RoomDispatch {
                targets: others,
                envelope: WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::PlayerJoined { peer: new_peer },
                },
            });
        }

        Ok((assigned, dispatches))
    }

    /// Build an idempotent `Welcome` snapshot for an already-accepted peer (e.g. if `Hello` was retried).
    pub fn build_welcome(&self, assigned: PlayerId, server_tick_ms: u64) -> WireEnvelope {
        WireEnvelope {
            sender: PlayerId::NONE,
            packet: WirePacket::Welcome {
                assigned_player_id: assigned,
                host_player_id: self.host_player_id,
                server_tick_ms,
                peers: self.peers.values().cloned().collect(),
                scene_owners: self.all_scene_owners(),
            },
        }
    }

    /// Remove a disconnected player and hand over any scenes they owned.
    pub fn remove_peer(&mut self, player_id: PlayerId) -> Vec<RoomDispatch> {
        self.paused_peers.remove(&player_id);
        let Some(removed) = self.peers.remove(&player_id) else {
            return Vec::new();
        };

        let mut dispatches = Vec::new();

        // Notify remaining members of departure
        let remaining: Vec<PlayerId> = self.peers.keys().copied().collect();
        if !remaining.is_empty() {
            dispatches.push(RoomDispatch {
                targets: remaining,
                envelope: WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::PlayerLeft {
                        player_id,
                        new_host_id: self.host_player_id,
                    },
                },
            });
        }

        // Reconcile ownership of the departed player's scene
        if removed.scene_id != SceneId::NONE {
            dispatches.extend(self.reconcile_scene_departure(removed.scene_id, player_id));
        }

        dispatches
    }

    /// Update a player's active scene (or local pause state `@pause:1:<scene>` / `@pause:0:<scene>`),
    /// reconcile SceneOwner so unpaused players always take authority over paused owners,
    /// and produce all required broadcasts.
    pub fn handle_scene_change(
        &mut self,
        player_id: PlayerId,
        scene_name: String,
        scene_id: SceneId,
    ) -> Vec<RoomDispatch> {
        if let Some(is_paused) = scene_name
            .strip_prefix("@pause:1:")
            .map(|_| true)
            .or_else(|| scene_name.strip_prefix("@pause:0:").map(|_| false))
        {
            return self.handle_peer_pause_toggle(player_id, is_paused);
        }

        self.paused_peers.remove(&player_id);
        let Some(peer) = self.peers.get_mut(&player_id) else {
            return Vec::new();
        };

        let old_scene = peer.scene_id;
        peer.scene_name = scene_name.clone();
        peer.scene_id = scene_id;

        let mut dispatches = Vec::new();

        // Broadcast SceneChange to everyone else in the room
        let others: Vec<PlayerId> = self
            .peers
            .keys()
            .copied()
            .filter(|&id| id != player_id)
            .collect();
        if !others.is_empty() {
            dispatches.push(RoomDispatch {
                targets: others,
                envelope: WireEnvelope {
                    sender: player_id,
                    packet: WirePacket::SceneChange {
                        scene_name,
                        scene_id,
                    },
                },
            });
        }

        // Old scene departure handover
        if old_scene != SceneId::NONE && old_scene != scene_id {
            dispatches.extend(self.reconcile_scene_departure(old_scene, player_id));
        }

        // New scene ownership check / snapshot sync
        if scene_id != SceneId::NONE {
            let needs_owner = self
                .scenes
                .get(&scene_id)
                .map(|s| {
                    !s.owner_id.is_valid()
                        || !self.is_player_in_scene(s.owner_id, scene_id)
                        || self.paused_peers.contains(&s.owner_id)
                })
                .unwrap_or(true);

            let entry = self.scenes.entry(scene_id).or_default();
            if needs_owner {
                entry.owner_id = player_id;
                let packet = build_scene_owner_packet(scene_id, entry);
                let in_scene = self.members_in_scene(scene_id);
                if !in_scene.is_empty() {
                    dispatches.push(RoomDispatch {
                        targets: in_scene,
                        envelope: WireEnvelope {
                            sender: PlayerId::NONE,
                            packet,
                        },
                    });
                }
            } else {
                // Send current owner + dead enemies + battle waves + live wounded enemy HP to the newly entered peer
                let packet = build_scene_owner_packet(scene_id, entry);
                let replay_hp: Vec<(NetEntityId, i32)> = entry
                    .enemy_hp
                    .iter()
                    .filter(|(eid, _)| !entry.dead_entities.contains(eid))
                    .map(|(&eid, &hp)| (eid, hp))
                    .collect();
                let replay_triggers: Vec<(String, u8)> = entry
                    .triggered_objects
                    .iter()
                    .map(|(k, &a)| (k.clone(), a))
                    .collect();
                dispatches.push(RoomDispatch {
                    targets: vec![player_id],
                    envelope: WireEnvelope {
                        sender: PlayerId::NONE,
                        packet,
                    },
                });
                for (entity_id, hp) in replay_hp {
                    dispatches.push(RoomDispatch {
                        targets: vec![player_id],
                        envelope: WireEnvelope {
                            sender: PlayerId::NONE,
                            packet: WirePacket::EnemyHp {
                                scene_id,
                                entity_id,
                                hp,
                            },
                        },
                    });
                }
                for (object_key, action) in replay_triggers {
                    dispatches.push(RoomDispatch {
                        targets: vec![player_id],
                        envelope: WireEnvelope {
                            sender: PlayerId::NONE,
                            packet: WirePacket::SceneObjectTrigger {
                                scene_id,
                                object_key,
                                action,
                            },
                        },
                    });
                }
            }
        }

        dispatches
    }

    /// Process a gameplay packet from `sender` (either Host or a remote peer),
    /// update room-level state where applicable, and return forwarding dispatches.
    pub fn route_packet(
        &mut self,
        sender: PlayerId,
        packet: WirePacket,
        server_tick_ms: u64,
    ) -> Vec<RoomDispatch> {
        match packet {
            WirePacket::Ping { seq, client_time_ms } => {
                return vec![RoomDispatch {
                    targets: vec![sender],
                    envelope: WireEnvelope {
                        sender: PlayerId::NONE,
                        packet: WirePacket::Pong {
                            seq,
                            client_time_ms,
                            server_time_ms: server_tick_ms,
                        },
                    },
                }];
            }
            WirePacket::SceneChange { scene_name, scene_id } => {
                return self.handle_scene_change(sender, scene_name, scene_id);
            }
            WirePacket::EnemyHp {
                scene_id,
                entity_id,
                hp,
            } => {
                let eff = if scene_id == SceneId::NONE {
                    self.peer_scene(sender)
                } else {
                    scene_id
                };
                if eff != SceneId::NONE {
                    let auth = self.scenes.entry(eff).or_default();
                    if hp <= 0 {
                        auth.enemy_hp.remove(&entity_id);
                        auth.dead_entities.insert(entity_id);
                    } else if !auth.dead_entities.contains(&entity_id) {
                        auth.enemy_hp.insert(entity_id, hp);
                    }
                }
            }
            WirePacket::EnemyDie { scene_id, entity_id } => {
                let eff = if scene_id == SceneId::NONE {
                    self.peer_scene(sender)
                } else {
                    scene_id
                };
                if eff != SceneId::NONE {
                    let auth = self.scenes.entry(eff).or_default();
                    auth.enemy_hp.remove(&entity_id);
                    auth.dead_entities.insert(entity_id);
                }
            }
            WirePacket::BattleWave {
                scene_id,
                ref battle_object_name,
                wave_index,
                completed,
            } => {
                let eff = if scene_id == SceneId::NONE {
                    self.peer_scene(sender)
                } else {
                    scene_id
                };
                if eff != SceneId::NONE {
                    let stored = if completed { i32::MAX } else { wave_index };
                    self.scenes
                        .entry(eff)
                        .or_default()
                        .battle_waves
                        .insert(battle_object_name.clone(), stored);
                }
            }
            WirePacket::SceneObjectTrigger {
                scene_id,
                ref object_key,
                action,
            } => {
                let eff = if scene_id == SceneId::NONE {
                    self.peer_scene(sender)
                } else {
                    scene_id
                };
                if eff != SceneId::NONE && !object_key.is_empty() {
                    let triggered = &mut self.scenes.entry(eff).or_default().triggered_objects;
                    let is_hit_progress = action >= 100;
                    let already_terminal =
                        triggered.get(object_key).is_some_and(|&prev| prev < 100);
                    if !(is_hit_progress && already_terminal) {
                        triggered.insert(object_key.clone(), action);
                    }
                }
            }
            _ => {}
        }

        let sender_scene = self.peer_scene(sender);
        let scope = packet.forward_scope(sender_scene);
        let targets = self.resolve_targets(sender, scope);
        if targets.is_empty() {
            return Vec::new();
        }

        vec![RoomDispatch {
            targets,
            envelope: WireEnvelope { sender, packet },
        }]
    }

    fn resolve_targets(&self, sender: PlayerId, scope: ForwardScope) -> Vec<PlayerId> {
        match scope {
            ForwardScope::HostOnly => Vec::new(),
            ForwardScope::Room => self
                .peers
                .keys()
                .copied()
                .filter(|&id| id != sender)
                .collect(),
            ForwardScope::Scene(scene_id) => self
                .peers
                .values()
                .filter(|p| p.player_id != sender && p.scene_id == scene_id)
                .map(|p| p.player_id)
                .collect(),
            ForwardScope::SceneOwner(scene_id) => {
                let owner = self.scene_owner(scene_id);
                if owner.is_valid() && owner != sender && self.peers.contains_key(&owner) {
                    vec![owner]
                } else {
                    Vec::new()
                }
            }
            ForwardScope::Targeted(target) => {
                if target.is_valid() && target != sender && self.peers.contains_key(&target) {
                    vec![target]
                } else {
                    Vec::new()
                }
            }
        }
    }

    fn reconcile_scene_departure(
        &mut self,
        scene_id: SceneId,
        departed: PlayerId,
    ) -> Vec<RoomDispatch> {
        let is_owner = self
            .scenes
            .get(&scene_id)
            .map(|s| s.owner_id == departed)
            .unwrap_or(false);
        if !is_owner {
            return Vec::new();
        }

        let next_owner = self
            .peers
            .values()
            .find(|p| {
                p.scene_id == scene_id
                    && p.player_id != departed
                    && !self.paused_peers.contains(&p.player_id)
            })
            .or_else(|| {
                self.peers
                    .values()
                    .find(|p| p.scene_id == scene_id && p.player_id != departed)
            })
            .map(|p| p.player_id)
            .unwrap_or(PlayerId::NONE);

        let Some(entry) = self.scenes.get_mut(&scene_id) else {
            return Vec::new();
        };
        entry.owner_id = next_owner;

        if !next_owner.is_valid() {
            // Scene is now empty; clear transient dead-enemy/hp/wave/contraption records
            entry.dead_entities.clear();
            entry.enemy_hp.clear();
            entry.battle_waves.clear();
            entry.triggered_objects.clear();
            return Vec::new();
        }

        let replay_hp: Vec<(NetEntityId, i32)> = entry
            .enemy_hp
            .iter()
            .filter(|(eid, _)| !entry.dead_entities.contains(eid))
            .map(|(&eid, &hp)| (eid, hp))
            .collect();
        let owner_packet = build_scene_owner_packet(scene_id, entry);
        let in_scene = self.members_in_scene(scene_id);
        if in_scene.is_empty() {
            return Vec::new();
        }

        let mut out = Vec::with_capacity(1 + replay_hp.len());
        // Deliver latest wounded enemy HP BEFORE promoting `next_owner`, so `next_owner`
        // applies authoritative residual boss/enemy HP while still a Non-Owner (never full-healing!).
        for (entity_id, hp) in replay_hp {
            out.push(RoomDispatch {
                targets: in_scene.clone(),
                envelope: WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::EnemyHp {
                        scene_id,
                        entity_id,
                        hp,
                    },
                },
            });
        }
        out.push(RoomDispatch {
            targets: in_scene,
            envelope: WireEnvelope {
                sender: PlayerId::NONE,
                packet: owner_packet,
            },
        });
        out
    }

    fn is_player_in_scene(&self, player_id: PlayerId, scene_id: SceneId) -> bool {
        self.peers
            .get(&player_id)
            .map(|p| p.scene_id == scene_id)
            .unwrap_or(false)
    }

    fn members_in_scene(&self, scene_id: SceneId) -> Vec<PlayerId> {
        self.peers
            .values()
            .filter(|p| p.scene_id == scene_id)
            .map(|p| p.player_id)
            .collect()
    }

    fn handle_peer_pause_toggle(&mut self, player_id: PlayerId, is_paused: bool) -> Vec<RoomDispatch> {
        if is_paused {
            self.paused_peers.insert(player_id);
        } else {
            self.paused_peers.remove(&player_id);
        }

        let scene_id = self.peer_scene(player_id);
        if scene_id == SceneId::NONE {
            return Vec::new();
        }

        let current_owner = self.scene_owner(scene_id);
        let next_owner = if is_paused {
            if current_owner != player_id {
                return Vec::new();
            }
            // Active SceneOwner paused: hand authority to any unpaused teammate in the same scene!
            self.peers
                .values()
                .find(|p| {
                    p.scene_id == scene_id
                        && p.player_id != player_id
                        && !self.paused_peers.contains(&p.player_id)
                })
                .map(|p| p.player_id)
        } else if !current_owner.is_valid()
            || !self.is_player_in_scene(current_owner, scene_id)
            || self.paused_peers.contains(&current_owner)
        {
            // Player unpaused while current SceneOwner is paused: take back active authority!
            Some(player_id)
        } else {
            None
        };

        let Some(promoted) = next_owner else {
            return Vec::new();
        };
        if promoted == current_owner {
            return Vec::new();
        }

        let Some(entry) = self.scenes.get_mut(&scene_id) else {
            return Vec::new();
        };
        entry.owner_id = promoted;

        let replay_hp: Vec<(NetEntityId, i32)> = entry
            .enemy_hp
            .iter()
            .filter(|(eid, _)| !entry.dead_entities.contains(eid))
            .map(|(&eid, &hp)| (eid, hp))
            .collect();
        let owner_packet = build_scene_owner_packet(scene_id, entry);
        let in_scene = self.members_in_scene(scene_id);
        if in_scene.is_empty() {
            return Vec::new();
        }

        let mut out = Vec::with_capacity(1 + replay_hp.len());
        for (entity_id, hp) in replay_hp {
            out.push(RoomDispatch {
                targets: in_scene.clone(),
                envelope: WireEnvelope {
                    sender: PlayerId::NONE,
                    packet: WirePacket::EnemyHp {
                        scene_id,
                        entity_id,
                        hp,
                    },
                },
            });
        }
        out.push(RoomDispatch {
            targets: in_scene,
            envelope: WireEnvelope {
                sender: PlayerId::NONE,
                packet: owner_packet,
            },
        });
        out
    }
}

fn build_scene_owner_packet(scene_id: SceneId, auth: &SceneAuthority) -> WirePacket {
    WirePacket::SceneOwnerChanged {
        scene_id,
        owner_id: auth.owner_id,
        dead_entities: auth.dead_entities.iter().copied().collect(),
        battle_waves: auth
            .battle_waves
            .iter()
            .map(|(k, &v)| (k.clone(), v))
            .collect(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use bt_protocol::EnemyDamageInfo;

    #[test]
    fn scene_owner_elects_and_hands_over_on_departure() {
        let mut room = RoomState::new("Test", "9999", "HostHornet", 4);
        let (p2, _) = room
            .accept_hello(PROTOCOL_VERSION, "9999", "Guest".into(), 100)
            .unwrap();
        assert_eq!(p2, PlayerId(2));

        let scene = SceneId::from_name("MossGrotto_01");
        // Host enters scene -> becomes owner
        let d1 = room.handle_scene_change(PlayerId::HOST, "MossGrotto_01".into(), scene);
        assert_eq!(room.scene_owner(scene), PlayerId::HOST);
        assert!(d1.iter().any(|d| matches!(
            d.envelope.packet,
            WirePacket::SceneOwnerChanged {
                owner_id: PlayerId::HOST,
                ..
            }
        )));

        // Guest enters same scene -> owner stays Host, Guest receives owner notification
        let d2 = room.handle_scene_change(p2, "MossGrotto_01".into(), scene);
        assert_eq!(room.scene_owner(scene), PlayerId::HOST);
        assert!(d2.iter().any(|d| d.targets == vec![p2]
            && matches!(
                d.envelope.packet,
                WirePacket::SceneOwnerChanged {
                    owner_id: PlayerId::HOST,
                    ..
                }
            )));

        // Guest sends EnemyDamage -> routed strictly to SceneOwner (Host)
        let dmg_dispatch = room.route_packet(
            p2,
            WirePacket::EnemyDamage(EnemyDamageInfo {
                scene_id: scene,
                entity_id: NetEntityId(42),
                damage_dealt: 15,
                multiplier: 1.0,
                attack_type: 0,
                direction: 0.0,
                magnitude_multiplier: 1.0,
                special_type: 0,
            }),
            200,
        );
        assert_eq!(dmg_dispatch.len(), 1);
        assert_eq!(dmg_dispatch[0].targets, vec![PlayerId::HOST]);

        // Host leaves scene -> ownership automatically hands over to Guest (p2)
        let d3 = room.handle_scene_change(
            PlayerId::HOST,
            "Bellhart_01".into(),
            SceneId::from_name("Bellhart_01"),
        );
        assert_eq!(room.scene_owner(scene), p2);
        assert!(d3.iter().any(|d| d.targets == vec![p2]
            && matches!(
                d.envelope.packet,
                WirePacket::SceneOwnerChanged { owner_id, .. } if owner_id == p2
            )));
    }

    #[test]
    fn rejects_wrong_pin_and_full_room() {
        let mut room = RoomState::new("Test", "1234", "Host", 2);
        assert!(room
            .accept_hello(PROTOCOL_VERSION, "0000", "A".into(), 0)
            .is_err());
        assert!(room
            .accept_hello(PROTOCOL_VERSION, "1234", "A".into(), 0)
            .is_ok());
        assert!(room
            .accept_hello(PROTOCOL_VERSION, "1234", "B".into(), 0)
            .is_err());
    }

    #[test]
    fn scene_object_trigger_replays_to_late_entrants_and_clears_when_empty() {
        let mut room = RoomState::new("Test", "", "Host", 4);
        let (p2, _) = room
            .accept_hello(PROTOCOL_VERSION, "", "Guest".into(), 100)
            .unwrap();
        let scene = SceneId::from_name("Tut_01");
        let other = SceneId::from_name("Tut_02");

        // Host enters Tut_01 and breaks a vine door
        let _ = room.handle_scene_change(PlayerId::HOST, "Tut_01".into(), scene);
        let d_break = room.route_packet(
            PlayerId::HOST,
            WirePacket::SceneObjectTrigger {
                scene_id: scene,
                object_key: "Doors/Vine_Door@24,8".into(),
                action: 0,
            },
            150,
        );
        // Nobody else in scene yet -> no live dispatch, but recorded in SceneAuthority
        assert!(d_break.is_empty());

        // Guest enters Tut_01 -> receives SceneOwnerChanged AND replayed SceneObjectTrigger!
        let d_join = room.handle_scene_change(p2, "Tut_01".into(), scene);
        assert!(d_join.iter().any(|d| d.targets == vec![p2]
            && matches!(
                &d.envelope.packet,
                WirePacket::SceneObjectTrigger { scene_id, object_key, action }
                    if *scene_id == scene && object_key == "Doors/Vine_Door@24,8" && *action == 0
            )));

        // Guest pulls a lever while both are in Tut_01 -> forwarded live to Host
        let d_lever = room.route_packet(
            p2,
            WirePacket::SceneObjectTrigger {
                scene_id: scene,
                object_key: "Gates/Lever_01@60,12".into(),
                action: 1,
            },
            200,
        );
        assert_eq!(d_lever.len(), 1);
        assert_eq!(d_lever[0].targets, vec![PlayerId::HOST]);

        // Both leave Tut_01 -> transient triggered_objects cleared
        let _ = room.handle_scene_change(PlayerId::HOST, "Tut_02".into(), other);
        let _ = room.handle_scene_change(p2, "Tut_02".into(), other);

        // Re-entering Tut_01 -> no stale replay
        let d_reenter = room.handle_scene_change(p2, "Tut_01".into(), scene);
        assert!(!d_reenter.iter().any(|d| matches!(
            d.envelope.packet,
            WirePacket::SceneObjectTrigger { .. }
        )));
    }

    #[test]
    fn wounded_boss_hp_replays_to_late_entrant_and_before_owner_handover() {
        let mut room = RoomState::new("BossRoom", "", "Host", 4);
        let (p2, _) = room
            .accept_hello(PROTOCOL_VERSION, "", "Guest".into(), 100)
            .unwrap();
        let scene = SceneId::from_name("DeepDocks_Boss");
        let bench = SceneId::from_name("DeepDocks_Bench");
        let boss_id = NetEntityId::from_spawn("DeepDocks_Boss", "Lace", 12.0, 4.0, 0);

        // Host enters boss room alone and wounds boss down to 145 HP
        let _ = room.handle_scene_change(PlayerId::HOST, "DeepDocks_Boss".into(), scene);
        let _ = room.route_packet(
            PlayerId::HOST,
            WirePacket::EnemyHp {
                scene_id: scene,
                entity_id: boss_id,
                hp: 145,
            },
            200,
        );

        // Guest arrives mid-fight -> immediately receives replayed 145 HP!
        let d_join = room.handle_scene_change(p2, "DeepDocks_Boss".into(), scene);
        assert!(d_join.iter().any(|d| d.targets == vec![p2]
            && matches!(
                d.envelope.packet,
                WirePacket::EnemyHp { entity_id, hp: 145, .. } if entity_id == boss_id
            )));

        // Host wounds boss further to 80 HP, then dies/leaves to bench ->
        // Guest receives EnemyHp(80) BEFORE SceneOwnerChanged(owner = p2)!
        let _ = room.route_packet(
            PlayerId::HOST,
            WirePacket::EnemyHp {
                scene_id: scene,
                entity_id: boss_id,
                hp: 80,
            },
            250,
        );
        let d_handover = room.handle_scene_change(PlayerId::HOST, "DeepDocks_Bench".into(), bench);
        let hp_pos = d_handover.iter().position(|d| {
            d.targets == vec![p2]
                && matches!(
                    d.envelope.packet,
                    WirePacket::EnemyHp { entity_id, hp: 80, .. } if entity_id == boss_id
                )
        });
        let owner_pos = d_handover.iter().position(|d| {
            d.targets == vec![p2]
                && matches!(
                    d.envelope.packet,
                    WirePacket::SceneOwnerChanged { owner_id, .. } if owner_id == p2
                )
        });
        assert!(hp_pos.is_some() && owner_pos.is_some());
        assert!(
            hp_pos.unwrap() < owner_pos.unwrap(),
            "EnemyHp must arrive before SceneOwnerChanged so newly promoted owner never full-heals boss"
        );
    }

    #[test]
    fn paused_scene_owner_hands_over_to_active_teammate_and_recovers() {
        let mut room = RoomState::new("Test", "", "Host", 4);
        let (p2, _) = room
            .accept_hello(PROTOCOL_VERSION, "", "Guest".into(), 100)
            .unwrap();
        let scene = SceneId::from_name("Tut_02");

        let _ = room.handle_scene_change(PlayerId::HOST, "Tut_02".into(), scene);
        let _ = room.handle_scene_change(p2, "Tut_02".into(), scene);
        assert_eq!(room.scene_owner(scene), PlayerId::HOST);

        // Host pauses -> ownership immediately transfers to active Guest (p2), without emitting fake room changes!
        let d_pause = room.handle_scene_change(PlayerId::HOST, "@pause:1:Tut_02".into(), scene);
        assert_eq!(room.scene_owner(scene), p2);
        assert_eq!(room.peer_scene(PlayerId::HOST), scene);
        assert!(!d_pause
            .iter()
            .any(|d| matches!(d.envelope.packet, WirePacket::SceneChange { .. })));
        assert!(d_pause.iter().any(|d| matches!(
            d.envelope.packet,
            WirePacket::SceneOwnerChanged { owner_id, .. } if owner_id == p2
        )));

        // Guest also pauses -> no unpaused peer exists, p2 retains ownership
        let d_both = room.handle_scene_change(p2, "@pause:1:Tut_02".into(), scene);
        assert!(d_both.is_empty());
        assert_eq!(room.scene_owner(scene), p2);

        // Host unpauses while Guest is still paused -> Host immediately takes back active ownership!
        let d_unpause = room.handle_scene_change(PlayerId::HOST, "@pause:0:Tut_02".into(), scene);
        assert_eq!(room.scene_owner(scene), PlayerId::HOST);
        assert!(d_unpause.iter().any(|d| matches!(
            d.envelope.packet,
            WirePacket::SceneOwnerChanged { owner_id: PlayerId::HOST, .. }
        )));
    }
}
