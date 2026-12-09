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

        var calibratedShot = new PracticeRoomManager.GameShootAction(uid, 0, 3, 0, 0, 0,
            -4096, 11742, 0f, 0f, 0f, DateTimeOffset.UtcNow);
        var bowDirection = PracticeRoomManager.ResolveExplosiveShotDirection(calibratedShot, BlastKind.Bow);
        var rocketDirection = PracticeRoomManager.ResolveExplosiveShotDirection(calibratedShot, BlastKind.Rocket);
        check(bowDirection.X > .87f && bowDirection.Y < -.47f && MathF.Abs(bowDirection.Z) < .01f &&
              rocketDirection.Y > .47f, "vectorless CS106 uses signed f0 pitch and f1 yaw with projectile-specific vertical sign");

        var launcherBlast = groundRocket with { Kind = BlastKind.Launcher };
        var launcherEnemyImpulse = launcherBlast.ResolvePush(null, Vector3.Zero, new(.75f, 0, 0), .75f, 1f,
            self: false, enemy: true, out _);
        var launcherAllyImpulse = launcherBlast.ResolvePush(null, Vector3.Zero, new(.75f, 0, 0), .75f, 1f,
            self: false, enemy: false, out _);
        check(MathF.Abs(launcherEnemyImpulse.Y / launcherAllyImpulse.Y - .5f) < .01f &&
              MathF.Abs(launcherEnemyImpulse.X / launcherAllyImpulse.X - .7f) < .01f,
            "launcher enemy lift and horizontal response use the reference scales rather than self-launch strength");

        var ledge = new AiNavigation([[0f, 4f, 0f]],
            [[-2f, 4f, -2f, 1f, 4f, 2f, 1f, 4f, -2f], [1f, 0f, -20f, 30f, 0f, 20f, 30f, 0f, -20f],
             [1f, 0f, -20f, 1f, 0f, 20f, 30f, 0f, 20f]]);
        var thrownFromLedge = PracticeRoomChannelProtocol.PredictGrenadeContact(ledge, new(0f, 5f, 0f),
            new(6f, 0f, 0f), 4f, 2.5f, out var collisionTime);
        check(thrownFromLedge.X > 8f && MathF.Abs(thrownFromLedge.Y) < .01f && collisionTime is > 1.4f and < 1.5f,
            "grenade thrown over a ledge reaches the lower floor on its ballistic path");

        var wall = new AiNavigation([[0f, 0f, 0f]],
            [[0f, -1f, -4f, 0f, 4f, -4f, 0f, 4f, 4f], [0f, -1f, -4f, 0f, 4f, 4f, 0f, -1f, 4f]]);
        var grenadeNearWall = groundRocket with { Kind = BlastKind.Grenade };
        var awayFromWall = grenadeNearWall.ResolvePush(wall, Vector3.Zero, new(.5f, 0f, 0f), .5f, 1f,
            self: false, enemy: true, out _);
        var intoWall = grenadeNearWall.ResolvePush(wall, new(1f, 0f, 0f), new(.5f, 0f, 0f), .5f, 1f,
            self: false, enemy: true, out _);
        check(awayFromWall.X > 0f && MathF.Abs(intoWall.X) < .01f && intoWall.Y > 0f,
            "a nearby wall removes only inward horizontal push without suppressing outward movement or lift");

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
              selfLaunch.AsSpan(9, 7).SequenceEqual(new byte[7]) &&
              BitConverter.ToInt32(selfLaunch, 16) == 2300 - rocketHealth &&
              BitConverter.ToInt16(selfLaunch, 24) == -512 && BitConverter.ToInt16(selfLaunch, 26) == 0 &&
              BitConverter.ToInt16(selfLaunch, 32) >= 8 * 256,
            "close self-blast writes unchanged health and distinct report and launch vectors to a nonlethal native frame");
        check(allyLaunch[6] == uid && BitConverter.ToInt32(allyLaunch, 20) == 2300 &&
              BitConverter.ToInt16(allyLaunch, 32) > 0 && !rocketPackets.Any(p => IsBlastFor(p, allyUid, 3)),
            "ally receives the push-only frame without sending a hit for that ally to the shooter");
        check(enemyHit[6] == uid && BitConverter.ToInt32(enemyHit, 20) == rocketHealth &&
              enemyHit.AsSpan(24, 6).SequenceEqual(new byte[6]) && BitConverter.ToInt16(enemyHit, 32) > 0,
            "enemy receives one damage frame without inheriting the shooter's report vector");
        check(rocketPackets.SkipWhile(p => !IsBlastFor(p, enemyUid, 3)).Skip(1).FirstOrDefault() is { Length: 16 } remoteHp &&
              Opcode(remoteHp) == 158 && remoteHp[2] == enemyUid && BitConverter.ToInt32(remoteHp, 8) == rocketHealth,
            "shooter receives the victim's authoritative HP after the native impact frame");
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
        check(ExplosiveHits(2) == 0, "grenade owner report leaves a window for the victim's local explosion");
        await ReportImpact(enemyChannel, uid, 2, 5.75f, -1f);
        await ReportImpact(enemyChannel, uid, 2, 1f);
        await ReportImpact(source, uid, 2, -10);
        await WaitForAsync(() => sent.Skip(priorPackets).Any(p => IsBlastFor(p, uid, 2)) &&
                                 enemyPackets.Any(p => IsBlastFor(p, enemyUid, 2)));
        await SyncMovement(source, 3, x: 9);
        var grenadePackets = sent.Skip(priorPackets).ToArray();
        var grenadeEnemyFrame = enemyPackets.Single(p => IsBlastFor(p, enemyUid, 2));
        check(BitConverter.ToInt16(grenadeEnemyFrame, 24) == 5.75f * 256 &&
              BitConverter.ToInt16(grenadeEnemyFrame, 26) == -256 &&
              BitConverter.ToInt32(grenadeEnemyFrame, 20) == Health(enemyUid),
            "grenade uses the victim's first 114 vector and sends the authoritative remaining health once");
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
        var beforeLauncherDamage = BitConverter.ToInt32(grenadeEnemyFrame, 16);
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
        var launcherFrames = sent.Skip(beforeLauncherPackets).Where(p => Opcode(p) == 121).ToArray();
        var launcherHit = launcherFrames.Single(p => IsBlastFor(p, enemyUid, 3));
        check(BitConverter.ToInt32(launcherHit, 16) == beforeLauncherDamage + beforeLauncherHealth - Health(enemyUid) &&
              BitConverter.ToInt32(launcherHit, 20) == Health(enemyUid) &&
              BitConverter.ToUInt16(launcherHit, 10) == 0 &&
              launcherFrames.All(p => BitConverter.ToInt32(p, 16) == BitConverter.ToInt32(launcherHit, 16)),
            "the first launcher hit sends actual cumulative damage and HP; the self push does not reset damage");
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
        await ReportImpact(source, uid, 1, -4.5f);
        check(ExplosiveHits(3) == queuedShellHits + 2,
            "a second click detonates the next shell and accepts its report after the selected slot changes");

        // Reproduce the switch in the match log: the new slot already has an armed shell
        // when the 114 for the oldest shell arrives carrying that new slot number.
        Equip(1, 14, 20352, "grenadelauncher_01");
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(uid, 100);
        SetPosition(enemyUid, 102);
        var beforeSwitchHits = ExplosiveHits(3);
        var beforeNextSlotHits = ExplosiveHits(1);
        await FireSlotThree(x: 100, directionX: 1f);
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await FireSlotThree(x: 100, directionX: 1f, slot: 1);
        await ReportImpact(source, uid, 1, -2);
        check(ExplosiveHits(3) == beforeSwitchHits + 1 && ExplosiveHits(1) == beforeNextSlotHits,
            "a new slot's launcher does not take the old slot's requested detonation report");
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await ReportImpact(source, uid, 1, -2);
        check(ExplosiveHits(1) == beforeNextSlotHits + 1,
            "the new slot launcher shell remains available for its own right-click");

        // A short report can describe the push axis of a shell that rolled well away from the muzzle.
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 110, 0, .9f);
        SetPosition(allyUid, 120);
        var beforeRolledShell = sent.Count;
        await FireSlotThree(x: 100, y: 1f, directionX: -1f);
        await Task.Delay(330);
        await FireSlotThree(x: 109, y: .9f, directionX: 28f, slot: 6);
        SetPosition(uid, 108);
        await Invoke(source, "HandleGrenadeLauncherDetonationAsync", [0x40, 0, 0, 0]);
        await ReportImpact(source, uid, 3, -.75f);
        await WaitForAsync(() => sent.Skip(beforeRolledShell).Any(p => IsBlastFor(p, enemyUid, 3)) &&
                                 sent.Skip(beforeRolledShell).Any(p => IsBlastFor(p, uid, 3)));
        var rolledPackets = sent.Skip(beforeRolledShell).ToArray();
        check(rolledPackets.Count(p => IsBlastFor(p, enemyUid, 3)) == 1 && Health(enemyUid) < 2300 &&
              rolledPackets.Single(p => IsBlastFor(p, uid, 3)) is { } rolledPush &&
              BitConverter.ToInt16(rolledPush, 24) == -192 && BitConverter.ToInt16(rolledPush, 32) > 0 && Health(uid) == 1777,
            "launcher sync drives splash and self-push even when the estimated flight disagrees with a short 114 axis");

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

        Equip(3, 11, 20238, "rpg_22");
        SetPosition(enemyUid, 104, 0f, .5f);
        SetPosition(allyUid, 120);
        var predictedRocketHits = ExplosiveHits(3);
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        await WaitForAsync(() => ExplosiveHits(3) > predictedRocketHits);
        var predictedHealth = Health(enemyUid);
        await ReportImpact(source, uid, 3, -4f);
        check(ExplosiveHits(3) == predictedRocketHits + 1 && predictedHealth < 2300 && Health(enemyUid) == predictedHealth,
            "rocket intercepted by the target resolves its computed impact once without a 114 report");

        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        Equip(3, 11, 20238, "rpg_22");
        SetPosition(enemyUid, 104, 0f, .5f);
        SetPosition(allyUid, 120);
        var rocketPeerHits = ExplosiveHits(3);
        await FireSlotThree(x: 100, directionX: 1f);
        await ReportImpact(enemyChannel, uid, 3, 0f, 0f, .5f);
        check(ExplosiveHits(3) == rocketPeerHits, "an unreachably early peer rocket report cannot detonate the shot");
        await Task.Delay(175);
        await ReportImpact(enemyChannel, uid, 3, 0f, 0f, .5f);
        await WaitForAsync(() => ExplosiveHits(3) > rocketPeerHits);
        var peerRocketFrame = enemyPackets.Last(p => IsBlastFor(p, enemyUid, 3));
        await ReportImpact(source, uid, 3, -4f);
        check(ExplosiveHits(3) == rocketPeerHits + 1 && Health(enemyUid) < 2300 &&
              BitConverter.ToInt16(peerRocketFrame, 28) == 128 && BitConverter.ToInt16(peerRocketFrame, 32) > 0,
            "a reachable peer rocket impact resolves once, writes the recipient vector and rejects the late duplicate");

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

        // The recipient sits outside the arrow's 1m snap sphere, but inside splash
        // range of the reported contact. The unconfirmed ray misses by over 4m.
        SetPosition(enemyUid, 107, 0f, 1.25f);
        SetPosition(allyUid, 120, 0f, 5f);
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        var bowPeerHits = ExplosiveHits(3);
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        await Task.Delay(2300);
        await ReportImpact(enemyChannel, uid, 3, 0f, -.9f, 1.25f);
        check(ExplosiveHits(3) == bowPeerHits, "a peer bow report waits for the arrow fuse");
        await WaitForAsync(() => ExplosiveHits(3) > bowPeerHits);
        var peerBowFrame = enemyPackets.Last(p => IsBlastFor(p, enemyUid, 3));
        check(ExplosiveHits(3) == bowPeerHits + 1 && Health(enemyUid) < 2300 &&
              BitConverter.ToInt16(peerBowFrame, 28) == 320 && BitConverter.ToInt16(peerBowFrame, 32) > 0 &&
              BitConverter.ToInt16(peerBowFrame, 34) > 0,
            "a peer bow impact near the aimed flight recovers a missed ray, pushes away and applies damage once");

        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, 106);
        SetPosition(allyUid, 106, 0f, .5f);
        Equip(3, 16, 20386, "crossbow_01");
        SetPosition(allyUid, 106, 0f, .8f);
        var boltPackets = enemyPackets.Count;
        var allyBoltPackets = allyPackets.Count;
        var beforeCrossbow = ExplosiveHits(3);
        var damageBeforeBolt = room.Scores.DamageDealt.GetValueOrDefault(room.HostCharacterId);
        var allyHealthBeforeBolt = Health(allyUid);
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        check(enemyPackets.Skip(boltPackets).Count(p => Opcode(p) == 113) == 1 && Health(enemyUid) == 2300,
            "crossbow relays a single firing animation before resolving the bolt");
        await WaitForAsync(() => enemyPackets.Skip(boltPackets).Any(IsDirectHit));
        await ReportImpact(enemyChannel, uid, 3, 6f);
        var boltHit = enemyPackets.Skip(boltPackets).Where(IsDirectHit).ToArray();
        check(boltHit is [{ } direct] && direct[6] == uid && direct[7] == enemyUid && direct[8] == 3 &&
              direct[9] == 0 && Health(enemyUid) < 2300 &&
              BitConverter.ToInt32(direct, 20) == damageBeforeBolt + 2300 - Health(enemyUid) &&
              BitConverter.ToInt32(direct, 24) == Health(enemyUid) && ExplosiveHits(3) == beforeCrossbow &&
              !allyPackets.Skip(allyBoltPackets).Any(p => IsBlastFor(p, allyUid, 3)),
            "crossbow sends a single 28-byte ordinary hit with cumulative damage and HP and no blast push");

        SetPosition(allyUid, 103);
        var crossbowVictimHealth = Health(enemyUid);
        var friendlyBoltPackets = enemyPackets.Count;
        await FireSlotThree(x: 100, y: .9f, directionX: 1f);
        await Task.Delay(240);
        check(Health(enemyUid) == crossbowVictimHealth && Health(allyUid) == allyHealthBeforeBolt &&
              !enemyPackets.Skip(friendlyBoltPackets).Any(p => Opcode(p) == 121),
            "an ally in the bolt's path blocks damage and receives no knockback");

        // The shot ray reaches the floor outside the splash radius. Near the fuse, the
        // real client can report a near-vertical bearing with a much shorter magnitude.
        Equip(3, 12, 20152, "bow_01");
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(enemyUid, -1.5f, .152f);
        SetPosition(allyUid, 120);
        var beforeShortArrow = sent.Count;
        var beforeArrowHealth = Health(uid);
        await FireSlotThree(x: 0, y: 2.8f, directionX: 1f, directionY: .6f);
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
        player.Character = player.Character with { Occupation = 0 };
        player.SetSkillLevel(9, 5);
        check(player.TrySetSkillHotKeySlot(5, 9), "learned guardian arrow shower is available on the hotbar");
        Equip(3, 12, 20152, "bow_01");
        manager.TrySetGamePlayerHealth(room.RoomId, enemyUid, 2300, out _);
        SetPosition(uid, 0, 2.8f);
        SetPosition(enemyUid, -1.5f, .152f);
        SetPosition(allyUid, 120);
        var beforeVolley = enemyPackets.Count(p => Opcode(p) == 113);
        var beforeVolleyHits = ExplosiveHits(3);
        await Invoke(source, "HandlePacket136GameSkillActivateAsync", [5]);
        for (var i = 0; i < 7; i++)
            await FireSlotThree(x: 0, y: 2.8f, directionX: .4f, directionY: -1f);
        check(enemyPackets.Count(p => Opcode(p) == 113) == beforeVolley + 6,
            "arrow shower relays exactly six individual arrows while a single-shot bow reloads");
        await WaitForAsync(() => ExplosiveHits(3) >= beforeVolleyHits + 6);
        check(ExplosiveHits(3) == beforeVolleyHits + 6 && Health(enemyUid) is > 0 and < 2300 &&
              BitConverter.ToInt16(enemyPackets.Last(p => IsBlastFor(p, enemyUid, 3)), 32) > 0,
            "every arrow in the volley calculates its own ground impact, splash damage and push without a client report");
        await CheckAttachedArrowAttributesAsync();
        manager.RemoveRoom(room.RoomId);

        async Task CheckAttachedArrowAttributesAsync()
        {
            enemyMember.SlotIndex = 9;
            allyMember.SlotIndex = 10;
            SetCardAttributes(player, new() { ["arp"] = 100, ["armor"] = 1800, ["stamina"] = 160 });
            SetCardAttributes(opponent, new() { ["arp"] = 300, ["armor"] = 600, ["stamina"] = 80 });
            SetCardAttributes(ally, new() { ["armor"] = 180 });
            manager.ConfigureBattlePlayer(room.RoomId, uid, 0, player);
            manager.ConfigureBattlePlayer(room.RoomId, enemyUid, 1, opponent);
            manager.ConfigureBattlePlayer(room.RoomId, allyUid, 1, ally);
            manager.ConfigureBattlePlayer(room.RoomId, enemyUid, 0, player);
            manager.ConfigureProfessionSkills(room.RoomId, allyUid, player);
            var opponentMax = Refill(enemyUid, opponent);
            var nearbyMax = Refill(allyUid, ally);
            var shooterMax = Refill(uid, player);
            check(shooterMax > opponentMax && opponentMax > nearbyMax,
                "actors keep their own stamina and reject another character's combat setup");

            SetPosition(uid, 20f);
            SetPosition(enemyUid, 25f);
            SetPosition(allyUid, 27f);
            check(manager.TryGetExplosionOwner(room, source, uid, out var owner, out _), "shooter has an active battle identity");
            var arrow = new WeaponExplosion(BlastKind.Bow, 3, new(25f, .9f, 0f), 4f, Vector3.UnitX,
                null, enemyUid, false);
            const int baseDamage = 400;
            var penetration = player.GetCombatAttributes().ArmorPenetration;
            var opponentArmor = opponent.GetCombatAttributes().Armor;
            var nearbyArmor = ally.GetCombatAttributes().Armor;
            var expectedAttached = PlayerStore.ApplyArmorToDamage(baseDamage, opponentArmor, penetration);
            var falloff = 1f - Vector3.Distance(new(25f, .9f, 0f), new(27f, 0f, 0f)) / arrow.Radius;
            var expectedNearby = PlayerStore.ApplyArmorToDamage((int)MathF.Round(baseDamage * falloff), nearbyArmor, penetration);
            var result = await manager.ApplyWeaponExplosionAsync(owner, source, arrow, baseDamage, default);
            check(result.EnemyHits == 2 && Health(enemyUid) == opponentMax - expectedAttached &&
                  Health(allyUid) == nearbyMax - expectedNearby && Health(uid) == shooterMax,
                "a stuck arrow applies full base damage and each enemy's own armor exactly once, with falloff only for splash");

            Refill(allyUid, ally);
            SetPosition(enemyUid, 35f);
            var second = await manager.ApplyWeaponExplosionAsync(owner, source, arrow with { AttachedUid = allyUid }, baseDamage, default);
            var expectedSecond = PlayerStore.ApplyArmorToDamage(baseDamage, nearbyArmor, penetration);
            check(second.EnemyHits == 1 && expectedSecond > expectedAttached && Health(allyUid) == nearbyMax - expectedSecond,
                "the same attached shot deals different damage to a target with different armor");

            int Refill(byte targetUid, PlayerStore.PlayerState state)
            {
                var max = state.GetBattleMaxHealth();
                manager.TrySetGamePlayerHealth(room.RoomId, targetUid, max, out var vitals);
                return vitals.MaxHealth;
            }

            static void SetCardAttributes(PlayerStore.PlayerState state, Dictionary<string, double> attributes)
            {
                var card = state.GetEquippedAvatarItem()!;
                if (!state.TryLocateInventoryItem(card.Pid, out var storage, out var slot, out _))
                    throw new InvalidOperationException("Missing equipped card");
                state.Storages[storage][slot] = card with { Attributes = attributes };
            }
        }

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
            var beforePeerReload = enemyPackets.Count;
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            var peerReload = enemyPackets.Skip(beforePeerReload).ToArray();
            check(peerReload.Length == 1 && peerReload[0].SequenceEqual(new byte[] { 117, 0, uid }),
                "reload relays the captured actor-only SC117 without changing the spectator's weapon selection");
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
            var beforeLatePeerReload = enemyPackets.Count;
            await Invoke(source, "HandlePacket117GameReloadAsync", []);
            check(sent.Skip(beforeAutoReload).All(p => Opcode(p) != 117) &&
                  enemyPackets.Skip(beforeLatePeerReload).All(p => Opcode(p) is not (117 or 128)),
                "a late slotless auto-reload report cannot animate or equip the old weapon for peers");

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

        static bool IsDirectHit(byte[] packet) => packet.Length == 28 && Opcode(packet) == 121 &&
            packet[2] == 0 && packet[3] == 0x10 && packet[4] == 0x7E && packet[5] == 0x0F;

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
        float displacementY = 0f, float displacementZ = 0f)
    {
        using var writer = new PacketWriter();
        writer.WriteInt(uid);
        writer.WriteByte(slot);
        writer.WriteFloat(displacementX);
        writer.WriteFloat(displacementY);
        writer.WriteFloat(displacementZ);
        writer.WriteByte(0);
        await Invoke(channel, "HandlePacket114GameProjectileNotifyAsync", writer.ToBuffer());
    }
}
