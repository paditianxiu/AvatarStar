using System.Collections.Concurrent;
using System.Net;
using System.Numerics;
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

        CheckFirstShotEquipment();

        var groundRocket = new WeaponExplosion(BlastKind.Rocket, 3, Vector3.Zero, 5f,
            Vector3.UnitX, null, 0, false);
        var close = groundRocket.ResolvePush(null, Vector3.Zero, new(.75f, 0, 0), .75f, 1f,
            self: true, enemy: false, out _);
        var farther = groundRocket.ResolvePush(null, Vector3.Zero, new(2.5f, 0, 0), 2.5f, 1f,
            self: true, enemy: false, out _);
        var closeRise = close.Y * close.Y / (2 * WeaponExplosion.CharacterGravity);
        check(close.Y is >= 8f and <= 13f && closeRise <= 5f && farther.Y > 0f && farther.Y < close.Y,
            "rocket self-launch caps final point-blank vertical velocity and loses lift with distance");
        var overhead = groundRocket.ResolvePush(null, new(0, 1.9f, 0), new(1, 0, 0), 1f, 1f,
            self: false, enemy: true, out _);
        var ground = groundRocket.ResolvePush(null, Vector3.Zero, new(1, 0, 0), 1f, 1f,
            self: false, enemy: true, out _);
        check(ground.Y > overhead.Y && ground.X < overhead.X,
            "rocket blast height trades horizontal impulse for lift independently of the damage falloff");

        var beforeRocketPackets = sent.Count;
        await FireSlotThree();
        check(Health(enemyUid) == 2300 && enemyPackets.Any(p => Opcode(p) == 113),
            "rocket fire relays to peers and waits for impact");
        await ReportImpact(enemyChannel, uid, 3, -2);
        await ReportImpact(source, uid, 3, float.NaN);
        await ReportImpact(source, uid, 3, 0);
        check(Health(enemyUid) == 2300, "peer, invalid or zero rocket impact report cannot consume the blast");
        await Task.Delay(65); // 2m at the recorded rocket speed, allowing muzzle and capture jitter.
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
        for (var i = 0; i < 180 && !sent.Skip(priorPackets).Any(p => Opcode(p) == 175 && p[2] == 2); i++) await Task.Delay(50);
        check(sent.Skip(priorPackets).Any(p => Opcode(p) == 175 && p[2] == 2), "delayed reload readies the thrown slot");
        check(sent.Any(p => Opcode(p) == 175 && p[2] == 3),
            "the first rocket starts and finishes reloading without a slotless client request");
        // Switching slot three to a launcher exercises the manual detonation path. The
        // launcher sends the impact as a separate 114, sometimes with an unspecified slot.
        SetPosition(enemyUid, 110);
        Equip(3, 14, 20352, "grenadelauncher_01");
        var beforeDetonation = sent.Count(p => Opcode(p) == 114);
        var beforeLauncherHealth = Health(enemyUid);
        var beforeLauncherPackets = sent.Count;
        await FireSlotThree(x: 100, directionX: 1f);
        await Task.Delay(850);
        SetPosition(uid, 108);
        check(Health(enemyUid) == beforeLauncherHealth && !sent.Skip(beforeLauncherPackets).Any(p => Opcode(p) == 121),
            "launcher shell stays queued beyond flight time and awaits the player or the client fuse");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1 && Health(enemyUid) == beforeLauncherHealth &&
            !sent.Skip(beforeLauncherPackets).Any(p => Opcode(p) == 121),
            "launcher right-click echoes while a shell is queued and waits for its impact report");
        await ReportImpact(source, uid, 0, -12);
        check(Health(enemyUid) < beforeLauncherHealth && ExplosiveHits(3) == 2 &&
            sent.Skip(beforeLauncherPackets).Single(p => IsBlastFor(p, uid, 3)) is { } launcherLaunch &&
            BitConverter.ToInt16(launcherLaunch, 32) > 0,
            "launcher detonation with an unspecified slot consumes the one queued shell at its original slot");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        check(sent.Count(p => Opcode(p) == 114) == beforeDetonation + 1,
            "launcher right-click with no pending shell does not re-echo the detonation");
        SetPosition(uid, 0);
        SetPosition(enemyUid, 2);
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

        // A short report can describe the push axis of a shell that rolled well away from the muzzle.
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 110, 0, .9f);
        SetPosition(allyUid, 120);
        var beforeRolledShell = sent.Count;
        await FireSlotThree(x: 100, y: 1f, directionX: 1f);
        await Task.Delay(330);
        SetPosition(uid, 108);
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await ReportImpact(source, uid, 3, -.75f);
        await WaitForAsync(() => sent.Skip(beforeRolledShell).Any(p => IsBlastFor(p, enemyUid, 3)) &&
                                 sent.Skip(beforeRolledShell).Any(p => IsBlastFor(p, uid, 3)));
        var rolledPackets = sent.Skip(beforeRolledShell).ToArray();
        check(rolledPackets.Count(p => IsBlastFor(p, enemyUid, 3)) == 1 && Health(enemyUid) < 2300 &&
              rolledPackets.Single(p => IsBlastFor(p, uid, 3)) is { } rolledPush &&
              BitConverter.ToInt16(rolledPush, 24) == -192 && BitConverter.ToInt16(rolledPush, 32) > 0 && Health(uid) == 1777,
            "a travelled launcher shell uses its own center for damage and self-push and preserves the raw 114 axis");

        Equip(3, 11, 20237, "rpg_21");
        var beforeFallback = ExplosiveHits(3);
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(uid, 100);
        SetPosition(enemyUid, 103, 0, 1.5f);
        SetPosition(allyUid, 103, 0, 3.5f);
        var beforeFallbackPackets = sent.Count;
        await FireSlotThree(x: 100, y: 0f, directionX: 1f);
        // 75m is the ray limit, so even the longest impact window has elapsed after 3.2s.
        await Task.Delay(3200);
        await SyncMovement(source, 7, x: 100);
        check(ExplosiveHits(3) == beforeFallback && !sent.Skip(beforeFallbackPackets).Any(p => IsBlastFor(p, uid, 3)),
            "an unreported rocket expires without damaging players or pushing its shooter");
        await ReportImpact(source, uid, 3, -3f);
        check(ExplosiveHits(3) == beforeFallback, "an impact after the projectile expires cannot settle a blast");

        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 108);
        SetPosition(allyUid, 120);
        Equip(3, 12, 20152, "bow_01");
        var beforeBow = ExplosiveHits(3);
        var beforeBowRelays = enemyPackets.Count(p => Opcode(p) == 113);
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        check(enemyPackets.Count(p => Opcode(p) == 113) == beforeBowRelays + 1 && Health(enemyUid) == 2300,
            "bow releases on the received firing frame and keeps the explosion fuse separate");
        SetPosition(enemyUid, 116);
        await WaitForAsync(() => ExplosiveHits(3) > beforeBow);
        var stuckArrow = enemyPackets.Last(p => IsBlastFor(p, enemyUid, 3));
        check(ExplosiveHits(3) == beforeBow + 1 && Health(enemyUid) < 2300 &&
              BitConverter.ToInt16(stuckArrow, 32) > 0 && BitConverter.ToInt16(stuckArrow, 30) != 0,
            "a stuck bow arrow damages the moved target once and supplies a usable launch axis");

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

        // The shot ray reaches the floor outside the splash radius. Near the fuse, the
        // real client can report a near-vertical bearing with a much shorter magnitude.
        Equip(3, 12, 20152, "bow_01");
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, -1.5f, .152f);
        SetPosition(allyUid, 120);
        var beforeShortArrow = sent.Count;
        var beforeArrowHealth = Health(uid);
        await FireSlotThree(x: 0, y: 2.8f, directionX: 1f, directionY: -.6f);
        SetPosition(uid, 0, .152f);
        await ReportImpact(source, uid, 3, -.4f); // Stale report from an earlier arrow.
        await Task.Delay(2300);
        await ReportImpact(source, uid, 3, 0f, .32f);
        check(Health(enemyUid) == 2300 && !sent.Skip(beforeShortArrow).Any(p => Opcode(p) == 110 || IsBlastFor(p, enemyUid, 3)),
            "a short bow report cannot resolve the blast before the arrow fuse");
        await WaitForAsync(() => manager.TryGetBlastMotionPosition(room, uid, out _));
        await SyncMovement(source, 8);
        var arrowFrames = sent.Skip(beforeShortArrow).ToArray();
        check(arrowFrames.Count(p => IsBlastFor(p, enemyUid, 3)) == 1 &&
              arrowFrames.Any(p => Opcode(p) == 110 && p[2] == uid && p[3] == 8 && BitConverter.ToInt16(p, 7) > 38) &&
              Health(enemyUid) < 2300 && Health(uid) == beforeArrowHealth,
            "a short bow bearing that hits nearby geometry launches its shooter through 110 and damages the enemy once");

        Equip(3, 11, 20237, "rpg_21");
        SetPosition(uid, 100);
        SetPosition(enemyUid, 106);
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
        await CheckReloadAsync();
        manager.RemoveRoom(room.RoomId);

        async Task CheckReloadAsync()
        {
            Equip(1, 1, 20010, "smg_10");
            Equip(3, 12, 20152, "bow_01");
            SetPosition(uid, 100);
            SetPosition(enemyUid, 125);
            SetPosition(allyUid, 130);
            var before = sent.Count;
            await Select(0);
            await FireSlotThree(100, 1, -1, slot: 1);
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            check(sent.Skip(before).Any(p => Opcode(p) == 117 && p[2] == uid) &&
                  !sent.Skip(before).Any(p => Opcode(p) is 143 or 175),
                "native reload starts with the local animation and does not send a ready or synthetic clip frame");

            await Select(2);
            var bowStart = enemyPackets.Count(p => Opcode(p) == 113);
            await FireSlotThree(100, 1, -1, slot: 3);
            check(enemyPackets.Count(p => Opcode(p) == 113) == bowStart + 1,
                "a ready bow can fire on selection while another weapon reloads");

            var beforeAutoReload = sent.Count;
            await Select(1);
            // The client can emit its auto-reload notification after switching away.
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            check(sent.Skip(beforeAutoReload).All(p => Opcode(p) != 117),
                "a late slotless auto-reload report does not animate the currently selected different weapon");

            var beforeBlocked = enemyPackets.Count(p => Opcode(p) == 113);
            var duringReload = sent.Count;
            for (var i = 0; i < 4; i++)
            {
                // Direct selection and the mouse wheel both acknowledge the actual slot.
                await Invoke(source, "HandlePacket143GameActionStateAsync", [0x23, 0, 0, 0, 1]);
                await Invoke(source, "HandlePacket142GameReloadReadyAsync", [1]);
                await FireSlotThree(100, 1, -1, slot: 1);
                await Select(2);
                await Invoke(source, "HandlePacket142GameReloadReadyAsync", [3]);
                await FireSlotThree(100, 1, -1, slot: 3);
                await Select(1);
                await Invoke(source, "HandlePacket117GameReloadAsync", []);
            }
            var sync = sent.Skip(duringReload).ToArray();
            check(sync.Count(p => Opcode(p) == 128) == 12 && sync.Count(p => Opcode(p) == 117) == 8 &&
                  sync.All(p => Opcode(p) is not (143 or 175)),
                "both selection paths acknowledge the actual slot and resync only the reselected weapon's reload state");
            check(enemyPackets.Count(p => Opcode(p) == 113) == beforeBlocked,
                "repeated selection, early ready requests and rejected shots never reopen firing during reload");

            await WaitForAsync(() => sent.Skip(before).Count(p => IsReady(p, 1) || IsReady(p, 3)) >= 2);
            check(sent.Skip(before).Count(p => IsReady(p, 1)) == 1 && sent.Skip(before).Count(p => IsReady(p, 3)) == 1,
                "each original slot gets its timed ready frame while a different slot is selected");

            await Select(2);
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            await Select(1);
            await Select(2);
            check(sent.Skip(before).Count(p => IsReady(p, 3)) == 2,
                "a completed off-slot reload is resynced once on selection and a late reload report does not restart it");
            await FireSlotThree(100, 1, -1, slot: 3);
            await Select(0);
            await FireSlotThree(100, 1, -1, slot: 1);
            SetField(source, "_silentLoadoutHudRefreshRetriesRemaining", 2);
            await Select(2);
            await Select(0);
            check(enemyPackets.Count(p => Opcode(p) == 113) == beforeBlocked + 2 &&
                  sent.Skip(before).Count(p => IsReady(p, 3)) == 2 && sent.Skip(before).Count(p => IsReady(p, 1)) == 2,
                "the bow and gun can fire again after reload and later switches cannot repeatedly refill them");

            // This time no CS117 is sent for the bow at all. CS106 must be sufficient.
            await Select(1);
            await WaitForAsync(() => sent.Skip(before).Count(p => IsReady(p, 3)) == 3);
            await Select(2);
            await FireSlotThree(100, 1, -1, slot: 3);
            check(enemyPackets.Count(p => Opcode(p) == 113) == beforeBlocked + 3,
                "an interrupted one-round reload recovers even with no client reload report");

            // Android requests continue to receive the immediate ack and a timed SC143 refill.
            SetField(source, "_useCustomReloadAmmoSync", true);
            await Select(0);
            var custom = sent.Count;
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            check(sent.Skip(custom).Any(p => IsReady(p, 1)) && sent.Skip(custom).All(p => Opcode(p) != 143),
                "the custom client receives its existing reload acknowledgement without an early refill");
            var rifle = player.GetGameLoadoutItems().Single(i => i.Slot == 1);
            await WaitForAsync(() => sent.Skip(custom).Any(IsRifleRefill));
            check(sent.Skip(custom).SingleOrDefault(IsRifleRefill) is { } refill &&
                  BitConverter.ToInt32(refill, refill.Length - 5) == PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(rifle).AmmoOneClip,
                "the custom client receives the original item's full magazine at its deadline");

            bool IsRifleRefill(byte[] packet) => Opcode(packet) == 143 && packet.Length > 15 && BitConverter.ToInt64(packet, 2) == rifle.ItemId;
            Task Select(byte slot) => Invoke(source, "HandlePacket120GameClientNotifyAsync", [slot]);
            static bool IsReady(byte[] packet, byte slot) => Opcode(packet) == 175 && packet[2] == slot;
        }


        async Task FireSlotThree(float x = 0f, float y = 0f, float directionX = 0f, byte slot = 3,
            float directionY = 0f)
        {
            using var shot = new PacketWriter();
            shot.WriteByte(0);
            shot.WriteShort((short)(x * 256));
            shot.WriteShort((short)(y * 256));
            for (var i = 0; i < 3; i++) shot.WriteShort(0);
            shot.WriteByte(slot);
            shot.WriteFloat(directionX);
            shot.WriteFloat(directionY);
            shot.WriteFloat(0);
            await Invoke(source, "HandlePacket106GameActionPoseAsync", shot.ToBuffer());
        }

        int ExplosiveHits(int slot) => sent.Count(p => IsBlastFor(p, enemyUid, slot));

        static async Task WaitForAsync(Func<bool> received)
        {
            for (var i = 0; i < 120 && !received(); i++) await Task.Delay(25);
        }

        void CheckFirstShotEquipment()
        {
            var writeEntry = typeof(PracticeRoomChannelProtocol).GetMethod("WriteGameEquipmentEntry", PrivateInstance)!;
            foreach (var item in new PlayerStore.PlayerState.GameLoadoutItem[]
            {
                new(1, 2, 31, "bow_01", 1, "", 12, RefitLevel: 2, Sid: 20152),
                new(1, 2, 32, "rpg_21", 3, "", 11, Sid: 20237),
                new(1, 2, 33, "rpg_36", 4, "", 11, Sid: 1247),
                new(1, 2, 34, "smg_10", 3, "", 1, Sid: 20010),
                new(1, 2, 35, "grenadelauncher_01", 3, "", 14, Sid: 20352)
            })
            {
                using var writer = new PacketWriter();
                writeEntry.Invoke(source, [writer, item]);
                var bytes = writer.ToBuffer();
                var strings = new PacketReader(bytes.AsSpan(3).ToArray());
                check(strings.TryReadString(out var resource) && resource == item.Resource && strings.TryReadString(out _),
                    $"SC103 writes the correct resource and display fields for {item.Resource}");
                var fields = bytes.AsSpan(bytes.Length - strings.Remaining);
                var stats = PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(item);
                check(BitConverter.ToSingle(fields) == stats.CoolDown &&
                    (item.Subtype is 11 or 12 ? BitConverter.ToSingle(fields[8..]) is > 0f and <= .001f :
                        BitConverter.ToSingle(fields[8..]) == stats.FireTime) &&
                    BitConverter.ToInt32(fields[12..]) == stats.AmmoOneClip,
                    $"SC103 keeps a sub-frame fire interval only for bow and rocket and keeps cooldown/ammo for {item.Resource}");
                if (item.Subtype == 12)
                    check(fields.Length == 51 && BitConverter.ToInt32(fields[20..]) == 1 &&
                        fields[32] == 0 && fields[33] == 2 && fields[34] == 1 &&
                        BitConverter.ToSingle(fields[35..]) == 2.5f && BitConverter.ToSingle(fields[39..]) == -45f &&
                        BitConverter.ToSingle(fields[43..]) == 90f && BitConverter.ToSingle(fields[47..]) == 13.8f,
                        "SC103 bow matches the reference field order, fuse and trajectory");
            }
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

    private static async Task ReportImpact(PracticeRoomChannelProtocol channel, byte uid, byte slot, float displacementX,
        float displacementY = 0f)
    {
        using var writer = new PacketWriter();
        writer.WriteInt(uid);
        writer.WriteByte(slot);
        writer.WriteFloat(displacementX);
        writer.WriteFloat(displacementY);
        writer.WriteFloat(0);
        writer.WriteByte(0);
        await Invoke(channel, "HandlePacket114GameProjectileNotifyAsync", writer.ToBuffer());
    }
}
