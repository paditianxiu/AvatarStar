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
        var (_, allyUid, allyPackets) = Join(ally);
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

        var beforeRocketPackets = sent.Count;
        await FireSlotThree();
        check(Health(enemyUid) == 2300 && enemyPackets.Any(p => Opcode(p) == 113),
            "rocket fire relays to peers and waits for impact");
        await ReportImpact(enemyChannel, uid, 3, -2);
        await ReportImpact(source, uid, 3, float.NaN);
        check(Health(enemyUid) == 2300, "peer or invalid projectile report cannot consume the blast");
        await ReportImpact(source, uid, 3, -2);
        var rocketPackets = sent.Skip(beforeRocketPackets).ToArray();
        var selfLaunch = rocketPackets.Single(p => IsBlastFor(p, uid, 3));
        var enemyHit = enemyPackets.Single(p => IsBlastFor(p, enemyUid, 3));
        var allyLaunch = allyPackets.Single(p => IsBlastFor(p, allyUid, 3));
        var rocketHealth = Health(enemyUid);
        check(rocketHealth < 2300 && Health(uid) == 1777 && Health(allyUid) == 2300,
            "rocket splash damages enemies while preserving the shooter and ally health");
        check(selfLaunch[6] == uid && BitConverter.ToInt32(selfLaunch, 20) == 1777 &&
              selfLaunch.AsSpan(9, 11).SequenceEqual(new byte[11]) &&
              BitConverter.ToInt16(selfLaunch, 24) == -512 && BitConverter.ToInt16(selfLaunch, 26) == 0 &&
              BitConverter.ToInt16(selfLaunch, 32) >= 8 * 256,
            "close self-blast writes unchanged health and distinct report and launch vectors to a nonlethal native frame");
        check(allyLaunch[6] == uid && BitConverter.ToInt32(allyLaunch, 20) == 2300 &&
              BitConverter.ToInt16(allyLaunch, 32) > 0 && !rocketPackets.Any(p => IsBlastFor(p, allyUid, 3)),
            "ally receives the push-only frame without sending a hit for that ally to the shooter");
        check(enemyHit[6] == uid && BitConverter.ToInt32(enemyHit, 20) == rocketHealth &&
              BitConverter.ToInt16(enemyHit, 24) == -512 && BitConverter.ToInt16(enemyHit, 32) > 0,
            "enemy receives its single damage frame with the report and the calculated launch vector");
        check(rocketPackets.SkipWhile(p => p != selfLaunch).Skip(1).First() is { Length: 16 } hp &&
              Opcode(hp) == 158 && hp[2] == uid && BitConverter.ToInt32(hp, 4) == 2300 &&
              BitConverter.ToInt32(hp, 8) == 1777 && rocketPackets.All(p => Opcode(p) is not (110 or 162 or 184)),
            "self launch immediately restores authoritative health without synthetic motion or a skill effect");
        await ReportImpact(source, uid, 3, -2);
        check(Health(enemyUid) == rocketHealth && ExplosiveHits(3) == 1 && sent.Count(p => IsBlastFor(p, uid, 3)) == 1,
            "a repeated rocket impact cannot damage or launch twice");

        await SyncMovement(source, 1);
        check(sent.Last(p => Opcode(p) == 110 && p[2] == uid && p[3] == 1) is { Length: 11 } grounded &&
              BitConverter.ToInt16(grounded, 7) == 0, "native launch leaves the client's actual movement coordinates untouched");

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
        grenade.WriteFloat(-5);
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
        await Task.Delay(450);
        await SyncMovement(source, 2, x: 9);
        check(Health(enemyUid) == rocketHealth && !sent.Skip(priorPackets).Any(p => Opcode(p) == 121),
            "predicted grenade landing does not deal damage or launch the thrower before the client explosion");
        await ReportImpact(source, uid, 2, -10);
        await SyncMovement(source, 3, x: 9);
        var grenadePackets = sent.Skip(priorPackets).ToArray();
        check(Health(enemyUid) < rocketHealth && Health(allyUid) == 2300 && Health(uid) == 1777 &&
              ExplosiveHits(2) == 1 &&
              grenadePackets.Single(p => IsBlastFor(p, uid, 2)) is { } grenadeLaunch &&
              BitConverter.ToInt16(grenadeLaunch, 32) >= 8 * 256 && grenadePackets.All(p => Opcode(p) != 162),
            "grenade launches its nearby thrower only after the report and damages the enemy without a skill effect");
        for (var i = 0; i < 180 && !sent.Skip(priorPackets).Any(p => Opcode(p) == 175); i++) await Task.Delay(50);
        check(sent.Skip(priorPackets).Any(p => Opcode(p) == 175 && p[2] == 2), "delayed reload readies the thrown slot");
        // Switching slot three to a launcher exercises the manual detonation path. The
        // launcher sends the impact as a separate 114, sometimes with an unspecified slot.
        SetPosition(enemyUid, 2);
        Equip(3, 14, 20352, "grenadelauncher_01");
        var beforeDetonation = sent.Count(p => Opcode(p) == 114);
        var beforeLauncherHealth = Health(enemyUid);
        var beforeLauncherPackets = sent.Count;
        await FireSlotThree();
        await Task.Delay(850);
        await SyncMovement(source, 4);
        check(Health(enemyUid) == beforeLauncherHealth && !sent.Skip(beforeLauncherPackets).Any(p => Opcode(p) == 121),
            "launcher shell stays queued beyond flight time and awaits the player or the client fuse");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1 && Health(enemyUid) == beforeLauncherHealth &&
            !sent.Skip(beforeLauncherPackets).Any(p => Opcode(p) == 121),
            "launcher right-click echoes while a shell is queued and waits for its impact report");
        await ReportImpact(source, uid, 0, -2);
        await SyncMovement(source, 5);
        check(Health(enemyUid) < beforeLauncherHealth && ExplosiveHits(3) == 2 &&
            sent.Skip(beforeLauncherPackets).Single(p => IsBlastFor(p, uid, 3)) is { } launcherLaunch &&
            BitConverter.ToInt16(launcherLaunch, 32) > 0,
            "launcher detonation with an unspecified slot consumes the one queued shell at its original slot");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1,
            "launcher right-click with no pending shell does not re-echo the detonation");
        var beforeZeroReport = sent.Count;
        var beforeZeroHits = ExplosiveHits(3);
        await FireSlotThree();
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [3]);
        await ReportImpact(source, uid, 3, -.1f);
        await SyncMovement(source, 6);
        check(!sent.Skip(beforeZeroReport).Any(p => IsBlastFor(p, uid, 3)) && Health(uid) == 1777 &&
            ExplosiveHits(3) == beforeZeroHits + 1,
            "launcher 114 under 0.3m suppresses self push without suppressing splash");

        // Put the shot and actors outside the map geometry for the fallback and attachment cases.
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(uid, 100);
        SetPosition(enemyUid, 103, 0, 1.5f);
        SetPosition(allyUid, 103, 0, 3.5f);
        var queuedShellHits = ExplosiveHits(3);
        var peerEchoes = enemyPackets.Count(p => Opcode(p) == 114 && p.Length == 6);
        await FireSlotThree(x: 100, directionX: 1f);
        await FireSlotThree(x: 100, directionX: 1f);
        await Task.Delay(160);
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await WaitForAsync(() => ExplosiveHits(3) > queuedShellHits);
        await ReportImpact(source, uid, 3, -3f);
        check(ExplosiveHits(3) == queuedShellHits + 1 &&
            enemyPackets.Count(p => Opcode(p) == 114 && p.Length == 6) == peerEchoes + 1,
            "one click echoes to the room and one launcher shell detonates without a report; a late report leaves the next shell queued");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await ReportImpact(source, uid, 0, -3f);
        check(ExplosiveHits(3) == queuedShellHits + 2,
            "a second click detonates the next shell and accepts its slotless impact report");

        Equip(3, 11, 20237, "rpg_21");
        var beforeFallback = ExplosiveHits(3);
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(uid, 100);
        SetPosition(enemyUid, 103, 0, 1.5f);
        SetPosition(allyUid, 103, 0, 3.5f);
        var beforeFallbackPackets = sent.Count;
        await FireSlotThree(x: 100, y: 0f, directionX: 1f);
        await WaitForAsync(() => ExplosiveHits(3) > beforeFallback);
        await SyncMovement(source, 7, x: 100);
        check(ExplosiveHits(3) == beforeFallback + 1 && !sent.Skip(beforeFallbackPackets).Any(p => IsBlastFor(p, uid, 3)),
            "an unreported rocket resolves at the short fallback point without pushing its shooter");
        await ReportImpact(source, uid, 3, -3f);
        check(ExplosiveHits(3) == beforeFallback + 1, "a rocket impact report after the fallback cannot deal damage twice");

        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 108);
        SetPosition(allyUid, 120);
        Equip(3, 12, 20152, "bow_01");
        var beforeBow = ExplosiveHits(3);
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        SetPosition(enemyUid, 116);
        await WaitForAsync(() => ExplosiveHits(3) > beforeBow);
        check(ExplosiveHits(3) == beforeBow + 1 && Health(enemyUid) < 2300,
            "bow attaches to its ray target and still hits after the target moves out of the launch radius");

        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 106);
        SetPosition(allyUid, 106, 0f, .5f);
        Equip(3, 16, 20386, "crossbow_01");
        var beforeCrossbow = ExplosiveHits(3);
        var allyPushes = allyPackets.Count(p => IsBlastFor(p, allyUid, 3));
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        await WaitForAsync(() => ExplosiveHits(3) > beforeCrossbow);
        check(ExplosiveHits(3) == beforeCrossbow + 1 && Health(enemyUid) < 2300 &&
            allyPackets.Count(p => IsBlastFor(p, allyUid, 3)) == allyPushes, "zero-radius crossbow damages only its attached target");

        Equip(3, 11, 20237, "rpg_21");
        manager.ApplyProfessionShield(room.RoomId, uid, 1, 0f);
        manager.TryGetGameActorVitals(room.RoomId, uid, out var shieldBefore);
        var beforeShieldBlast = sent.Count;
        await FireSlotThree(x: 100, directionX: 1f);
        await ReportImpact(source, uid, 3, -.5f);
        var shieldFrames = sent.Skip(beforeShieldBlast).Where(p => Opcode(p) is 121 or 158 or 162).ToArray();
        manager.TryGetGameActorVitals(room.RoomId, uid, out var shieldAfter);
        check(shieldBefore.Shield > 0 && shieldAfter.Shield == shieldBefore.Shield && shieldAfter.Health == shieldBefore.Health &&
            shieldFrames.Select(Opcode).SequenceEqual(new short[] { 121, 158, 162 }) &&
            BitConverter.ToUInt16(shieldFrames[0], 10) == shieldAfter.Shield &&
            BitConverter.ToUInt16(shieldFrames[1], 12) == shieldAfter.MaxShield &&
            BitConverter.ToUInt16(shieldFrames[1], 14) == shieldAfter.Shield &&
            shieldFrames[2].Length == 14 && shieldFrames[2][8] == 8 &&
            BitConverter.ToSingle(shieldFrames[2], 10) > 0f && BitConverter.ToSingle(shieldFrames[2], 10) <= shieldBefore.ShieldSeconds,
            "self-blast preserves the active shield and resends its bar and effect using its remaining duration");
        manager.RemoveRoom(room.RoomId);

        async Task FireSlotThree(float x = 0f, float y = 0f, float directionX = 0f)
        {
            using var shot = new PacketWriter();
            shot.WriteByte(0);
            shot.WriteShort((short)(x * 256));
            shot.WriteShort((short)(y * 256));
            for (var i = 0; i < 3; i++) shot.WriteShort(0);
            shot.WriteByte(3);
            shot.WriteFloat(directionX);
            shot.WriteFloat(0);
            shot.WriteFloat(0);
            await Invoke(source, "HandlePacket106GameActionPoseAsync", shot.ToBuffer());
        }

        int ExplosiveHits(int slot) => sent.Count(p => IsBlastFor(p, enemyUid, slot));

        static async Task WaitForAsync(Func<bool> received)
        {
            for (var i = 0; i < 120 && !received(); i++) await Task.Delay(25);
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

        void SetPosition(byte actorUid, float x, float y = 0f, float z = 0f) => manager.UpdateGamePosition(room.RoomId, actorUid,
            new((short)(x * 256), (short)(y * 256), (short)(z * 256), 0, 0, 0, DateTimeOffset.UtcNow));

        static Task SyncMovement(PracticeRoomChannelProtocol channel, byte tick, float x = 0f)
        {
            using var movement = new PacketWriter();
            movement.WriteByte(tick);
            movement.WriteByte(0x04);
            movement.WriteShort((short)(x * 256));
            movement.WriteShort(0);
            movement.WriteShort(0);
            return Invoke(channel, "HandlePacket105GameSyncAsync", movement.ToBuffer());
        }

        static bool IsBlastFor(byte[] packet, byte targetUid, int slot) =>
            packet.Length == 36 && Opcode(packet) == 121 && packet[4] == 0x4E &&
            packet[7] == targetUid && packet[8] == slot;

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
