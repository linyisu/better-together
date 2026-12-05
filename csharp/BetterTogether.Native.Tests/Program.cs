using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using BetterTogether.Native;

static class Program
{
    static int Main(string[] args)
    {
        string goldenDir = args.Length > 0 ? args[0] : Path.Combine("tests", "golden");
        TestGoldenEvents(Path.Combine(goldenDir, "bridge_events.postcard"));
        TestGoldenCommands(Path.Combine(goldenDir, "bridge_commands.postcard"));
        TestLiveNativeP2pRoundtrip();
        TestLiveSteamBridgeAndSparHit();
        TestLiveDirectLanSaveAndPeerNotice();
        Console.WriteLine("ALL C# NATIVE CONFORMANCE & FFI P2P TESTS PASSED.");
        return 0;
    }

    static void TestGoldenEvents(string path)
    {
        byte[] expected = File.ReadAllBytes(path);
        uint sceneId = NativeEngine.ComputeSceneId("MossGrotto_01");
        uint entityId = NativeEngine.ComputeEntityId("MossGrotto_01", "MossGrub", 5.0f, 2.0f, 0);

        var events = new List<BridgeEvent>
        {
            new BridgeEvent { Kind = BridgeEventKind.LocalSceneChanged, TextA = "MossGrotto_01" },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerMotion,
                SceneId = sceneId,
                Snapshot = new MotionSnapshot
                {
                    Seq = 7, TimestampMs = 12345,
                    X = 10.5f, Y = -3.25f, Vx = 2.0f, Vy = -1.5f, ScaleX = -1.0f,
                },
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerAnim,
                SceneId = sceneId,
                TextA = "Run",
                Crest = ToolCrestId.Reaper,
                IntA = 2,
                FloatA = 24.0f,
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalVfxSpawn,
                SceneId = sceneId,
                InstanceId = 9,
                TextA = "SlashEffect",
                FloatA = 1.0f, FloatB = 2.0f, FloatC = 90.0f, FloatD = 1.0f, FloatE = 1.0f,
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalEnemyDamage,
                Damage = new EnemyDamageInfo
                {
                    SceneId = sceneId, EntityId = entityId,
                    DamageDealt = 15, Multiplier = 1.0f,
                    AttackType = 1, Direction = 180.0f, MagnitudeMultiplier = 1.25f, SpecialType = 0,
                },
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalWorldFlag,
                WorldFlag = new WorldFlagValue
                {
                    Kind = WorldFlagKind.PlayerDataBool,
                    Key = "defeatedLace1",
                    BoolValue = true,
                },
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.RequestHostSave,
                SaveMode = HostSaveSyncMode.FullHostSave,
            },
        };

        var writer = new PostcardWriter();
        BridgeCodec.WriteEventBatch(writer, events);
        byte[] actual = writer.WrittenSpan.ToArray();

        if (!expected.SequenceEqual(actual))
        {
            throw new Exception(
                $"Golden event bytes mismatch! expected={expected.Length}B actual={actual.Length}B");
        }
        Console.WriteLine($"[PASS] Golden BridgeEventBatch matched Rust byte-for-byte ({actual.Length}B)");
    }

    static void TestGoldenCommands(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        var cmds = new List<BridgeCommand>();
        BridgeCodec.ReadCommandBatch(bytes, cmds);

        if (cmds.Count != 4)
            throw new Exception($"Expected 4 commands, got {cmds.Count}");
        if (cmds[0].Kind != BridgeCommandKind.RoomHosted || cmds[0].TextA != "BT1-SAMPLE" || cmds[0].TextB != "1234")
            throw new Exception("RoomHosted command mismatch");
        if (cmds[1].Kind != BridgeCommandKind.Connected || cmds[1].PlayerId != 2 || cmds[1].Peers?.Count != 1)
            throw new Exception("Connected command mismatch");
        if (cmds[2].Kind != BridgeCommandKind.RemotePlayerPose || Math.Abs(cmds[2].Pose.X - 10.5f) > 0.001f)
            throw new Exception("RemotePlayerPose command mismatch");
        if (cmds[3].Kind != BridgeCommandKind.RttUpdated || cmds[3].UIntA != 18)
            throw new Exception("RttUpdated command mismatch");

        Console.WriteLine($"[PASS] Golden BridgeCommandBatch decoded cleanly ({bytes.Length}B, 4 commands)");
    }

    static void TestLiveNativeP2pRoundtrip()
    {
        var opts = new EngineOptions
        {
            Backend = TransportBackend.IrohP2p,
            UseRelay = false,
            EnableLanDiscovery = false,
            AutoReconnect = false,
            InterpolationDelayMs = 20,
            MaxPlayers = 4,
        };

        using var host = new NativeEngine(opts);
        using var client = new NativeEngine(opts);

        string ticket = host.HostRoom("CSharpFfiRoom", "2026", "Host");
        client.JoinRoom(ticket, null, "Guest");

        var hostCmds = new List<BridgeCommand>();
        var clientCmds = new List<BridgeCommand>();
        bool connected = false;

        for (ulong step = 0; step < 100; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            if (clientCmds.Any(c => c.Kind == BridgeCommandKind.Connected))
            {
                connected = true;
                break;
            }
            Thread.Sleep(10);
        }

        if (!connected)
            throw new Exception("C# NativeEngine client failed to connect to Rust host");

        var st = client.GetStatus();
        if (st.State != ConnectionState.Connected || st.LocalPlayerId != 2 || st.PathKind != ConnectionPathKind.Direct)
            throw new Exception($"Unexpected client status: state={st.State}, id={st.LocalPlayerId}, path={st.PathKind}");

        Console.WriteLine($"[PASS] Live C# <-> Rust iroh QUIC P2P roundtrip (id=#{st.LocalPlayerId}, path={st.PathKind})");
    }

    static void TestLiveSteamBridgeAndSparHit()
    {
        var opts = new EngineOptions
        {
            Backend = TransportBackend.SteamSockets,
            UseRelay = false,
            EnableLanDiscovery = false,
            AutoReconnect = false,
            InterpolationDelayMs = 20,
            MaxPlayers = 4,
        };

        using var host = new NativeEngine(opts);
        using var client = new NativeEngine(opts);

        const ulong hostSteamId = 76561198000010001UL;
        const ulong guestSteamId = 76561198000010002UL;

        string ticket = host.HostRoom("SteamFfiRoom", "9999", "Host");
        if (ticket != "STEAM-HOST")
            throw new Exception($"Unexpected Steam host ticket: {ticket}");

        client.JoinRoom($"STEAM:{hostSteamId}", "9999", "Guest");
        host.SteamOnPeerConnected(guestSteamId);

        var hostOut = new List<SteamOutboundFrame>();
        var clientOut = new List<SteamOutboundFrame>();
        var hostCmds = new List<BridgeCommand>();
        var clientCmds = new List<BridgeCommand>();

        // Simulate Valve SDR relay circuit still warming up: drop the initial Hello frame!
        client.SteamPollOutbound(clientOut);
        if (clientOut.Count != 1)
            throw new Exception($"Expected 1 initial Steam Hello frame, got {clientOut.Count}");
        clientOut.Clear();
        client.Tick(0, clientCmds);

        void Pump(ulong nowMs)
        {
            client.SteamPollOutbound(clientOut);
            foreach (var f in clientOut)
                host.SteamOnPacket(guestSteamId, f.Reliable, f.Payload);

            host.SteamPollOutbound(hostOut);
            foreach (var f in hostOut)
                client.SteamOnPacket(hostSteamId, f.Reliable, f.Payload);

            host.Tick(nowMs, hostCmds);
            client.Tick(nowMs, clientCmds);
        }

        bool connected = false;
        for (ulong step = 1; step <= 16; step++)
        {
            Pump(step * 150);
            if (clientCmds.Any(c => c.Kind == BridgeCommandKind.Connected))
            {
                connected = true;
                break;
            }
        }
        if (!connected)
            throw new Exception("C# SteamSockets bridge failed to connect after initial Hello drop");

        uint sceneId = NativeEngine.ComputeSceneId("BoneBottom_01");
        host.PushEvents(new[] { new BridgeEvent { Kind = BridgeEventKind.LocalSceneChanged, TextA = "BoneBottom_01" } });
        client.PushEvents(new[] { new BridgeEvent { Kind = BridgeEventKind.LocalSceneChanged, TextA = "BoneBottom_01" } });
        Pump(3000);

        client.PushEvents(new[]
        {
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalPlayerSparHit,
                SceneId = sceneId,
                PlayerId = 1,
                FloatA = 3.5f,
                FloatB = 1.25f,
                FloatC = 270f,
                IntA = 0,
            }
        });

        bool gotSpar = false;
        for (ulong step = 21; step < 30; step++)
        {
            Pump(step * 150);
            if (hostCmds.Any(c => c.Kind == BridgeCommandKind.RemotePlayerSparHit && c.SecondaryPlayerId == 1 && Math.Abs(c.FloatC - 270f) < 0.01f))
            {
                gotSpar = true;
                break;
            }
        }
        if (!gotSpar)
            throw new Exception("Host did not receive RemotePlayerSparHit over SteamSockets FFI bridge");

        Console.WriteLine("[PASS] Live C# <-> Rust SteamSockets bridge + zero-damage SparHit roundtrip");
    }

    static void TestLiveDirectLanSaveAndPeerNotice()
    {
        var opts = new EngineOptions
        {
            Backend = TransportBackend.DirectLan,
            UseRelay = false,
            EnableLanDiscovery = false,
            AutoReconnect = false,
            InterpolationDelayMs = 20,
            MaxPlayers = 4,
            DirectLanPort = 0,
        };

        using var host = new NativeEngine(opts);
        using var client = new NativeEngine(opts);

        string addr = host.HostRoom("DirectLanRoom", "1357", "Host");
        int colon = addr.LastIndexOf(':');
        if (colon < 0) throw new Exception($"Expected ip:port from DirectLan host, got {addr}");
        string port = addr.Substring(colon + 1);

        client.JoinRoom($"127.0.0.1:{port}", "1357", "Guest");

        var hostCmds = new List<BridgeCommand>();
        var clientCmds = new List<BridgeCommand>();
        bool connected = false;
        for (ulong step = 0; step < 80; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            if (clientCmds.Any(c => c.Kind == BridgeCommandKind.Connected))
            {
                connected = true;
                break;
            }
            Thread.Sleep(5);
        }
        if (!connected)
            throw new Exception("DirectLan client failed to connect");

        // 1. Client requests host save; Host replies with targeted PeerNotice (simulating host in menu)
        client.PushEvents(new[] { new BridgeEvent { Kind = BridgeEventKind.RequestHostSave, SaveMode = HostSaveSyncMode.FullHostSave } });
        uint requesterId = 0;
        for (ulong step = 80; step < 120; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            var req = hostCmds.FirstOrDefault(c => c.Kind == BridgeCommandKind.ServeHostSaveRequest);
            if (req.Kind == BridgeCommandKind.ServeHostSaveRequest)
            {
                requesterId = req.PlayerId;
                break;
            }
            Thread.Sleep(5);
        }
        if (requesterId != 2)
            throw new Exception($"Expected ServeHostSaveRequest from player 2, got {requesterId}");

        host.PushEvents(new[] { new BridgeEvent { Kind = BridgeEventKind.SendPeerNotice, PlayerId = requesterId, TextA = "host-in-menu" } });
        bool gotNotice = false;
        for (ulong step = 120; step < 160; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            if (clientCmds.Any(c => c.Kind == BridgeCommandKind.ErrorNotice && c.TextA == "host-in-menu"))
            {
                gotNotice = true;
                break;
            }
            Thread.Sleep(5);
        }
        if (!gotNotice)
            throw new Exception("Client did not receive targeted PeerNotice over DirectLan");

        // 2. Host provides compressed save payload -> Client receives ApplyHostSave verbatim
        byte[] sampleSave = System.Text.Encoding.UTF8.GetBytes("{\"playerData\":{\"respawnScene\":\"Tut_01\"},\"sceneData\":{}}");
        host.PushEvents(new[]
        {
            new BridgeEvent
            {
                Kind = BridgeEventKind.ProvideHostSave,
                PlayerId = requesterId,
                SaveMode = HostSaveSyncMode.FullHostSave,
                TextA = "Tut_01",
                FloatA = 12.5f,
                FloatB = 3.25f,
                Bytes = sampleSave,
            }
        });

        bool gotSave = false;
        for (ulong step = 160; step < 200; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            var apply = clientCmds.FirstOrDefault(c => c.Kind == BridgeCommandKind.ApplyHostSave);
            if (apply.Kind == BridgeCommandKind.ApplyHostSave &&
                apply.TextA == "Tut_01" &&
                apply.Bytes != null &&
                apply.Bytes.SequenceEqual(sampleSave))
            {
                gotSave = true;
                break;
            }
            Thread.Sleep(5);
        }
        if (!gotSave)
            throw new Exception("Client did not receive ApplyHostSave over DirectLan");

        // 3. Protocol v3: PeerIdentity, RoomRulesSync, and zstd UploadPlayerProfile roundtrip
        client.PushEvents(new[]
        {
            new BridgeEvent
            {
                Kind = BridgeEventKind.SetLocalIdentity,
                TextA = "steam_76561199511686169",
                TextB = "0.2.0",
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.UploadPlayerProfile,
                TextA = "steam_76561199511686169",
                Bytes = System.Text.Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"currentCrestId\":\"Reaper\",\"geo\":420}"),
            },
            new BridgeEvent
            {
                Kind = BridgeEventKind.SetLocalAppearance,
                FloatA = 0.56f,
            },
        });
        host.PushEvents(new[]
        {
            new BridgeEvent
            {
                Kind = BridgeEventKind.SyncRoomRules,
                PlayerId = requesterId,
                Rules = new RoomRules
                {
                    BossHpMultiplier = 1.75f,
                    EnemyHpMultiplier = 0.8f,
                    BossHpThreshold = 200,
                    SyncWorldProgress = true,
                    EnableSparringHitbox = false,
                },
            },
        });

        bool gotIdentity = false;
        bool gotProfile = false;
        bool gotRules = false;
        bool gotAppearance = false;
        for (ulong step = 200; step < 260; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            foreach (var c in hostCmds)
            {
                if (c.Kind == BridgeCommandKind.PeerIdentityUpdated && c.PlayerId == 2 && c.TextA == "steam_76561199511686169" && c.TextB == "0.2.0")
                    gotIdentity = true;
                if (c.Kind == BridgeCommandKind.SaveGuestProfile && c.PlayerId == 2 && c.TextA == "steam_76561199511686169" &&
                    c.Bytes != null && System.Text.Encoding.UTF8.GetString(c.Bytes).Contains("\"Reaper\""))
                    gotProfile = true;
                if (c.Kind == BridgeCommandKind.PeerAppearanceUpdated && c.PlayerId == 2 && Math.Abs(c.FloatA - 0.56f) < 0.001f)
                    gotAppearance = true;
            }
            foreach (var c in clientCmds)
            {
                if (c.Kind == BridgeCommandKind.ApplyRoomRules &&
                    Math.Abs(c.Rules.BossHpMultiplier - 1.75f) < 0.001f &&
                    c.Rules.BossHpThreshold == 200 &&
                    !c.Rules.EnableSparringHitbox)
                    gotRules = true;
            }
            if (gotIdentity && gotProfile && gotRules && gotAppearance) break;
            Thread.Sleep(5);
        }
        if (!gotIdentity || !gotProfile || !gotRules || !gotAppearance)
            throw new Exception($"Protocol v3 roundtrip failed: id={gotIdentity} profile={gotProfile} rules={gotRules} appearance={gotAppearance}");

        // 4. Protocol v4: SceneObjectTrigger (Host breaks vine door before Guest enters -> replayed on Guest entry!)
        uint tutScene = NativeEngine.ComputeSceneId("Tut_01");
        host.PushEvents(new[]
        {
            new BridgeEvent { Kind = BridgeEventKind.LocalSceneChanged, TextA = "Tut_01" },
            new BridgeEvent
            {
                Kind = BridgeEventKind.LocalSceneObjectTrigger,
                SceneId = tutScene,
                TextA = "Doors/Vine_Door@24,8",
                ByteA = 0,
            },
        });
        for (ulong step = 260; step < 275; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            Thread.Sleep(5);
        }

        client.PushEvents(new[] { new BridgeEvent { Kind = BridgeEventKind.LocalSceneChanged, TextA = "Tut_01" } });
        bool gotReplayedVineBreak = false;
        for (ulong step = 275; step < 330; step++)
        {
            ulong now = step * 16;
            host.Tick(now, hostCmds);
            client.Tick(now, clientCmds);
            foreach (var c in clientCmds)
            {
                if (c.Kind == BridgeCommandKind.RemoteSceneObjectTrigger &&
                    c.SceneId == tutScene &&
                    c.TextA == "Doors/Vine_Door@24,8" &&
                    c.ByteA == 0)
                {
                    gotReplayedVineBreak = true;
                }
            }
            if (gotReplayedVineBreak) break;
            Thread.Sleep(5);
        }
        if (!gotReplayedVineBreak)
            throw new Exception("Protocol v4 SceneObjectTrigger late-entry replay failed");

        Console.WriteLine("[PASS] Live DirectLan TCP PeerNotice + HostSaveData + Protocol v4 Identity/Rules/Profile/Contraptions roundtrip");
    }
}
