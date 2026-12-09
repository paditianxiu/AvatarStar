using System.Collections.Concurrent;
using System.Net;
using System.Numerics;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class FallDamageTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        var store = new PlayerStore();
        var faller = store.CreateCharacter(91, "Falling player", 0, config);
        var observer = store.CreateCharacter(92, "Nearby enemy", 0, config);
        var room = manager.CreateOrReplaceRoom(new(faller.Character.Id, faller.Character.Name, "fall test", "LEVEL01",
            false, "", 1, 4, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        if (!manager.TryEnterRoom(room.RoomId, "", new(observer.Character.Id, observer.Character.Name, 30, 0, 0, 0, 0), out _, out _))
            throw new InvalidOperationException("Could not add the nearby enemy to the fall test.");
        room.Members.Single(m => m.CharacterId == observer.Character.Id).SlotIndex = 9;
        room.RoomState = 2;
        var (fallChannel, fallUid, local) = Connect(faller, 0, 0);
        var (enemyChannel, enemyUid, remote) = Connect(observer, 1, 256);

        foreach (var (meters, damage) in new (float, int)[]
        {
            (12.65f, 0), (12.76f, 0), (13.54f, 30), (13.94f, 50), (14.86f, 80), (17.32f, 160),
            (19.06f, 220), (20.53f, 280), (25.98f, 470), (29.95f, 610), (31.83f, 670), (48.50f, 1250), (60f, 1660)
        })
        {
            check(PracticeRoomManager.CalculateFallDamage(meters) == damage, $"reference fall damage at {meters}m is {damage}");
        }

        foreach (var meters in new[] { 0f, 7.99f, 12.65f, 12.76f, 200.01f, float.NaN, float.PositiveInfinity })
            await Report(fallChannel, meters);
        check(Health(fallUid) == 2000 && Health(enemyUid) == 2000 && remote.IsEmpty &&
              local.Count == 7 && local.All(p => Opcode(p) == 114), "safe and malformed fall reports only acknowledge the sender");

        faller.Character = faller.Character with { Occupation = 1 };
        faller.SetSkillLevel(7, 5);
        manager.ConfigureProfessionSkills(room.RoomId, fallUid, faller);
        local.Clear();
        await Task.WhenAll(Report(fallChannel, 14.86f), Report(fallChannel, 14.86f));
        var hurt = local.Single(p => Opcode(p) == 120);
        check(Health(fallUid) == 1920 && Health(enemyUid) == 2000 && remote.IsEmpty &&
              hurt.SequenceEqual(new byte[] { 120, 0, 0, 0, 0x43, 1, fallUid, 0, 0, 0, 0, 0x80, 0x07, 0, 0 }) &&
              local.Count(p => Opcode(p) == 158 && p[2] == fallUid && BitConverter.ToInt32(p, 8) == 1920) == 1 &&
              local.All(p => Opcode(p) is 114 or 120 or 158),
            "two 14.86m reports deal the full 80 damage even with Perseverance, scoped to the falling player");

        manager.ApplyProfessionShield(room.RoomId, enemyUid, 1, 0f);
        remote.Clear();
        await Report(enemyChannel, 20f);
        check(Health(enemyUid) == 2000 && remote.Select(Opcode).SequenceEqual(new short[] { 114, 120, 158 }) &&
              manager.TryGetGameActorVitals(room.RoomId, enemyUid, out var shielded) && shielded.Shield == 160 &&
              BitConverter.ToUInt16(remote.Single(p => Opcode(p) == 120), 7) == 160 &&
              BitConverter.ToInt32(remote.Single(p => Opcode(p) == 120), 11) == 2000 &&
              remote.Single(p => Opcode(p) == 120)[6] == enemyUid,
            "a fully absorbed fall emits the retail SC120 impact with remaining shield and unchanged HP");

        var tracking = new PracticeRoomManager.FallTracking();
        tracking.Observe(35 * 256, 4, 1000, out _);
        tracking.Observe(0, 4, 1100, out _);
        check(tracking.Observe(0, 4, 1200, out _) is null,
            "a movement discontinuity above 25m cannot start a fall");
        tracking.ResetPosition();
        tracking.Observe(24 * 256, 4, 2000, out _);
        tracking.Observe(16 * 256, 4, 2100, out _);
        tracking.Observe(8 * 256, 4, 2200, out _);
        check(tracking.Observe(8 * 256, 4, 2300, out _) is not null, "a stop after two downward samples creates a landing candidate");
        tracking.Observe(null, 0x10, 2330, out _);
        check(tracking.Pending is null && tracking.SuppressesBackDeviceReport(2330),
            "flight invalidates a pending landing and ignores the raw fall report while supported");
        tracking.ResetPosition();
        tracking.Observe(24 * 256, 4, 3000, out _);
        tracking.Observe(23 * 256, 4, 8500, out _);
        tracking.Observe(8 * 256, 4, 8800, out _);
        tracking.Observe(8 * 256, 4, 8850, out _);
        check(tracking.Pending is { Meters: 16f, AfterExplosion: false },
            "a ledge height survives a long interval of movement heartbeats");

        tracking.TrackExplosionLaunch(14f, 10000);
        tracking.Observe(14 * 256 - 16, 4, 10005, out _);
        check(tracking.Observe(14 * 256 - 16, 4, 10040, out _) is null && tracking.IsExplosionFlight,
            "initial recoil does not trigger a landing");
        tracking.Observe(20 * 256, 4, 10300, out _);
        tracking.Observe(12 * 256, 4, 10500, out _);
        tracking.Observe(3 * 256, 4, 10700, out _);
        tracking.Observe(2 * 256 + 20, 4, 11050, out _);
        var blastLanding = tracking.Observe(2 * 256 + 20, 4, 11100, out _);
        check(blastLanding is { AfterExplosion: true } && MathF.Abs(blastLanding.Meters - (18f - 20f / 256f)) < .001f,
            "the position fallback uses the observed apex through the decelerating landing samples");

        var deviceLanding = new PracticeRoomManager.FallTracking();
        // 9511 C3 seq 25973–25976 puts the report after the first unflagged descent frame.
        deviceLanding.Observe(unchecked((short)0xff2b), 0x14, 20000, out _);
        deviceLanding.Observe(unchecked((short)0xfe7e), 0x14, 20033, out _);
        deviceLanding.Observe(unchecked((short)0xfdbe), 0x04, 20066, out _);
        var reportedDrop = BitConverter.ToSingle(Convert.FromHexString("BAAB5341"));
        deviceLanding.RememberBackDeviceLandingReport(reportedDrop, 20067);
        deviceLanding.Observe(unchecked((short)0xfd84), 0x05, 20099, out _);
        // The remaining trace keeps moving. Finish the replay with a stationary landing sample.
        var landing = deviceLanding.Observe(unchecked((short)0xfd84), 0x04, 20120, out _);
        check(landing is { AfterBackDevice: true } &&
            deviceLanding.CompleteLanding(landing, 20130) is { ReportedMeters: { } credited } && credited == reportedDrop &&
            PracticeRoomManager.CalculateFallDamage(credited) == 20,
            "an unflagged device landing may use a delayed CS113 once flight speed drops");
        tracking.GraceAfterServerMove(11200);
        check(tracking.Pending is null && tracking.ServerMoveUntil == 11600 && !tracking.IsExplosionFlight,
            "a server move invalidates the old falling trajectory");

        await Task.Delay(825);
        local.Clear();
        remote.Clear();
        await Position(24);
        var beforeHeartbeatLocal = local.Count(p => Opcode(p) == 110);
        var beforeHeartbeatRemote = remote.Count(p => Opcode(p) == 110);
        await Position(null);
        await enemyChannel.SendPacket110GameMovementAsync(new(fallUid, 1, 4, [0], DateTimeOffset.UtcNow));
        check(beforeHeartbeatLocal > 0 && beforeHeartbeatRemote > 0 &&
              local.Count(p => Opcode(p) == 110) == beforeHeartbeatLocal &&
              remote.Count(p => Opcode(p) == 110) == beforeHeartbeatRemote,
            "CS105 empty heartbeats stay local to the server and truncated SC110 frames never reach observers");
        await Task.Delay(30);
        await Position(16);
        await Task.Delay(30);
        await Position(8);
        await Task.Delay(30);
        await Position(8);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            while (!local.Any(p => Opcode(p) == 158 && p[2] == fallUid && BitConverter.ToInt32(p, 8) == 1800) &&
                   !timeout.IsCancellationRequested) await Task.Delay(15);
        }
        await Report(fallChannel, 16f);
        check(Health(fallUid) == 1800 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 &&
              remote.All(p => Opcode(p) == 110), "CS105 falls settle when updates stop and a late CS113 cannot duplicate the damage");

        await Task.Delay(610);
        local.Clear();
        remote.Clear();
        manager.TrySetGamePlayerHealth(room.RoomId, fallUid, 100, out _);
        await Report(fallChannel, 30f);
        await Report(fallChannel, 30f);
        check(Health(fallUid) == 0 && Health(enemyUid) == 2000 && remote.IsEmpty &&
              local.Single(p => Opcode(p) == 120)[9] == 1 &&
              local.Count(p => Opcode(p) == 155) == 7 && local.Count(p => Opcode(p) == 201) == 1 &&
              local.Count(p => Opcode(p) == 211) == 61 &&
              local.First(p => Opcode(p) == 211).SequenceEqual(new byte[] { 211, 0, 0, 0, 0, 0xa0, 0x40 }) &&
              local.All(p => Opcode(p) is not (121 or 184)) &&
              manager.GetGamePlayerScore(room.RoomId, faller.Character.Id).Deaths == 1 &&
              manager.GetGameTeamScore(room.RoomId) == default,
            "a lethal fall records a single self-death and sends the camera sequence only to the falling player");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while ((!HasRespawnVitals(local) || !HasRespawnVitals(remote)) && !timeout.IsCancellationRequested)
                await Task.Delay(25);
        }
        check(Health(fallUid) == 2000 && HasRespawnVitals(local) && HasRespawnVitals(remote),
            "normal respawn republishes HP with no shield immediately after 111 to both clients");
        bool HasRespawnVitals(IEnumerable<byte[]> packets)
        {
            var pair = packets.SkipWhile(p => Opcode(p) != 111 || p[2] != fallUid).Take(2).ToArray();
            return pair.Length == 2 && BitConverter.ToInt16(pair[0], 7) == 0 && Opcode(pair[1]) == 158 &&
                pair[1][2] == fallUid && BitConverter.ToInt32(pair[1], 4) == 2000 &&
                BitConverter.ToInt32(pair[1], 8) == 2000 && BitConverter.ToInt32(pair[1], 12) == 0;
        }
        var spawn = manager.GetBattleRoomSpawn(room.RoomId, faller.Character.Id)!.Value;
        var opponentSpawn = manager.GetBattleRoomSpawn(room.RoomId, observer.Character.Id)!.Value;
        var spawnFrame = local.Last(p => Opcode(p) == 111);
        var remoteSpawnFrame = remote.Last(p => Opcode(p) == 111);
        check((spawn.XRaw, spawn.YRaw, spawn.ZRaw) != (opponentSpawn.XRaw, opponentSpawn.YRaw, opponentSpawn.ZRaw) &&
            BitConverter.ToSingle(spawnFrame, 13) == spawn.XRaw / 256f &&
            BitConverter.ToSingle(spawnFrame, 17) == spawn.YRaw / 256f &&
            BitConverter.ToSingle(spawnFrame, 21) == spawn.ZRaw / 256f && spawnFrame.SequenceEqual(remoteSpawnFrame),
            "a stock map without AI uses separate team spawns and sends the same respawn position to both clients");
        await CheckNormalJumpAsync();
        // The jump test teleports via /set. Keep the scripted blast outside its 400ms landing grace.
        await Task.Delay(425);
        await CheckExplosionFallAsync();
        await CheckBackDeviceFallAsync();
        manager.UnregisterGameChannel(room.RoomId, fallChannel, out _);
        manager.UnregisterGameChannel(room.RoomId, enemyChannel, out _);

        async Task CheckExplosionFallAsync()
        {
            manager.UpdateGamePosition(room.RoomId, enemyUid, new(30 * 256, 0, 256, null, null, null, DateTimeOffset.UtcNow));
            if (!manager.TryGetExplosionOwner(room, fallChannel, fallUid, out var owner, out _))
                throw new InvalidOperationException("The explosion fall test requires a live shooter.");

            async Task Launch(BlastKind kind, int height = 0)
            {
                local.Clear();
                remote.Clear();
                manager.UpdateGamePosition(room.RoomId, fallUid, new(0, (short)(height * 256), 256, null, null, null, DateTimeOffset.UtcNow));
                var blast = new WeaponExplosion(kind, 1, new(.6f, height, 1), 5f, Vector3.UnitX, new Vector3(.6f, 0, 0), 0, false);
                var result = await manager.ApplyWeaponExplosionAsync(owner, fallChannel, blast, 100, default);
                if (!result.SelfPush || result.EnemyHits != 0 || !local.Any(p => Opcode(p) == 121))
                    throw new InvalidOperationException($"Expected a native {kind} self-launch without splash targets.");
            }

            await Launch(BlastKind.Grenade);
            await Report(fallChannel, 20f);
            check(Health(fallUid) == 2000 && local.All(p => Opcode(p) != 120),
                "a grenade blast causes no immediate self-damage from a queued landing report");
            await Task.Delay(325);
            await Report(fallChannel, 19.24f);
            await Report(fallChannel, 19.24f);
            check(Health(fallUid) == 1770 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1,
                "a 19.24m grenade landing is charged once despite arriving inside the former six-second immunity");

            await Task.Delay(620);
            manager.TrySetGamePlayerHealth(room.RoomId, fallUid, 2000, out _);
            await Launch(BlastKind.Rocket, height: 7);
            await Task.Delay(325);
            await Position(16);
            await Task.Delay(35);
            await Position(9);
            await Task.Delay(35);
            await Position(0);
            await Position(0);
            // 2026-12-08 at 16:25:20, CS113 reported a 25.51m fall after a cannon launch from a platform.
            await Report(fallChannel, 25.51f);
            await Report(fallChannel, 25.51f);
            await Task.Delay(130);
            check(Health(fallUid) == 1550 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 &&
                  remote.All(p => Opcode(p) == 110),
                "the cannon landing report wins over the pending position estimate and deals 450 HP once");

            await Task.Delay(620);
            manager.TrySetGamePlayerHealth(room.RoomId, fallUid, 2000, out _);
            await Launch(BlastKind.Launcher);
            await Task.Delay(325);
            await Report(fallChannel, 12.76f);
            check(Health(fallUid) == 2000 && local.All(p => Opcode(p) != 120),
                "an explosive launch that lands under the damage threshold only applies its original push");

            await Position(0, device: true);
            await Position(0);
            await Task.Delay(825);
            local.Clear();
            remote.Clear();
            await Report(fallChannel, 14.86f);
            await Report(fallChannel, 14.86f);
            check(Health(fallUid) == 1920 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 && remote.IsEmpty,
                "ending flight on level ground cannot suppress a later ordinary ledge fall report");
        }

        async Task CheckBackDeviceFallAsync()
        {
            await Task.Delay(825);
            manager.TrySetGamePlayerHealth(room.RoomId, fallUid, 2000, out _);
            local.Clear();
            remote.Clear();
            await Position(28, device: true);
            await Position(14, device: true);
            await Position(null, device: true);
            await Report(fallChannel, 14f);
            check(Health(fallUid) == 2000 && local.All(p => Opcode(p) != 120),
                "a glide down to 14m and an active-device fall report do not cause impact damage");

            foreach (var height in new[] { 13, 11, 8, 4, 0, 0, 0 })
            {
                await Task.Delay(35);
                await Position(height);
            }
            await Report(fallChannel, 28f);
            check(Health(fallUid) == 1950 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 &&
                  remote.All(p => Opcode(p) == 110),
                "a 14m free fall after device flight deals 50 damage once, only to the landing player");

            await Task.Delay(825);
            local.Clear();
            remote.Clear();
            await Position(24, device: true);
            await Task.Delay(35);
            await Position(16);
            await Task.Delay(35);
            await Position(8, device: true);
            foreach (var height in new[] { 7, 5, 2, 0, 0, 0 })
            {
                await Task.Delay(35);
                await Position(height);
            }
            await Report(fallChannel, 24f);
            check(Health(fallUid) == 1950 && Health(enemyUid) == 2000 && local.All(p => Opcode(p) != 120),
                "resuming flight cancels the old descent and an 8m drop stays safe even with an inflated client report");

            await Task.Delay(825);
            local.Clear();
            remote.Clear();
            // 9511 C3, seq 20611–20626. The fall report precedes the first unflagged position.
            foreach (var hex in new[] { "0E1665041C042D386AF38104", "0E1464049E032038", "0E146104F5021138",
                         "0E1460045B020438", "0E145D049101F537", "10145B04B500E637" })
            {
                await Task.Delay(33);
                await ReplayPosition(hex);
            }
            await Report(fallChannel, BitConverter.ToSingle(Convert.FromHexString("AC9B7441")));
            check(Health(fallUid) == 1950, "a late flagged descent report waits for landing coordinates");
            await ReplayPosition("0705125A045300DE37");
            await ReplayPosition("04050257045300D837");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                while (!local.Any(p => Opcode(p) == 158) && !timeout.IsCancellationRequested) await Task.Delay(15);
            }
            check(Health(fallUid) == 1860 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 &&
                remote.All(p => Opcode(p) == 110), "captured back-device landing uses the 15.288m report and deals 90 damage once");

            Task ReplayPosition(string hex) =>
                (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket105GameSyncAsync", Private)!
                    .Invoke(fallChannel, [new PacketReader(Convert.FromHexString(hex))])!;
        }

        async Task CheckNormalJumpAsync()
        {
            local.Clear();
            remote.Clear();
            var channelType = typeof(PracticeRoomChannelProtocol);
            var refresh = channelType.GetMethod("RefreshLocalCharacterCreateAsync", Private)!;
            var set = channelType.GetMethod("TryHandleSetCommandAsync", Private)!;
            var sync = channelType.GetMethod("HandlePacket105GameSyncAsync", Private)!;
            await (Task)refresh.Invoke(fallChannel, ["normal-jump-test"])!;
            var original = local.Single(p => Opcode(p) == 103);
            // The name and reserved string are length-prefixed. Air speed follows HP, walk and roll.
            var nameLength = BitConverter.ToInt32(original, 12);
            var airSpeedOffset = 51 + nameLength + BitConverter.ToInt32(original, 33 + nameLength);
            check(BitConverter.ToSingle(original, airSpeedOffset) == 10f &&
                  BitConverter.ToSingle(original, airSpeedOffset + 4) == 1.1f,
                "SC103 uses the retail air speed and gravity scaling for ordinary jumps");

            local.Clear();
            await (Task)set.Invoke(fallChannel, [(short)105, "/set jump 12"])!;
            var faster = local.Single(p => Opcode(p) == 103);
            var expected = (byte[])original.Clone();
            BitConverter.GetBytes(12f).CopyTo(expected, airSpeedOffset);
            check(faster.SequenceEqual(expected), "the legacy jump override changes only horizontal air speed");

            local.Clear();
            await (Task)set.Invoke(fallChannel, [(short)105, "/set jump2 5"])!;
            var jump2 = local.Single(p => Opcode(p) == 103);
            check(jump2.AsSpan(0, airSpeedOffset + 8).SequenceEqual(faster.AsSpan(0, airSpeedOffset + 8)) &&
                  !jump2.AsSpan(airSpeedOffset + 8).SequenceEqual(faster.AsSpan(airSpeedOffset + 8)),
                "jump2 changes the takeoff curve independently of the ordinary movement fields");

            local.Clear();
            await (Task)set.Invoke(fallChannel, [(short)105, "/set airspeed 10"])!;
            local.Clear();
            // 9511, connection C2, normal jump from seq 1919 through landing at 1952.
            // Strip the opcode to replay the exact CS105 payloads through the live packet handler.
            string[] jumpFrames =
            [
                "0E0E000068F4E5FFA603EAF269BC", "0907518AF4F6FFA003EAF25BBC", "0E04E4F44E008A03",
                "0D062EF58A007803EAF2F4BB", "100688F5C20064035FF36BB8", "1006E2F5E8005403A1F43EB3",
                "0E063DF6FB00480372F58FB0", "0407414BF6FD0043037CF577B0", "0E069FF6FB002203CAF507B0",
                "0E06E5F6EC0006030EF692AF", "0E063AF7C900E50235F66BAF", "10068EF79500C50279F63AAF",
                "050751ABF77F00BE0283F64EAF", "0E0605F83200B40201F7B9AF", "0E0650F8E6FFAB0285F76DB0",
                "0207525FF8E3FFA90293F78FB0"
            ];
            var expectedMoves = new List<byte[]>();
            var rawHeights = new List<short>();
            foreach (var hex in jumpFrames)
            {
                var payload = Convert.FromHexString(hex);
                expectedMoves.Add([110, 0, fallUid, .. payload]);
                await (Task)sync.Invoke(fallChannel, [new PacketReader(payload)])!;
                if (!manager.TryFindGamePlayerPositionByName(room.RoomId, faller.Character.Name, out var position))
                    throw new InvalidOperationException("The jump replay did not update the falling player's position.");
                rawHeights.Add(position.Position.YRaw);
            }

            check(local.Count == jumpFrames.Length && remote.Count == jumpFrames.Length &&
                  local.Zip(expectedMoves).All(pair => pair.First.SequenceEqual(pair.Second)) &&
                  remote.Zip(expectedMoves).All(pair => pair.First.SequenceEqual(pair.Second)),
                "ordinary jump CS105 samples echo and broadcast without coordinate or animation changes");
            check(rawHeights[0] == -27 && rawHeights.Max() == 253 && rawHeights[^1] == -29 &&
                  Health(fallUid) == 2000 && Health(enemyUid) == 2000,
                "the 1.094m jump replay updates authority positions and does not damage either player");
            local.Clear();
            remote.Clear();
        }

        (PracticeRoomChannelProtocol Channel, byte Uid, ConcurrentQueue<byte[]> Packets) Connect(
            PlayerStore.PlayerState player, byte team, short x)
        {
            var packets = new ConcurrentQueue<byte[]>();
            uint decode = 0;
            var channel = new PracticeRoomChannelProtocol(manager, store, packet =>
            {
                var bytes = packet.ToArray();
                XorNetworkCodec.DecodeInPlace(bytes, ref decode);
                packets.Enqueue(bytes);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "fall-test");
            var uid = manager.RegisterGameChannel(room.RoomId, channel, player.Character.Id, player.Character.Name);
            typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", Private)!.SetValue(channel, room);
            typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", Private)!.SetValue(channel, uid);
            typeof(PracticeRoomChannelProtocol).GetField("_currentCharacterId", Private)!.SetValue(channel, (long)player.Character.Id);
            manager.UpdateGamePlayerState(room.RoomId, uid, team, 2000);
            manager.UpdateGamePosition(room.RoomId, uid, new(x, 0, 256, null, null, null, DateTimeOffset.UtcNow));
            return (channel, uid, packets);
        }

        int Health(byte uid) => manager.TryGetGamePlayerHealth(room.RoomId, uid, out var health, out _) ? health : -1;

        static short Opcode(byte[] frame) => BitConverter.ToInt16(frame);

        static Task Report(PracticeRoomChannelProtocol channel, float meters) =>
            (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket113GameActionScalarAsync", Private)!
                .Invoke(channel, [new PacketReader(BitConverter.GetBytes(meters))])!;

        Task Position(int? height, bool device = false)
        {
            using var writer = new PacketWriter();
            writer.WriteByte(1);
            writer.WriteByte((byte)((height.HasValue ? 4 : 0) | (device ? 0x10 : 0)));
            if (height is { } y)
            {
                writer.WriteShort(0);
                writer.WriteShort((short)(y * 256));
                writer.WriteShort(256);
            }
            return (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket105GameSyncAsync", Private)!
                .Invoke(fallChannel, [new PacketReader(writer.ToBuffer().ToArray())])!;
        }
    }
}
