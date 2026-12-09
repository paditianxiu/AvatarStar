using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class ProfessionCaptureTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed record Actor(PracticeRoomChannelProtocol Channel, byte Uid, PlayerStore.PlayerState Character,
        ConcurrentQueue<byte[]> Frames);

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var heavy = store.CreateCharacter(30, "Shield", 1, config);
        var guardian = store.CreateCharacter(30, "Beacon1", 0, config);
        var otherGuardian = store.CreateCharacter(30, "Beacon2", 0, config);
        var enemy = store.CreateCharacter(30, "Enemy", 2, config);
        var biochemical = store.CreateCharacter(30, "Excite", 3, config);
        check(GameClient.ApplySkillAdjustments("1,1;4,2;", heavy) &&
              GameClient.ApplySkillAdjustments("6,3;14,4;0,2;", guardian) &&
              GameClient.ApplySkillAdjustments("14,4;", otherGuardian) &&
              GameClient.ApplySkillAdjustments("2,2;8,5;11,3;13,1;", enemy) &&
              GameClient.ApplySkillAdjustments("42,3;38,3;39,3;41,2;", biochemical),
            "all four professions enter the room with ranks acquired through the lobby upgrade path");
        var manager = new PracticeRoomManager();
        var room = manager.CreateOrReplaceRoom(new(heavy.Character.Id, heavy.Character.Name, "profession capture", "LEVEL53",
            false, "", 400022, 4, 16, 3, true, false, 0, false, 0, 30, 1, 0, 0, 0));
        room.RoomState = 2;
        var caster = Join(heavy, 0);
        var ally = Join(guardian, 2);
        var outOfRange = Join(otherGuardian, 3);
        var opponent = Join(enemy, 9);
        var excite = Join(biochemical, 10);
        Position(caster, 0, 0, 0);
        Position(ally, 3 * 256, 0, 0);
        Position(outOfRange, 20 * 256, 0, 0);
        Position(opponent, 2 * 256, 0, 0);
        Position(excite, 3 * 256, 0, 0);
        var shieldSlot = SkillSlot(caster, 1);
        await Dispatch(caster, [136, 0, shieldSlot]);
        check(Vitals(caster).Shield == 588 && Vitals(ally).Shield == 588 &&
              Vitals(outOfRange).Shield == 0 && Vitals(opponent).Shield == 0,
            "profession shield applies the caster's shield amount to nearby allies only");
        check(caster.Frames.Select(Opcode).SequenceEqual(new short[] { 160, 158, 162, 158, 162 }) &&
              caster.Frames.ElementAt(2).AsSpan(2, 9).SequenceEqual(new byte[] { 1, 0, 0x80, 0x0b, caster.Uid, caster.Uid, shieldSlot, 8, 0 }),
            "shield caster receives the capture's acknowledgement, vitals and local ability in order");
        check(ally.Frames.Select(Opcode).SequenceEqual(new short[] { 158, 162, 158, 162 }) &&
              ally.Frames.ElementAt(2).AsSpan(2, 2).SequenceEqual(new byte[] { ally.Uid, 0 }) &&
              BitConverter.ToUInt16(ally.Frames.ElementAt(2), 12) == 588 && BitConverter.ToUInt16(ally.Frames.ElementAt(2), 14) == 588 &&
              ally.Frames.Last().AsSpan(2, 8).SequenceEqual(new byte[] { 1, 0, 0x80, 3, caster.Uid, ally.Uid, 8, 0 }),
            "shield peer receives authoritative vitals followed by the 9511 targeted shield frame");

        var hasteSlot = SkillSlot(caster, 4);
        foreach (var actor in new[] { caster, ally, opponent }) actor.Frames.Clear();
        await Dispatch(caster, [136, 0, hasteSlot]);
        var haste = caster.Frames.Where(frame => Opcode(frame) == 162).ToArray();
        check(caster.Frames.First().SequenceEqual(new byte[] { 160, 0, caster.Uid, hasteSlot, 1, 0 }) &&
              haste.Length == 2 && haste[0].Length == 19 && haste[0][8] == hasteSlot &&
              haste[1].SequenceEqual(new byte[] { 162, 0, 1, 1, 0x80, 3, caster.Uid, ally.Uid, 9, 0, 0, 0, 0x80, 0x40, 0, 0, 0xA0, 0x40 }),
            "haste follows 9511 #459–462, selecting allies inside the radius and using level 2 duration");
        check(opponent.Frames.Count(frame => Opcode(frame) == 162) == 2 &&
              opponent.Frames.All(frame => Opcode(frame) != 162 || frame[7] != opponent.Uid),
            "enemy observers see haste on allies without receiving the buff");

        ally.Frames.Clear();
        var achillesSlot = SkillSlot(ally, 6);
        await Dispatch(ally, [136, 0, achillesSlot]);
        check(achillesSlot == 13 && ally.Frames.Select(Opcode).SequenceEqual(new short[] { 160, 162 }) &&
              ally.Frames.Last().AsSpan(6).SequenceEqual(new byte[] { ally.Uid, ally.Uid, achillesSlot, 13, 0 }),
            "guardian passive slot sends the captured Achilles Heel status");

        manager.TrySetGamePlayerHealth(room.RoomId, caster.Uid, 1000, out _);
        await Dispatch(ally, [136, 0, SkillSlot(ally, 0)]);
        check(Vitals(caster).Health == 1700, "lobby upgraded rank 2 battlefield heal restores 700 HP");

        opponent.Frames.Clear();
        await Dispatch(opponent, [136, 0, SkillSlot(opponent, 2)]);
        await Dispatch(opponent, [136, 0, SkillSlot(opponent, 13)]);
        check(opponent.Frames.All(frame => Opcode(frame) != 155), "arming trap preserves stealth");
        check(BitConverter.ToSingle(opponent.Frames.First(frame => Opcode(frame) == 162), 15) == 10f,
            "level 2 stealth uses the 10 metre detection radius");
        opponent.Frames.Clear();
        var sprintSlot = SkillSlot(opponent, 11);
        await Dispatch(opponent, [136, 0, sprintSlot]);
        check(opponent.Frames.Select(Opcode).SequenceEqual(new short[] { 155, 160, 162 }) && opponent.Frames.First()[6] == 15 &&
              opponent.Frames.Last().AsSpan(5).SequenceEqual(new byte[] { 0x1B, opponent.Uid, opponent.Uid, sprintSlot, 6, 3, 0, 0, 0, 0x40, 0x41 }),
            "sprint ends stealth and sends the 16-byte level-aware 9511 #1099 frame");

        excite.Frames.Clear();
        manager.TrySetGamePlayerHealth(room.RoomId, opponent.Uid, 1000, out _);
        manager.TrySetGamePlayerHealth(room.RoomId, excite.Uid, 1472, out _);
        var conductionSlot = SkillSlot(excite, 38);
        await Dispatch(excite, [136, 0, conductionSlot]);
        var conduction = excite.Frames.Single(frame => Opcode(frame) == 162 && frame.Length == 20);
        check(conduction[10] == 61 && BitConverter.ToInt32(conduction, 16) == 1242 &&
              Vitals(excite).Health == 1242 && Vitals(opponent).Health == 1266 &&
              opponent.Frames.Any(frame => IsRecoveryEffect(frame, excite.Uid, opponent.Uid, 62, 1266)),
            "rank 3 life conduction heals 116% of HP cost and sends the caster's real remaining HP");
        var framesAfterConduction = excite.Frames.Count;
        await Dispatch(excite, [136, 0, conductionSlot]);
        check(excite.Frames.Count == framesAfterConduction, "conduction cannot recast during its upgraded cooldown");
        excite.Frames.Clear();
        manager.TrySetGamePlayerHealth(room.RoomId, excite.Uid, 1472, out _);
        var exciteSlot = SkillSlot(excite, 42);
        await Dispatch(excite, [136, 0, exciteSlot]);
        var overreaction = excite.Frames.Where(frame => Opcode(frame) == 162).ToArray();
        check(overreaction.Length == 3 && overreaction.Select(frame => frame[8]).SequenceEqual(new byte[] { 67, 73, 68 }) &&
              overreaction[1].Length == 26 && BitConverter.ToUInt16(overreaction[1], 10) == 3818 &&
              BitConverter.ToSingle(overreaction[1], 14) == 8f && BitConverter.ToSingle(overreaction[1], 18) == 7f &&
              BitConverter.ToInt32(overreaction[1], 22) == 2990 && Vitals(excite).MaxHealth == 3818 && Vitals(excite).Health == 2990,
            "overreaction writes real boosted max and current HP in the 9511 #3585–3587 sequence");

        var firstCast = Convert.FromHexString("9800010628099d02a94bb006a5f92df4");
        var secondCast = Convert.FromHexString("98000106dc099902ab4ddc0180fc89f1");
        firstCast[3] = SkillSlot(ally, 14);
        secondCast[3] = SkillSlot(outOfRange, 14);
        await Dispatch(ally, [136, 0, firstCast[3]]);
        await Dispatch(outOfRange, [136, 0, secondCast[3]]);
        await Dispatch(ally, firstCast);
        await Dispatch(outOfRange, secondCast[..^1]);
        await Dispatch(outOfRange, secondCast);
        await Dispatch(outOfRange, secondCast);
        var devices = caster.Frames.Where(frame => Opcode(frame) == 185).ToArray();
        check(devices.Length == 2 && devices[0][4] == 1 && devices[1][4] == 2 &&
              devices[1].Length == 25 && devices[1][2] == outOfRange.Uid && devices[1][3] == 2 &&
              devices[1].AsSpan(5, 13).SequenceEqual(secondCast.AsSpan(3)) && BitConverter.ToInt32(devices[1], 18) == 6000,
            "two casters relay unique device IDs at the captured offset and only one valid release per activation");
        // SC185 #23348 and CS151 #23433 pair device 2 with a landing over 5 m from its cast point.
        var landing = Convert.FromHexString("9700022a0ae100654800000000");
        Position(caster, 0xa2a, 0xe1, 0x4865);
        Position(opponent, 0xa2a, 0xe1, 0x4865);
        Position(outOfRange, 0x9dc, 0x299, 0x4dab);
        foreach (var actor in new[] { caster, opponent, outOfRange })
            manager.TrySetGamePlayerHealth(room.RoomId, actor.Uid, 1000, out _);
        await Dispatch(outOfRange, [151, 0, 1, ..landing[3..]]);
        await Dispatch(ally, Convert.FromHexString("9700017808c200c94600000000"));
        await Dispatch(outOfRange, landing);
        await Dispatch(outOfRange, [151, 0, 2, ..new byte[10]]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!caster.Frames.Any(frame => IsBeaconHeal(frame) && BitConverter.ToInt32(frame, 12) == 1600) &&
               !timeout.IsCancellationRequested) await Task.Delay(25);
        check(Vitals(caster).Health == 1600 && Vitals(opponent).Health == 1000 && Vitals(outOfRange).Health == 1000 &&
              caster.Frames.Any(frame => IsBeaconHeal(frame) && frame[6] == ally.Uid) &&
              caster.Frames.Any(frame => IsBeaconHeal(frame) && frame[6] == outOfRange.Uid),
            "both beacon pulses use their numbered landing points, exclude enemies and leave the distant caster unhealed");
        using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        while (!excite.Frames.Any(frame => Opcode(frame) == 162 && frame.Length == 26 && frame[8] == 73 &&
                   BitConverter.ToSingle(frame, 14) == 0f) && !expiry.IsCancellationRequested) await Task.Delay(50);
        check(Vitals(excite).MaxHealth == 2300 && Vitals(excite).Health == 2300 &&
              excite.Frames.Any(frame => Opcode(frame) == 162 && frame.Length == 26 && frame[8] == 73 &&
                  BitConverter.ToUInt16(frame, 10) == 2300 && BitConverter.ToSingle(frame, 14) == 0f),
            "overreaction expires back to base max HP and publishes the reset frame");
        var shieldExpireAt = Environment.TickCount64 + 3000;
        while (!ally.Frames.Any(IsAllyShieldClose) && Environment.TickCount64 < shieldExpireAt)
            await Task.Delay(25);
        check(ally.Frames.Any(IsAllyShieldClose) && Vitals(ally).Shield == 0 && Vitals(ally).MaxShield == 0,
            "shield expiry removes the icon and the empty shield bar together");
        // Use the same poison proc as weapon damage, with a fixed successful roll.
        manager.TrySetGamePlayerHealth(room.RoomId, ally.Uid, 2000, out _);
        manager.TrySetGamePlayerHealth(room.RoomId, outOfRange.Uid, 2000, out _);
        var runtimes = (Dictionary<int, Dictionary<byte, PracticeRoomManager.GamePlayerRuntime>>)
            typeof(PracticeRoomManager).GetField("_gamePlayersByRoomId", Private)!.GetValue(manager)!;
        var gate = typeof(PracticeRoomManager).GetField("_lock", Private)!.GetValue(manager)!;
        var applyPoison = typeof(PracticeRoomManager).GetMethod("ApplyProfessionWeaponPoisonNoLock", BindingFlags.Static | BindingFlags.NonPublic)!;
        var batch = new PracticeRoomManager.SamuraiCombatBatch { Generation = room.Scores.Generation };
        bool ignoredHandGrenade;
        bool retainedTick;
        lock (gate)
        {
            var actors = runtimes[room.RoomId];
            var now = Environment.TickCount64;
            var weapon = new PracticeRoomManager.GameDamageHitRule(false, false, 0, 0, 0, 0, false, WeaponSubtype: 10);
            applyPoison.Invoke(null, [actors[excite.Uid], actors[outOfRange.Uid], weapon, 0, batch, now]);
            ignoredHandGrenade = actors[outOfRange.Uid].Profession.Poison is null;
            applyPoison.Invoke(null, [actors[excite.Uid], actors[outOfRange.Uid], weapon with { WeaponSubtype = 14 }, 0, batch, now]);
            weapon = weapon with { WeaponSubtype = 9, Knife = true };
            var poisoned = actors[ally.Uid];
            applyPoison.Invoke(null, [actors[opponent.Uid], poisoned, weapon, 0, batch, now]);
            var first = poisoned.Profession.Poison!;
            applyPoison.Invoke(null, [actors[opponent.Uid], poisoned, weapon, 0, batch, now + 250]);
            retainedTick = poisoned.Profession.Poison!.NextTick == first.NextTick && batch.StatusEffects.Count == 2;
            poisoned.Profession.Poison = first with { TicksLeft = 1 };
        }
        await manager.BroadcastSamuraiCombatAsync(room.RoomId, batch);
        check(ignoredHandGrenade && retainedTick && ally.Frames.Any(frame => IsPoisonStatus(frame, ally.Uid, 162)) &&
              outOfRange.Frames.Any(frame => IsPoisonStatus(frame, outOfRange.Uid, 162)) &&
              opponent.Frames.All(frame => !IsPoisonStatus(frame, opponent.Uid, 162)),
            "knife and grenade launcher open poison on the victim only, without applying from hand grenades or delaying a refreshed tick");
        var poisonDeadline = Environment.TickCount64 + 4000;
        while ((!ally.Frames.Any(frame => IsStatusClose(frame, ally.Uid, 7)) || Vitals(outOfRange).Health == 2000) &&
               Environment.TickCount64 < poisonDeadline) await Task.Delay(25);
        check(Vitals(ally).Health == 1740 && Vitals(outOfRange).Health == 1860 &&
              ally.Frames.Any(frame => IsStatusClose(frame, ally.Uid, 7)),
            "the scheduled poison tick subtracts skill-rank damage and the final tick closes the poisoned icon");
        var markBatch = new PracticeRoomManager.SamuraiCombatBatch { Generation = room.Scores.Generation };
        manager.TrySetGamePlayerHealth(room.RoomId, excite.Uid, 1000, out _);
        var applyPuppet = typeof(PracticeRoomManager).GetMethod("ApplyLifePuppetNoLock", BindingFlags.Static | BindingFlags.NonPublic)!;
        lock (gate)
        {
            var actors = runtimes[room.RoomId];
            applyPuppet.Invoke(null, [actors[excite.Uid], actors[ally.Uid], 0, markBatch, Environment.TickCount64]);
        }
        await manager.BroadcastSamuraiCombatAsync(room.RoomId, markBatch);
        var markedHit = await manager.BroadcastGameDamageAsync(room.RoomId, opponent.Channel, opponent.Uid, 200, clientTargetUid: ally.Uid);
        check(markedHit.Damage == 200 && Vitals(excite).Health == 1040 &&
            ally.Frames.Any(frame => frame.Length == 14 && Opcode(frame) == 162 &&
                frame[6] == excite.Uid && frame[7] == ally.Uid && frame[8] == 66 && BitConverter.ToSingle(frame, 10) == 10f),
            "rank three life puppet opens the captured target effect and returns 20 percent of HP lost to its caster");
        lock (gate)
        {
            var state = runtimes[room.RoomId][ally.Uid].Profession;
            state.LifePuppet = state.LifePuppet! with { EndsAt = Environment.TickCount64 };
        }
        var markDeadline = Environment.TickCount64 + 2000;
        while (!ally.Frames.Any(frame => IsStatusClose(frame, ally.Uid, 66)) && Environment.TickCount64 < markDeadline)
            await Task.Delay(25);
        await manager.BroadcastGameDamageAsync(room.RoomId, opponent.Channel, opponent.Uid, 200, clientTargetUid: ally.Uid);
        check(ally.Frames.Any(frame => IsStatusClose(frame, ally.Uid, 66)) && Vitals(excite).Health == 1040,
            "the expired puppet closes the victim's status and stops returning health");
        var healSlot = SkillSlot(ally, 0);
        int HealAcks() => ally.Frames.Count(frame => Opcode(frame) == 160 && frame[2] == ally.Uid && frame[3] == healSlot);
        var healAcks = HealAcks();
        await Dispatch(ally, [136, 0, healSlot]);
        check(healAcks == HealAcks() && await manager.RespawnGamePlayerAsync(room.RoomId, ally.Uid, "alive-test") == 0,
            "an alive actor cannot clear the profession cooldown through the respawn entry point");
        var lethal = await manager.BroadcastGameDamageAsync(room.RoomId, opponent.Channel, opponent.Uid, 3000, clientTargetUid: ally.Uid);
        manager.ConfigureBattlePlayer(room.RoomId, ally.Uid, 0, ally.Character);
        check(Vitals(ally).Health == 0, "refreshing actor attributes while dead does not bypass the normal respawn");
        ally.Frames.Clear();
        opponent.Frames.Clear();
        check(lethal.Killed && await manager.RespawnGamePlayerAsync(room.RoomId, ally.Uid, "skill-respawn-test") > 0 &&
              ally.Frames.Any(IsRestoredPassive) && opponent.Frames.Any(IsRestoredPassive),
            "respawn restores the learned guardian passive icon for the owner and observers");
        await Dispatch(ally, [136, 0, healSlot]);
        check(HealAcks() == 1, "the same profession skill can be cast immediately after respawn");
        manager.RemoveRoom(room.RoomId);

        bool IsRestoredPassive(byte[] frame) =>
            frame.SequenceEqual(new byte[] { 162, 0, 1, 0, 0, 3, ally.Uid, ally.Uid, 13, 0 });

        static bool IsPoisonStatus(byte[] frame, byte uid, byte opcode) =>
            frame.SequenceEqual(new byte[] { opcode, 0, 1, 0, 0, 3, uid, uid, 7, 0 });

        bool IsBeaconHeal(byte[] frame) => frame.Length == 16 &&
            IsRecoveryEffect(frame, frame[6], caster.Uid, 1, BitConverter.ToInt32(frame, 12));

        bool IsAllyShieldClose(byte[] frame) => IsStatusClose(frame, ally.Uid, 8);

        static bool IsStatusClose(byte[] frame, byte uid, byte id) =>
            frame.SequenceEqual(new byte[] { 155, 0, uid, 0, 0, 0, id, 0 });

        static bool IsRecoveryEffect(byte[] frame, byte sourceUid, byte targetUid, byte buff, int health) =>
            frame.Length == 16 && Opcode(frame) == 162 &&
            frame.AsSpan(2, 10).SequenceEqual(new byte[] { 1, 0x10, 2, 3, sourceUid, targetUid, 0, 0, buff, 0 }) &&
            BitConverter.ToInt32(frame, 12) == health;

        Actor Join(PlayerStore.PlayerState player, byte slot)
        {
            if (player != heavy)
            {
                room.TryUpsertMember(new(player.Character.Id, player.Character.Name, 30, player.Character.Occupation, 0, 0, 0), out var member);
                member.SlotIndex = slot;
            }
            var frames = new ConcurrentQueue<byte[]>();
            uint xor = 0;
            var channel = new PracticeRoomChannelProtocol(manager, store, payload =>
            {
                var frame = payload.ToArray();
                XorNetworkCodec.DecodeInPlace(frame, ref xor);
                frames.Enqueue(frame);
                return Task.CompletedTask;
            }, IPAddress.Loopback, "profession-capture-test");
            var uid = manager.RegisterGameChannel(room.RoomId, channel, player.Character.Id, player.Character.Name);
            Set("_currentGameRoom", room);
            Set("_localGameUid", uid);
            Set("_currentCharacterId", (long)player.Character.Id);
            var state = typeof(PracticeRoomChannelProtocol).GetField("_state", Private)!;
            state.SetValue(channel, Enum.Parse(state.FieldType, "InGame"));
            manager.UpdateGamePlayerState(room.RoomId, uid, 0, player == heavy ? 2800 : 2300);
            manager.ConfigureProfessionSkills(room.RoomId, uid, player);
            return new Actor(channel, uid, player, frames);

            void Set(string field, object value) => typeof(PracticeRoomChannelProtocol).GetField(field, Private)!.SetValue(channel, value);
        }

        void Position(Actor actor, short x, short y, short z) => manager.UpdateGamePosition(room.RoomId, actor.Uid,
            new(x, y, z, 0, 0, 0, DateTimeOffset.UtcNow));

        PracticeRoomManager.GameActorVitals Vitals(Actor actor) =>
            manager.TryGetGameActorVitals(room.RoomId, actor.Uid, out var vitals) ? vitals : throw new InvalidOperationException();
    }

    private static short Opcode(byte[] frame) => BitConverter.ToInt16(frame);
    private static byte SkillSlot(Actor actor, int id) => actor.Character.GetGameLoadoutItems()
        .Single(item => item.ItemType == 1 && item.SkillId == id).Slot;
    private static Task Dispatch(Actor actor, byte[] payload) => (Task)typeof(PracticeRoomChannelProtocol)
        .GetMethod("HandleDecodedAsync", Private)!.Invoke(actor.Channel, [new PacketReader(payload)])!;
}
