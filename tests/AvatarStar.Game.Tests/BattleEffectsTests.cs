using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class BattleEffectsTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(20, "Assault", 2, config);
        var opponent = store.CreateCharacter(20, "Opponent", 1, config);
        var ally = store.CreateCharacter(20, "Ally", 1, config);
        Equip(2, 10, 20547, "grenade_49");
        Equip(3, 11, 20237, "rpg_21");
        var manager = new PracticeRoomManager();
        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "battle effects", "LEVEL53", false,
            "", 400022, 4, 16, 3, true, false, 0, false, 0, 30, 2, 0, 0, 0));
        room.RoomState = 2;
        room.TryUpsertMember(new(opponent.Character.Id, opponent.Character.Name, 30, 1, 0, 0, 0), out var enemyMember);
        enemyMember.SlotIndex = 9;
        room.TryUpsertMember(new(ally.Character.Id, ally.Character.Name, 30, 1, 0, 0, 0), out var allyMember);
        allyMember.SlotIndex = 2;
        var (source, uid, sent) = Join(player);
        var (enemyChannel, enemyUid, enemyPackets) = Join(opponent);
        var (_, allyUid, _) = Join(ally);
        SetPosition(uid, 0);
        SetPosition(enemyUid, 2);
        SetPosition(allyUid, 2);
        check(Health(uid) == 2300, "first spawn starts at its advertised maximum health");
        manager.TrySetGamePlayerHealth(room.RoomId, uid, 1777, out _);
        manager.UpdateGamePlayerState(room.RoomId, uid, 0, 2300);
        check(Health(uid) == 1777, "repeated player state update preserves current health");

        var beforeUnlearned = sent.Count(p => Opcode(p) == 160);
        foreach (byte slot in new byte[] { 4, 5, 6 })
            await Invoke(source, "HandlePacket136GameSkillActivateAsync", [slot]);
        check(sent.Count(p => Opcode(p) == 160) == beforeUnlearned, "unlearned skill slots cannot activate in combat");

        foreach (var skillId in new[] { 2, 11, 13 })
        {
            player.SetSkillLevel(skillId, 1);
            var item = player.GetGameLoadoutItems().Single(i => i.ItemType == 1 && i.SkillId == skillId);
            check(item.SkillLevel == 1, "learned active skill uses the invested level in the loadout");
            var before = sent.Count(p => Opcode(p) == 160);
            await Invoke(source, "HandlePacket136GameSkillActivateAsync", [item.Slot]);
            check(sent.Count(p => Opcode(p) == 160) == before + 1 &&
                sent.Last(p => Opcode(p) == 160)[3] == item.Slot && player.GetSkillLevel(skillId) == 1,
                "learned skill activates at the invested level");
        }

        await FireSlotThree();
        check(Health(enemyUid) == 2300 && enemyPackets.Any(p => Opcode(p) == 113),
            "rocket fire relays to peers and waits for impact");
        await ReportImpact(enemyChannel, uid, 3, -2);
        await ReportImpact(source, uid, 3, float.NaN);
        check(Health(enemyUid) == 2300, "peer or invalid projectile report cannot consume the blast");
        await ReportImpact(source, uid, 3, -2);
        var rocketHealth = Health(enemyUid);
        check(rocketHealth < 2300 && Health(uid) == 1777 && Health(allyUid) == 2300,
            "rocket splash damages enemies while allowing self push and excluding allied damage");
        var rocketPackets = sent.Where(p => Opcode(p) == 121).ToArray();
        check(rocketPackets.Length == 1 && rocketPackets[0] is { Length: 36 } hit &&
              hit[4] == 0x4E && hit[8] == 3 && hit[6] == uid && hit[7] == enemyUid && BitConverter.ToInt16(hit, 32) > 0 &&
              sent.Count(IsSelfPush) == 1 && sent.All(p => Opcode(p) != 184),
            "rocket sends a native damage and launch frame to the enemy actor and pure knockback for the shooter");
        await ReportImpact(source, uid, 3, -2);
        check(Health(enemyUid) == rocketHealth && sent.Count(p => Opcode(p) == 121) == 1 && sent.Count(IsSelfPush) == 1,
            "a repeated rocket impact cannot apply the same shot twice");

        // The victim is 5.75m from the reported center. The heart pillow's panel radius
        // is 6.5m, while the generic damageRadius field would give it only 5m.
        SetPosition(enemyUid, 15.75f);
        SetPosition(uid, 9);
        SetPosition(allyUid, 10);
        using var grenade = new PacketWriter();
        grenade.WriteByte(2);
        grenade.WriteFloat(0);
        grenade.WriteFloat(1);
        grenade.WriteFloat(0);
        grenade.WriteFloat(2);
        grenade.WriteFloat(-1);
        grenade.WriteFloat(0);
        grenade.WriteShort(123);
        grenade.WriteShort(456);
        var throwPayload = grenade.ToBuffer();
        var priorPackets = sent.Count;
        await Invoke(source, "HandlePacket112GameActionVectorAsync", throwPayload);
        var throwReplies = sent.Skip(priorPackets).ToArray();
        check(throwReplies.Select(Opcode).SequenceEqual(new short[] { 119, 117 }) &&
              throwReplies[0][2] == uid && throwReplies[0].AsSpan(3).SequenceEqual(throwPayload) &&
              enemyPackets.Any(p => p.SequenceEqual(throwReplies[0])), "grenade throw relays unchanged before reload acknowledgement");
        await ReportImpact(source, uid, 2, -10);
        check(Health(enemyUid) == rocketHealth, "grenade impact report waits for the fuse");
        for (var i = 0; i < 180 && !sent.Any(p => Opcode(p) == 121 && p[8] == 2); i++) await Task.Delay(50);
        var grenadeHits = sent.Where(p => Opcode(p) == 121 && p[8] == 2).ToArray();
        check(Health(enemyUid) < rocketHealth && Health(allyUid) == 2300 && Health(uid) == 1777 &&
              grenadeHits.Length == 1 && grenadeHits[0][7] == enemyUid && sent.Count(IsSelfPush) == 2,
            "grenade can launch its nearby thrower without damage and launches and hurts nearby enemies");
        for (var i = 0; i < 180 && !sent.Skip(priorPackets).Any(p => Opcode(p) == 175); i++) await Task.Delay(50);
        check(sent.Skip(priorPackets).Any(p => Opcode(p) == 175 && p[2] == 2), "delayed reload readies the thrown slot");
        // Switching slot three to a launcher exercises the manual detonation path. The
        // launcher sends the impact as a separate 114, sometimes with an unspecified slot.
        SetPosition(enemyUid, 2);
        Equip(3, 14, 20352, "grenadelauncher_01");
        await FireSlotThree();
        var beforeDetonation = sent.Count(p => Opcode(p) == 114);
        var beforeLauncherHealth = Health(enemyUid);
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1 && Health(enemyUid) == beforeLauncherHealth,
            "launcher right-click echoes while a shell is queued and waits for its impact report");
        await ReportImpact(source, uid, 0, -2);
        check(Health(enemyUid) < beforeLauncherHealth && sent.Count(p => Opcode(p) == 121 && p[8] == 3) == 2 && sent.Count(IsSelfPush) == 3,
            "launcher detonation with an unspecified slot consumes the one queued shell at its original slot");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1,
            "launcher right-click with no pending shell does not re-echo the detonation");
        manager.RemoveRoom(room.RoomId);

        async Task FireSlotThree()
        {
            using var shot = new PacketWriter();
            shot.WriteByte(0);
            for (var i = 0; i < 5; i++) shot.WriteShort(0);
            shot.WriteByte(3);
            for (var i = 0; i < 3; i++) shot.WriteFloat(0);
            await Invoke(source, "HandlePacket106GameActionPoseAsync", shot.ToBuffer());
        }

        void Equip(int slot, int subtype, int sid, string resource)
        {
            if (!player.TryGrantInventoryItem(2, subtype, 5, sid, resource, 1, 1, 1))
                throw new InvalidOperationException("Failed to prepare " + resource);
            var item = player.Storages[2].Values.Single(i => i.Pid == (player.NextPid - 1).ToString());
            if (!player.TrySetHotKeySlot(slot, item.Pid)) throw new InvalidOperationException("Failed to equip " + resource);
        }

        (PracticeRoomChannelProtocol Channel, byte Uid, ConcurrentQueue<byte[]> Packets) Join(PlayerStore.PlayerState state)
        {
            uint xor = 0;
            var packets = new ConcurrentQueue<byte[]>();
            var channel = new PracticeRoomChannelProtocol(manager, store, payload =>
            {
                var bytes = payload.ToArray();
                XorNetworkCodec.DecodeInPlace(bytes, ref xor);
                packets.Enqueue(bytes);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "battle-effects-test");
            var actorUid = manager.RegisterGameChannel(room.RoomId, channel, state.Character.Id, state.Character.Name);
            SetField(channel, "_currentGameRoom", room);
            SetField(channel, "_localGameUid", actorUid);
            SetField(channel, "_currentCharacterId", (long)state.Character.Id);
            manager.UpdateGamePlayerState(room.RoomId, actorUid, 0, 2300);
            return (channel, actorUid, packets);
        }

        void SetPosition(byte actorUid, float x) => manager.UpdateGamePosition(room.RoomId, actorUid,
            new((short)(x * 256), 0, 0, 0, 0, 0, DateTimeOffset.UtcNow));

        bool IsSelfPush(byte[] packet) => packet.Length == 16 && Opcode(packet) == 162 &&
            packet[6] == uid && packet[7] == uid && BitConverter.ToInt16(packet, 12) > 0;

        int Health(byte actorUid) => manager.TryGetGamePlayerHealth(room.RoomId, actorUid, out var hp, out _) ? hp : -1;
    }

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void SetField(PracticeRoomChannelProtocol channel, string name, object value) =>
        typeof(PracticeRoomChannelProtocol).GetField(name, PrivateInstance)!.SetValue(channel, value);

    private static Task Invoke(PracticeRoomChannelProtocol channel, string name, byte[] payload) =>
        (Task)typeof(PracticeRoomChannelProtocol).GetMethod(name, PrivateInstance)!.Invoke(channel, [new PacketReader(payload)])!;

    private static short Opcode(byte[] packet) => BitConverter.ToInt16(packet);

    private static async Task ReportImpact(PracticeRoomChannelProtocol channel, byte uid, byte slot, float displacementX)
    {
        using var writer = new PacketWriter();
        writer.WriteInt(uid);
        writer.WriteByte(slot);
        writer.WriteFloat(displacementX);
        writer.WriteFloat(0);
        writer.WriteFloat(0);
        writer.WriteByte(0);
        await Invoke(channel, "HandlePacket114GameProjectileNotifyAsync", writer.ToBuffer());
    }
}
