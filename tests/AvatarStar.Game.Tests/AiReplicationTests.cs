using System.Collections;
using System.Net;
using System.Numerics;
using System.Reflection;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;

internal static class AiReplicationTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var manager = new PracticeRoomManager();
        var room = manager.CreateOrReplaceRoom(new(1, "host", "AI replication", "LEVEL53", false, "", 400022, 4, 16, 3,
            true, false, 0, false, 0, 30, 2, 0, 0, 0));
        check(manager.ManageBots(room.RoomId, 1, 1, 2, 1, false, config, out _) &&
            manager.TryStartGame(room.RoomId, out _, out _), "AI replication room starts");
        var packets = new List<byte[]>();
        uint decodeState = 0;
        var channel = new PracticeRoomChannelProtocol(manager, new PlayerStore(), p =>
        {
            var bytes = p.ToArray(); XorNetworkCodec.DecodeInPlace(bytes, ref decodeState);
            lock (packets) packets.Add(bytes);
            return Task.CompletedTask;
        }, IPAddress.Loopback, "ai-replication");
        var hostUid = manager.RegisterGameChannel(room.RoomId, channel, 1, "host");
        typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(channel, hostUid);
        manager.UpdateGamePlayerState(room.RoomId, hostUid, 0, 100000);
        manager.TrySetGamePlayerHealth(room.RoomId, hostUid, 100000, out _);
        var ready = (HashSet<PracticeRoomChannelProtocol>)typeof(PracticeRoomManager)
            .GetField("_botReadyChannels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        ready.Add(channel);
        var step = typeof(PracticeRoomManager).GetMethod("StepBotsNoLock", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var broadcast = typeof(PracticeRoomManager).GetMethod("BroadcastBotFrameAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var nav = AiNavigation.ForLevel(room.LevelId)!;
        var now = Environment.TickCount64;
        foreach (var (expectedSlot, distance) in new[] { (3, 1.2f), (1, 8f), (2, 25f) })
        {
            var bot = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1);
            var pose = bot.LastPosition!.Value;
            var origin = new Vector3(pose.XRaw / 256f, pose.YRaw / 256f, pose.ZRaw / 256f);
            var point = nav.Points.Where(p => Math.Abs(p.Y - origin.Y) < .5f &&
                    nav.Visible(origin + Vector3.UnitY * 1.3f, p + Vector3.UnitY * 1.2f))
                .MinBy(p => Math.Abs(Vector3.Distance(p, origin) - distance));
            manager.UpdateGamePosition(room.RoomId, hostUid, new((short)(point.X * 256), (short)(point.Y * 256),
                (short)(point.Z * 256), 0, 0, 0, DateTimeOffset.UtcNow));
            packets.Clear();
            var frame = step.Invoke(manager, new object[] { room, now })!;
            await (Task)broadcast.Invoke(manager, new object[] { room.RoomId, frame, new[] { channel } })!;
            var selection = packets.Single(p => BitConverter.ToInt16(p) == 128);
            check(selection.Length == 4 && selection[2] == bot.Uid && selection[3] == expectedSlot - 1,
                "AI selection uses native zero-based weapon index for all three weapons");
            var equipment = manager.GetBotPlayer(bot.CharacterId)!.GetGameLoadoutItems()
                .Single(i => i.Slot == selection[3] + 1);
            check(equipment.ItemType == 2, "native SelectWeapon resolves a weapon instead of fourth-slot stealth");
            check(packets.All(p => BitConverter.ToInt16(p) is not (160 or 162 or 185)),
                "AI switching does not send a local skill activation or effect");
            var move = packets.Single(p => BitConverter.ToInt16(p) == 110);
            check(move[2] == bot.Uid && move[3] is 25 or 26, "AI wire movement carries actor and a 100 ms duration");
            check(move[4] == 7 && (move[5] & 0x0F) == 2,
                "AI movement carries grounded direction without jump, crouch, walk modifier or bogus ping");
            now += 100;
        }
        // Pause the route between plans; a stationary bot must stand rather than keep
        // running in place or fall. Drive the same decision/broadcast path as movement.
        var bots = (IDictionary)typeof(PracticeRoomManager).GetField("_botsByRoom", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        var idleBot = ((IList)bots[room.RoomId]!)[0]!;
        ((Queue<int>)idleBot.GetType().GetField("Route", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(idleBot)!).Clear();
        idleBot.GetType().GetField("NextPlan", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(idleBot, now + 10000);
        var beforeIdle = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1).LastPosition!.Value;
        var idleOrigin = World(beforeIdle);
        var aimPoint = nav.Points.Where(p => Math.Abs(p.Y - idleOrigin.Y) < .5f &&
                nav.Visible(idleOrigin + Vector3.UnitY * 1.3f, p + Vector3.UnitY * 1.2f))
            .MinBy(p => Math.Abs(Vector3.Distance(p, idleOrigin) - 1.8f));
        manager.UpdateGamePosition(room.RoomId, hostUid, new((short)(aimPoint.X * 256), (short)(aimPoint.Y * 256),
            (short)(aimPoint.Z * 256), 0, 0, 0, DateTimeOffset.UtcNow));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var botType = idleBot.GetType();
        var aimPointField = botType.GetField("AimPoint", flags)!;
        botType.GetField("Target", flags)!.SetValue(idleBot, hostUid);
        aimPointField.SetValue(idleBot, null);
        packets.Clear();
        var idleFrame = step.Invoke(manager, new object[] { room, now })!;
        await (Task)broadcast.Invoke(manager, new object[] { room.RoomId, idleFrame, new[] { channel } })!;
        var idleMove = packets.Single(p => BitConverter.ToInt16(p) == 110);
        check(idleMove[5] == 2 && BitConverter.ToInt16(idleMove, 6) == beforeIdle.XRaw &&
            BitConverter.ToInt16(idleMove, 8) == beforeIdle.YRaw && BitConverter.ToInt16(idleMove, 10) == beforeIdle.ZRaw,
            "stationary AI sends grounded idle with unchanged position");
        var targetPosition = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId == 1).LastPosition!.Value;
        static Vector3 World(PracticeRoomManager.GamePosition p) => new(p.XRaw / 256f, p.YRaw / 256f, p.ZRaw / 256f);
        static Vector3 Forward(short pitch, short yaw) => Vector3.Transform(-Vector3.UnitZ,
            Quaternion.CreateFromYawPitchRoll(yaw / 8192f, pitch / 8192f, 0));
        var rememberedAim = (Vector3)aimPointField.GetValue(idleBot)!;
        var muzzle = idleOrigin + Vector3.UnitY * 1.3f;
        var direction = Vector3.Normalize(rememberedAim - muzzle);
        var exactAim = Vector3.Normalize(World(targetPosition) + Vector3.UnitY * 1.2f - muzzle);
        check(Vector3.Distance(direction, Forward(BitConverter.ToInt16(idleMove, 12), BitConverter.ToInt16(idleMove, 14))) < .001f &&
            Vector3.Distance(direction, exactAim) is > 0f and < .079f,
            "stationary bot faces its imperfect aim with native signed pitch and yaw");

        idleBot.GetType().GetField("NextShot", flags)!.SetValue(idleBot, now);
        var shotFrame = step.Invoke(manager, [room, now + 100])!;
        var shots = (List<PracticeRoomManager.GameShootAction>)shotFrame.GetType().GetProperty("Shots", flags)!.GetValue(shotFrame)!;
        var shot = shots.Single();
        check(Vector3.Dot(Forward(shot.Facing0Raw, shot.Facing1Raw), new Vector3(shot.VectorX, shot.VectorY, shot.VectorZ)) > .999f,
            "AI shot uses the same native rotation convention as its aim vector");

        // Exercise the faster combat loop independently of navigation and pin the selected gun.
        var combatStep = typeof(PracticeRoomManager).GetMethod("StepBotCombatNoLock", flags)!;
        var pistol = manager.GetBotPlayer(manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1).CharacterId)!
            .GetGameLoadoutItems().Single(w => w.Subtype == 5 && w.Slot == 1);
        var pistolStats = PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(pistol);
        var ammo = (Dictionary<byte, int>)botType.GetField("Ammo", flags)!.GetValue(idleBot)!;
        var fireMs = (long)Math.Round(pistolStats.FireTime * 1000d);
        var reloadMs = (long)Math.Round(pistolStats.CoolDown * 1000d);
        var shotAt = now + 200;
        botType.GetField("Slot", flags)!.SetValue(idleBot, pistol.Slot);
        botType.GetField("NextShot", flags)!.SetValue(idleBot, shotAt);
        var frameType = shotFrame.GetType();
        object AttackAt(long at)
        {
            var frame = Activator.CreateInstance(frameType, nonPublic: true)!;
            combatStep.Invoke(manager, [room, at, frame]);
            return frame;
        }
        List<PracticeRoomManager.GameShootAction> Shots(object frame) =>
            (List<PracticeRoomManager.GameShootAction>)frameType.GetProperty("Shots", flags)!.GetValue(frame)!;
        int Reloads(object frame) => ((List<byte>)frameType.GetProperty("Reloads", flags)!.GetValue(frame)!).Count;
        // Move the live target across the remembered sight line before the bot's next aim update.
        var sidestep = nav.Points.Where(p => Math.Abs(p.Y - idleOrigin.Y) < .5f &&
                Vector3.DistanceSquared(p, idleOrigin) < 25f &&
                Vector3.Cross(p + Vector3.UnitY * 1.2f - muzzle, direction).LengthSquared() > 1f &&
                nav.Visible(muzzle, p + Vector3.UnitY * 1.2f))
            .MinBy(p => Vector3.DistanceSquared(p, World(targetPosition)));
        manager.UpdateGamePosition(room.RoomId, hostUid, new((short)(sidestep.X * 256), (short)(sidestep.Y * 256),
            (short)(sidestep.Z * 256), 0, 0, 0, DateTimeOffset.UtcNow));
        manager.TryGetGamePlayerHealth(room.RoomId, hostUid, out var healthBeforeDodge, out _);
        var pistolShot = Shots(AttackAt(shotAt)).Single();
        manager.TryGetGamePlayerHealth(room.RoomId, hostUid, out var healthAfterDodge, out _);
        check(healthBeforeDodge == healthAfterDodge && (Vector3)aimPointField.GetValue(idleBot)! == rememberedAim,
            "a sideways step before the next aim update dodges the bot's shot");
        manager.UpdateGamePosition(room.RoomId, hostUid, targetPosition);
        var pistolDirection = new Vector3(pistolShot.VectorX, pistolShot.VectorY, pistolShot.VectorZ);
        var pistolAim = Vector3.Normalize(rememberedAim -
            new Vector3(pistolShot.OriginXRaw, pistolShot.OriginYRaw, pistolShot.OriginZRaw) / 256f);
        var angle = MathF.Atan2(Vector3.Cross(pistolAim, pistolDirection).Length(), Vector3.Dot(pistolAim, pistolDirection));
        check(pistolShot.SlotOneBased == pistol.Slot && angle <= pistolStats.ShotSpread * MathF.PI / 180f + .00001f &&
            ammo[pistol.Slot] == pistolStats.AmmoOneClip - 1, "AI uses the selected pistol's real spread and magazine size");
        ammo[pistol.Slot] = 1;
        check(Shots(AttackAt(shotAt + fireMs - 1)).Count == 0, "AI cannot fire before the weapon's configured shot interval");
        var lastRound = AttackAt(shotAt + fireMs);
        check(Shots(lastRound).Count == 1 && Reloads(lastRound) == 1, "AI fires exactly one last round and starts reload immediately");
        check(Shots(AttackAt(shotAt + fireMs + reloadMs - 1)).Count == 0 &&
            Shots(AttackAt(shotAt + fireMs + reloadMs)).Count == 1 && ammo[pistol.Slot] == pistolStats.AmmoOneClip - 1,
            "AI refills and resumes on the selected gun's reload deadline");

        var sniper = manager.GetBotPlayer(manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1).CharacterId)!
            .GetGameLoadoutItems().Single(w => w.Subtype == 2 && w.Slot == 2);
        var sniperSpread = PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(sniper).ShotSpread;
        var forward = -Vector3.UnitZ;
        var sniperRay = PracticeRoomManager.SampleBotSpread(forward, sniperSpread, new Random(57));
        var pistolRay = PracticeRoomManager.SampleBotSpread(forward, pistolStats.ShotSpread, new Random(57));
        check(sniperSpread > 0f && Vector3.Cross(forward, sniperRay).Length() < Vector3.Cross(forward, pistolRay).Length() &&
            PracticeRoomManager.SampleBotSpread(Vector3.UnitY, 0f, new Random(57)) == Vector3.UnitY,
            "retail sniper data gives a tighter cone than the pistol and zero spread preserves aim");
        botType.GetField("ReloadUntil", flags)!.SetValue(idleBot, 0L);

        ready.Remove(channel);
        var center = nav.Points[nav.CenterNode(nav.Nearest(World(beforeIdle)))];
        for (var tick = 2; tick < 300; tick++) step.Invoke(manager, [room, now + tick * 100]);
        var searched = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1).LastPosition!.Value;
        check(Vector3.Distance(World(searched), center) < 2f, "without a visible enemy the bot follows the map route toward XZ origin");
        ready.Add(channel);
        idleBot.GetType().GetField("LastMovementAt", flags)!.SetValue(idleBot, null);
        typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", flags)!.SetValue(channel, room);
        var staleFrame = step.Invoke(manager, [room, Environment.TickCount64])!;
        var targetBot = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1);
        var blastOrigin = World(targetBot.LastPosition!.Value);
        check(manager.TryGetExplosionOwner(room, channel, hostUid, out var owner, out _) &&
              manager.TryGetGameActorVitals(room.RoomId, targetBot.Uid, out _), "AI launcher test actors are active");
        manager.TryGetGameActorVitals(room.RoomId, targetBot.Uid, out var beforeBlast);
        packets.Clear();
        await channel.SendRemoteGamePlayerRespawnAsync(room, targetBot.CharacterId, targetBot.Uid, "ai-initial-spawn");
        check(packets.Count == 2 && BitConverter.ToInt16(packets[0]) == 111 &&
              BitConverter.ToInt16(packets[0], 7) == 0 && BitConverter.ToInt16(packets[1]) == 158 &&
              packets[1][2] == targetBot.Uid && BitConverter.ToInt32(packets[1], 4) == beforeBlast.MaxHealth &&
              BitConverter.ToInt32(packets[1], 8) == beforeBlast.Health && BitConverter.ToInt32(packets[1], 12) == 0,
            "delayed AI spawn establishes the retail unshielded HP baseline before the first explosion");
        var blast = new WeaponExplosion(BlastKind.Launcher, 1, blastOrigin, 5f, Vector3.UnitX, null, 0, true);
        var result = await manager.ApplyWeaponExplosionAsync(owner, channel, blast, 120, default);
        manager.TryGetGameActorVitals(room.RoomId, targetBot.Uid, out var afterBlast);
        byte[] hit;
        lock (packets) hit = packets.Single(p => BitConverter.ToInt16(p) == 121);
        check(result.EnemyHits == 1 && hit[7] == targetBot.Uid &&
              BitConverter.ToInt32(hit, 16) == beforeBlast.Health - afterBlast.Health &&
              BitConverter.ToInt32(hit, 20) == afterBlast.Health && BitConverter.ToUInt16(hit, 10) == 0,
            "the first launcher hit on a bot has one authoritative damage frame and no phantom shield value");
        await (Task)broadcast.Invoke(manager, [room.RoomId, staleFrame, new[] { channel }])!;

        byte[][] BotMoves()
        {
            lock (packets) return packets.Where(p => BitConverter.ToInt16(p) == 110 && p[2] == targetBot.Uid).ToArray();
        }
        var deadline = Environment.TickCount64 + 2500;
        while (!BotMoves().Any(p => p[5] == 2) && Environment.TickCount64 < deadline)
        {
            var airFrame = step.Invoke(manager, [room, Environment.TickCount64])!;
            await (Task)broadcast.Invoke(manager, [room.RoomId, airFrame, new[] { channel }])!;
            await Task.Delay(15);
        }
        var flight = BotMoves();
        check(flight.Length > 5 && flight[^1][5] == 2 && flight[..^1].All(p => p[4] == 7 && p[5] == 0) &&
              flight.Skip(1).Take(flight.Length - 2).All(p => p[3] is >= 3 and <= 20) &&
              flight.Max(p => BitConverter.ToInt16(p, 8)) > BitConverter.ToInt16(flight[^1], 8),
            "only timed airborne movement reaches observers until the grounded landing frame");
        await Task.Delay(30);
        var resumed = step.Invoke(manager, [room, Environment.TickCount64])!;
        await (Task)broadcast.Invoke(manager, [room.RoomId, resumed, new[] { channel }])!;
        check(BotMoves().Length > flight.Length && (BotMoves()[^1][5] & 0x0f) == 2,
            "the bot resumes grounded navigation after its landing sample");
        manager.RemoveRoom(room.RoomId);

        room = manager.CreateOrReplaceRoom(new(1, "host", "AI rocket", "LEVEL53", false, "", 400022, 4, 16, 3,
            true, false, 0, false, 0, 30, 2, 0, 0, 0));
        check(manager.ManageBots(room.RoomId, 1, 1, 1, 1, false, config, out _) &&
            manager.TryStartGame(room.RoomId, out _, out _), "AI rocket test starts with a gunner");
        hostUid = manager.RegisterGameChannel(room.RoomId, channel, 1, "host");
        typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", flags)!.SetValue(channel, hostUid);
        typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", flags)!.SetValue(channel, room);
        ready.Add(channel);
        manager.UpdateGamePlayerState(room.RoomId, hostUid, 0, 100000);
        manager.TrySetGamePlayerHealth(room.RoomId, hostUid, 100000, out _);
        var gunner = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1);
        var gunnerFeet = World(gunner.LastPosition!.Value);
        var rocketTarget = nav.Points.Where(p => Math.Abs(p.Y - gunnerFeet.Y) < .5f &&
            nav.Visible(gunnerFeet + Vector3.UnitY * 1.3f, p + Vector3.UnitY * 1.2f))
            .MinBy(p => Math.Abs(Vector3.Distance(p, gunnerFeet) - 12f));
        manager.UpdateGamePosition(room.RoomId, hostUid, new((short)(rocketTarget.X * 256), (short)(rocketTarget.Y * 256),
            (short)(rocketTarget.Z * 256), 0, 0, 0, DateTimeOffset.UtcNow));
        var rocketBot = ((IList)bots[room.RoomId]!)[0]!;
        rocketBot.GetType().GetField("Slot", flags)!.SetValue(rocketBot, (byte)2);
        now = Environment.TickCount64;
        rocketBot.GetType().GetField("Target", flags)!.SetValue(rocketBot, hostUid);
        aimPointField.SetValue(rocketBot, rocketTarget + Vector3.UnitY * 1.2f);
        rocketBot.GetType().GetField("NextShot", flags)!.SetValue(rocketBot, now);
        var rocketFrame = AttackAt(now);
        manager.TryGetGameActorVitals(room.RoomId, hostUid, out var rocketBefore);
        var scheduled = (IList)frameType.GetProperty("Projectiles", flags)!.GetValue(rocketFrame)!;
        check(Shots(rocketFrame).Count == 1 && scheduled.Count == 1 && rocketBefore.Health == 100000,
            "AI rocket relays immediately and schedules an impact instead of dealing hitscan damage");
        var resolve = typeof(PracticeRoomManager).GetMethod("ResolveBotProjectileAsync", flags)!;
        await (Task)resolve.Invoke(manager, [scheduled[0]])!;
        manager.TryGetGameActorVitals(room.RoomId, hostUid, out var rocketAfter);
        check(rocketAfter.Health < rocketBefore.Health &&
            packets.Any(p => BitConverter.ToInt16(p) == 121), "AI rocket reaches the target and uses the shared splash and knockback frames");

        var projectile = scheduled[0]!;
        var botBlastOwner = (PracticeRoomManager.ExplosionOwner)projectile.GetType().GetProperty("Owner")!.GetValue(projectile)!;
        var hostFeet = World(manager.ListGamePlayers(room.RoomId).Single(p => p.Uid == hostUid).LastPosition!.Value);
        var edgeBlast = new WeaponExplosion(BlastKind.Launcher, 2, hostFeet - Vector3.UnitX * 3.7f, 4.5f,
            Vector3.UnitX, null, 0, ExcludeShooter: true);
        var edgeResult = await manager.ApplyWeaponExplosionAsync(botBlastOwner, source: null, edgeBlast, 456, default);
        var edgePacket = packets.Last(p => BitConverter.ToInt16(p) == 121 && p[7] == hostUid);
        manager.TryGetGameActorVitals(room.RoomId, hostUid, out var edgeVitals);
        check(edgeResult.EnemyHits == 1 && edgeVitals.Health < rocketAfter.Health && BitConverter.ToInt16(edgePacket, 32) == 0,
            "AI launcher splash at the edge still damages but sends no vertical impulse");
        await manager.ApplyWeaponExplosionAsync(botBlastOwner, source: null, edgeBlast with { Center = hostFeet - Vector3.UnitX * .75f },
            456, default);
        check(BitConverter.ToInt16(packets.Last(p => BitConverter.ToInt16(p) == 121 && p[7] == hostUid), 32) > 0,
            "AI launcher still knocks up a target close to the blast");
        manager.RemoveRoom(room.RoomId);

        room = manager.CreateOrReplaceRoom(new(1, "host", "AI crossbow", "LEVEL53", false, "", 400022, 4, 16, 3,
            true, false, 0, false, 0, 30, 2, 0, 0, 0));
        check(manager.ManageBots(room.RoomId, 1, 1, 3, 1, false, config, out _) &&
            manager.TryStartGame(room.RoomId, out _, out _), "AI crossbow test starts with a biochemist");
        hostUid = manager.RegisterGameChannel(room.RoomId, channel, 1, "host");
        typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", flags)!.SetValue(channel, hostUid);
        typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", flags)!.SetValue(channel, room);
        ready.Add(channel);
        manager.UpdateGamePlayerState(room.RoomId, hostUid, 0, 100000);
        manager.TrySetGamePlayerHealth(room.RoomId, hostUid, 100000, out _);
        var biochemist = manager.ListGamePlayers(room.RoomId).Single(p => p.CharacterId != 1);
        var crossbow = manager.GetBotPlayer(biochemist.CharacterId)!.GetGameLoadoutItems().Single(w => w.Subtype == 16);
        var botFeet = World(biochemist.LastPosition!.Value);
        var boltTarget = nav.Points.Where(p => Math.Abs(p.Y - botFeet.Y) < .5f && Vector3.Distance(p, botFeet) > 1f &&
            nav.Visible(botFeet + Vector3.UnitY * 1.3f, p + Vector3.UnitY * 1.1f))
            .MinBy(p => Math.Abs(Vector3.Distance(p, botFeet) - 2f));
        manager.UpdateGamePosition(room.RoomId, hostUid, new((short)(boltTarget.X * 256), (short)(boltTarget.Y * 256),
            (short)(boltTarget.Z * 256), 0, 0, 0, DateTimeOffset.UtcNow));
        var boltBot = ((IList)bots[room.RoomId]!)[0]!;
        boltBot.GetType().GetField("Slot", flags)!.SetValue(boltBot, crossbow.Slot);
        boltBot.GetType().GetField("Target", flags)!.SetValue(boltBot, hostUid);
        aimPointField.SetValue(boltBot, boltTarget + Vector3.UnitY * 1.1f);
        now = Environment.TickCount64;
        boltBot.GetType().GetField("NextShot", flags)!.SetValue(boltBot, now);
        var boltFrame = AttackAt(now);
        var boltCombat = (PracticeRoomManager.SamuraiCombatBatch)frameType.GetProperty("Combat", flags)!.GetValue(boltFrame)!;
        boltCombat.Generation = room.Scores.Generation;
        var boltHits = (IList)frameType.GetProperty("CrossbowHits", flags)!.GetValue(boltFrame)!;
        check(Shots(boltFrame).Count == 1 && boltHits.Count == 1 &&
            ((IList)frameType.GetProperty("Projectiles", flags)!.GetValue(boltFrame)!).Count == 0,
            "AI crossbow schedules direct contact separately from splash projectiles");
        packets.Clear();
        await (Task)broadcast.Invoke(manager, [room.RoomId, boltFrame, new[] { channel }])!;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            lock (packets)
                if (packets.Any(p => BitConverter.ToInt16(p) == 121)) break;
            await Task.Delay(10);
        }
        lock (packets)
        {
            var impacts = packets.Where(p => BitConverter.ToInt16(p) == 121).ToArray();
            check(packets.Count(p => BitConverter.ToInt16(p) == 113) == 1 && impacts is [{ Length: 28 } boltImpact] &&
                boltImpact[4] == 0x7E && boltImpact[6] == biochemist.Uid && boltImpact[7] == hostUid && boltImpact[8] == crossbow.Slot &&
                BitConverter.ToInt32(boltImpact, 24) < 100000 && packets.All(p => BitConverter.ToInt16(p) != 162),
                "AI crossbow relays one shot and one ordinary HP hit without blast lift or effects");
        }
        manager.RemoveRoom(room.RoomId);
    }
}
