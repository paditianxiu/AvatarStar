using System.Collections.Concurrent;
using System.Net;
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
        manager.UnregisterGameChannel(room.RoomId, fallChannel, out _);
        manager.UnregisterGameChannel(room.RoomId, enemyChannel, out _);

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
