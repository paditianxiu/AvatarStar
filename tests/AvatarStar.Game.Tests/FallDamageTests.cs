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

        foreach (var meters in new[] { 0f, 7.99f, 12.65f, 12.76f, 200.01f, float.NaN, float.PositiveInfinity })
            await Report(fallChannel, meters);
        check(Health(fallUid) == 2000 && Health(enemyUid) == 2000 && remote.IsEmpty &&
              local.Count == 7 && local.All(p => Opcode(p) == 114), "safe and malformed fall reports only acknowledge the sender");

        local.Clear();
        await Task.WhenAll(Report(fallChannel, 14.86f), Report(fallChannel, 14.86f));
        var hurt = local.Single(p => Opcode(p) == 120);
        check(Health(fallUid) == 1920 && Health(enemyUid) == 2000 && remote.IsEmpty &&
              hurt.SequenceEqual(new byte[] { 120, 0, 0, 0, 0x43, 1, fallUid, 0, 0, 0, 0, 0x80, 0x07, 0, 0 }) &&
              local.Count(p => Opcode(p) == 158 && p[2] == fallUid && BitConverter.ToInt32(p, 8) == 1920) == 1 &&
              local.All(p => Opcode(p) is 114 or 120 or 158),
            "two 14.86m reports deal 80 damage once, and only the falling player receives SC120 and SC158");

        manager.ApplyProfessionShield(room.RoomId, enemyUid, 1, 0f);
        remote.Clear();
        await Report(enemyChannel, 20f);
        check(Health(enemyUid) == 2000 && remote.Select(Opcode).SequenceEqual(new short[] { 114, 158 }) &&
              manager.TryGetGameActorVitals(room.RoomId, enemyUid, out var shielded) && shielded.Shield == 160,
            "an independent fall can be absorbed by the shield and then emits only scoped vitals");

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
        check(tracking.Pending is null && tracking.DeviceUntil == 2730, "flight invalidates a pending landing and applies its grace window");
        tracking.SuppressKnockback(3000);
        tracking.Observe(22 * 256, 4, 3100, out _);
        tracking.Observe(11 * 256, 4, 3200, out _);
        tracking.Observe(0, 4, 3300, out _);
        check(tracking.Observe(0, 4, 3400, out _) is null && tracking.KnockbackUntil == 9000,
            "position samples during blast knockback cannot accumulate falling distance or extend its grace window");

        await Task.Delay(825);
        local.Clear();
        remote.Clear();
        await Position(24);
        await Task.Delay(30);
        await Position(16);
        await Task.Delay(30);
        await Position(8);
        await Task.Delay(30);
        await Position(8);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            while (!local.Any(p => Opcode(p) == 158) && !timeout.IsCancellationRequested) await Task.Delay(15);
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
            while ((!local.Any(p => Opcode(p) == 111) || !remote.Any(p => Opcode(p) == 111)) && !timeout.IsCancellationRequested)
                await Task.Delay(25);
        }
        check(Health(fallUid) == 2000 && local.Any(p => Opcode(p) == 111) && remote.Any(p => Opcode(p) == 111),
            "a lethal fall uses the normal respawn for both clients");
        await CheckNormalJumpAsync();
        await CheckCannonFallAsync();
        manager.UnregisterGameChannel(room.RoomId, fallChannel, out _);
        manager.UnregisterGameChannel(room.RoomId, enemyChannel, out _);

        async Task CheckCannonFallAsync()
        {
            manager.UpdateGamePosition(room.RoomId, enemyUid, new(30 * 256, 0, 256, null, null, null, DateTimeOffset.UtcNow));
            if (!manager.TryGetExplosionOwner(room, fallChannel, fallUid, out var owner, out _))
                throw new InvalidOperationException("The cannon fall test requires a live shooter.");

            async Task Launch(BlastKind kind)
            {
                local.Clear();
                remote.Clear();
                manager.UpdateGamePosition(room.RoomId, fallUid, new(0, 0, 256, null, null, null, DateTimeOffset.UtcNow));
                var blast = new WeaponExplosion(kind, 1, new(.6f, 0, 1), 5f, Vector3.UnitX, new Vector3(.6f, 0, 0), 0, false);
                var result = await manager.ApplyWeaponExplosionAsync(owner, fallChannel, blast, 100, default);
                if (!result.SelfPush || result.EnemyHits != 0 || !local.Any(p => Opcode(p) == 121))
                    throw new InvalidOperationException($"Expected a native {kind} self-launch without splash targets.");
            }

            await Launch(BlastKind.Grenade);
            await Report(fallChannel, 20f);
            check(Health(fallUid) == 2000 && local.All(p => Opcode(p) != 120),
                "grenade knockback still suppresses fall damage");

            await Launch(BlastKind.Rocket);
            await Position(16);
            await Task.Delay(35);
            await Position(8);
            await Task.Delay(35);
            await Position(0);
            check(Health(fallUid) == 2000 && local.All(p => Opcode(p) != 120),
                "rocket self-push and in-flight motion do not deal damage before landing");
            await Task.Delay(35);
            await Position(0);
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                while (!local.Any(p => Opcode(p) == 120) && !timeout.IsCancellationRequested) await Task.Delay(15);
            }
            await Report(fallChannel, 16f);
            check(Health(fallUid) == 1880 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 &&
                  remote.All(p => Opcode(p) == 110),
                "rocket fall tracking supersedes earlier grenade grace and deducts 120 once for a 16m landing");

            await Task.Delay(610);
            await Launch(BlastKind.Launcher);
            await Report(fallChannel, 10f);
            check(Health(fallUid) == 1880 && local.All(p => Opcode(p) != 120),
                "a low self-launch landing stays below the safe fall threshold");
            await Launch(BlastKind.Launcher);
            await Report(fallChannel, 20f);
            await Report(fallChannel, 20f);
            check(Health(fallUid) == 1620 && Health(enemyUid) == 2000 && local.Count(p => Opcode(p) == 120) == 1 && remote.IsEmpty,
                "the client's launcher landing report deducts 260 once and reaches only the shooter");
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
            manager.UpdateGamePlayerState(room.RoomId, uid, team, 2000);
            manager.UpdateGamePosition(room.RoomId, uid, new(x, 0, 256, null, null, null, DateTimeOffset.UtcNow));
            return (channel, uid, packets);
        }

        int Health(byte uid) => manager.TryGetGamePlayerHealth(room.RoomId, uid, out var health, out _) ? health : -1;

        static short Opcode(byte[] frame) => BitConverter.ToInt16(frame);

        static Task Report(PracticeRoomChannelProtocol channel, float meters) =>
            (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket113GameActionScalarAsync", Private)!
                .Invoke(channel, [new PacketReader(BitConverter.GetBytes(meters))])!;

        Task Position(int height)
        {
            using var writer = new PacketWriter();
            writer.WriteByte(1);
            writer.WriteByte(4);
            writer.WriteShort(0);
            writer.WriteShort((short)(height * 256));
            writer.WriteShort(256);
            return (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket105GameSyncAsync", Private)!
                .Invoke(fallChannel, [new PacketReader(writer.ToBuffer().ToArray())])!;
        }
    }
}
