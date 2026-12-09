using System.Numerics;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private const float BotLauncherMinimumLift = 1.5f;

    internal readonly record struct ExplosionOwner(PracticeRoomSession Room, long Generation, byte Uid, object PlayerIdentity);
    internal readonly record struct GameExplosionImpact(byte Slot, Vector3 FirstVelocity, Vector3 Push,
        int AttackerKills = 0, int VictimDeaths = 0, int AttackerDamageDealt = 0);
    internal readonly record struct GameBlastPush(byte AttackerUid, byte VictimUid, GameExplosionImpact Impact);

    internal sealed record BlastMotion(GamePlayerRuntime Player, long Generation, Vector3 Start, Vector3 Velocity)
    {
        public GamePosition? Position { get; set; }
        public long? LandingExpiresAt { get; set; }
    }

    internal bool TryGetBlastMotionPosition(PracticeRoomSession room, byte uid, out GamePosition position)
    {
        lock (_lock)
        {
            position = default;
            if (!_roomsById.TryGetValue(room.RoomId, out var current) || !ReferenceEquals(room, current) ||
                room.RoomState != 2 || room.Scores.Result is not null ||
                !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players) ||
                !players.TryGetValue(uid, out var player) || player.CurrentHealth <= 0 ||
                player.ActiveBlastMotion is not { Position: { } sample } motion ||
                motion.Generation != room.Scores.Generation) return false;

            if (motion.LandingExpiresAt is { } expiresAt && expiresAt <= Environment.TickCount64)
            {
                player.ActiveBlastMotion = null;
                return false;
            }
            position = sample;
            return true;
        }
    }

    internal bool TryGetExplosionOwner(PracticeRoomSession room, PracticeRoomChannelProtocol source, byte uid,
        out ExplosionOwner owner, out float? feetY, bool requireAlive = true)
    {
        lock (_lock)
        {
            owner = default;
            feetY = null;
            if (!_roomsById.TryGetValue(room.RoomId, out var current) || !ReferenceEquals(room, current) ||
                room.RoomState != 2 || room.Scores.Result is not null ||
                !_gameChannelsByRoomId.TryGetValue(room.RoomId, out var channels) ||
                !channels.TryGetValue(source, out var registeredUid) || registeredUid != uid ||
                !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players) ||
                !players.TryGetValue(uid, out var player) || (requireAlive && player.CurrentHealth <= 0) ||
                ResolveGamePlayerTeamId(room, player) == GameTeamSpectator) return false;

            owner = new(room, room.Scores.Generation, uid, player);
            if (player.LastPosition is { } position) feetY = MovementPositionToWorld(position).Y;
            return true;
        }
    }

    internal bool IsExplosionOwnerCurrent(ExplosionOwner owner, PracticeRoomChannelProtocol source, bool requireAlive) =>
        TryGetExplosionOwner(owner.Room, source, owner.Uid, out var current, out _, requireAlive) && current == owner;

    internal async Task BroadcastGrenadeThrowAsync(ExplosionOwner owner, PracticeRoomChannelProtocol source,
        byte slot, Vector3 origin, Vector3 velocity, short yaw, short pitch)
    {
        PracticeRoomChannelProtocol[] targets;
        var roomId = owner.Room.RoomId;
        lock (_lock)
        {
            if (!IsExplosionOwnerCurrent(owner, source, requireAlive: true)) return;
            targets = _gameChannelsByRoomId[roomId].Keys.ToArray();
        }
        foreach (var target in targets)
        {
            try
            {
                await target.SendGrenadeThrowEchoAsync(owner.Uid, slot, origin, velocity, yaw, pitch);
            }
            catch
            {
                UnregisterGameChannel(roomId, target, out _);
            }
        }
    }

    internal async Task BroadcastGrenadeLauncherDetonationAsync(ExplosionOwner owner,
        PracticeRoomChannelProtocol source, int command)
    {
        PracticeRoomChannelProtocol[] targets;
        var roomId = owner.Room.RoomId;
        lock (_lock)
        {
            if (!IsExplosionOwnerCurrent(owner, source, requireAlive: true)) return;
            targets = _gameChannelsByRoomId[roomId].Keys.ToArray();
        }
        foreach (var target in targets)
        {
            try
            {
                await target.SendPacket114GameActionScalarAckAsync(command, "grenade-launcher-detonation");
            }
            catch
            {
                UnregisterGameChannel(roomId, target, out _);
            }
        }
    }

    internal bool TryRoutePeerBlastReport(PracticeRoomSession room, PracticeRoomChannelProtocol reporter,
        byte reporterUid, byte attackerUid, byte slot, Vector3 displacement)
    {
        PracticeRoomChannelProtocol? attacker;
        ExplosionOwner owner;
        Vector3 feet;
        lock (_lock)
        {
            if (!TryGetExplosionOwner(room, reporter, reporterUid, out var victim, out _, requireAlive: false) ||
                victim.PlayerIdentity is not GamePlayerRuntime player || !TryGetExplosionFeet(player, out feet)) return false;
            attacker = _gameChannelsByRoomId[room.RoomId].FirstOrDefault(entry => entry.Value == attackerUid).Key;
            if (attacker is null || !TryGetExplosionOwner(room, attacker, attackerUid, out owner, out _, requireAlive: false))
                return false;
        }
        return attacker.TryRecordPeerBlastReport(owner, reporterUid, feet, slot, displacement);
    }

    internal readonly record struct ExplosionAim(Vector3 Direction, Vector3 Center, byte TargetUid, bool Missed);

    internal ExplosionAim ResolveExplosionAim(ExplosionOwner owner, GameShootAction shot, Vector3 origin,
        BlastKind kind, float maxRange, byte clientTargetUid)
    {
        var direction = ResolveExplosiveShotDirection(shot, kind);
        var map = AiNavigation.ForLevel(owner.Room.LevelId);
        var arrow = kind.IsArrow();
        // The panel's arrow distance is the splash radius, not the distance the arrow can fly.
        var range = arrow ? 75f : Math.Clamp(maxRange, 12f, 75f);
        var rayEnd = origin + direction * range;
        var hitWorld = false;
        if (map is not null && map.TryIntersectSegment(origin, rayEnd, out var hit, out _))
        {
            rayEnd = hit;
            hitWorld = true;
        }
        else if (arrow && direction.Y < -.05f && map is not null &&
            map.TryIntersectSegment(origin + Vector3.UnitY * .25f, origin - Vector3.UnitY * .35f,
                out var nearbyFloor, out var floorNormal) && MathF.Abs(floorNormal.Y) > .55f)
        {
            // CS106 may start at the player's feet. If the ray starts on the floor triangle,
            // its endpoint inset filters that triangle out. A short vertical probe recovers it.
            rayEnd = nearbyFloor;
            hitWorld = true;
        }
        var limit = Vector3.Distance(origin, rayEnd);
        lock (_lock)
        {
            if (_gamePlayersByRoomId.TryGetValue(owner.Room.RoomId, out var players))
            {
                byte foundUid = 0;
                var foundBody = default(Vector3);
                var closest = limit;
                foreach (var target in players.Values)
                {
                    if (target.Uid == owner.Uid || target.CurrentHealth <= 0 ||
                        ResolveGamePlayerTeamId(owner.Room, target) == GameTeamSpectator ||
                        !TryGetExplosionFeet(target, out var feet)) continue;

                    var body = feet + Vector3.UnitY * .9f;
                    var delta = body - origin;
                    if (!arrow && target.Uid == clientTargetUid && delta.LengthSquared() <= range * range &&
                        (map?.Visible(origin, body) ?? true)) return new(direction, body, target.Uid, false);

                    var along = Vector3.Dot(delta, direction);
                    if (along <= .05f || along >= closest) continue;
                    var probe = origin + direction * along;
                    if (probe.Y < feet.Y + .05f || probe.Y > feet.Y + 1.75f ||
                        Vector3.DistanceSquared(probe, body) > 1f) continue;
                    closest = along;
                    foundUid = target.Uid;
                    foundBody = body;
                }
                if (foundUid != 0) return new(direction, foundBody, foundUid, false);
            }
        }
        return hitWorld ? new(direction, rayEnd, 0, false)
            : new(direction, origin + direction * (arrow ? 12f : 3f), 0, true);
    }

    internal static Vector3 ResolveExplosiveShotDirection(GameShootAction shot, BlastKind kind) =>
        ResolveProjectileShotDirection(shot, positivePitch: kind.IsArrow());

    private static Vector3 ResolveProjectileShotDirection(GameShootAction shot, bool positivePitch)
    {
        var vector = NormalizeOrZero(shot.VectorX, shot.VectorY, shot.VectorZ);
        if (vector.LengthSquared > 0f) return new(vector.X, vector.Y, vector.Z);

        // CS106 packs signed pitch first and yaw second. The projectile yaw uses
        // the four-degree phase observed in the reference capture calibration.
        const float yawUnitsPerTurn = 49152f;
        const float yawOffset = 4f * MathF.PI / 180f;
        var yaw = shot.Facing1Raw * (2f * MathF.PI / yawUnitsPerTurn) + yawOffset;
        var pitch = Math.Clamp(shot.Facing0Raw / 8192f, -1.2f, 1.2f);
        var vertical = positivePitch ? MathF.Sin(pitch) : -MathF.Sin(pitch);
        var horizontal = MathF.Cos(pitch);
        return new(MathF.Sin(yaw) * horizontal, vertical, MathF.Cos(yaw) * horizontal);
    }

    private static bool TryGetExplosionFeet(GamePlayerRuntime player, out Vector3 feet)
    {
        if (!TryResolveProximityWorldPosition(player, false, out var point))
        {
            feet = default;
            return false;
        }
        feet = new Vector3(point.X, point.Y, point.Z);
        return true;
    }

    internal async Task<(int EnemyHits, bool SelfPush)> ApplyWeaponExplosionAsync(ExplosionOwner owner,
        PracticeRoomChannelProtocol? source, WeaponExplosion explosion, int damage, GameDamageHitRule rule)
    {
        var room = owner.Room;
        var map = AiNavigation.ForLevel(room.LevelId);
        var batch = new SamuraiCombatBatch { Generation = owner.Generation };
        lock (_lock)
        {
            var current = source is not null
                ? IsExplosionOwnerCurrent(owner, source, requireAlive: false)
                : IsBotExplosionOwnerCurrentNoLock(owner);
            if (!current) return (0, false);
            var players = _gamePlayersByRoomId[room.RoomId];
            var attacker = players[owner.Uid];
            var team = ResolveGamePlayerTeamId(room, attacker);
            var channels = _gameChannelsByRoomId[room.RoomId];
            var now = Environment.TickCount64;
            var center = explosion.Center;
            if (explosion.Kind.IsArrow() && explosion.AttachedUid != 0 &&
                players.TryGetValue(explosion.AttachedUid, out var attached) &&
                attached.CurrentHealth > 0 && TryGetExplosionFeet(attached, out var attachedFeet))
                center = attachedFeet + Vector3.UnitY * .9f;

            // A single shot rolls its direct-damage base once, before each target's falloff and mitigation.
            var baseDamage = attacker.Samurai.WeaponDamage(damage, now);
            baseDamage = attacker.Profession.ApplyCritical(baseDamage, rule.CriticalRate, rule.CriticalMultiplier,
                Random.Shared.NextDouble(), rule.WeaponSubtype);
            var penetration = attacker.CombatAttributesInitialized ? attacker.ArmorPenetration :
                source?.ResolveExplosionDefense(attacker.CharacterId).ArmorPenetration ?? attacker.ArmorPenetration;
            foreach (var victim in players.Values.OrderBy(player => player.Uid))
            {
                var self = ReferenceEquals(attacker, victim);
                var victimTeam = ResolveGamePlayerTeamId(room, victim);
                if (victim.CurrentHealth <= 0 || victimTeam == GameTeamSpectator ||
                    !TryGetExplosionFeet(victim, out var feet))
                {
                    if (self) Log.Information("Blast self push skipped uid={Uid} slot={Slot}: no living target position",
                        victim.Uid, explosion.Slot);
                    continue;
                }
                var stuck = explosion.Kind.IsArrow() && victim.Uid == explosion.AttachedUid;
                var distance = stuck ? 0f : Vector3.Distance(feet, center);
                if (!stuck && (explosion.Radius <= 0f || distance > explosion.Radius))
                {
                    if (self) Log.Information("Blast self push skipped uid={Uid} slot={Slot} feet={Feet} center={Center} d={Distance:F2} radius={Radius:F2}: outside radius",
                        victim.Uid, explosion.Slot, feet, center, distance, explosion.Radius);
                    continue;
                }

                var enemy = !self && IsEnemyTeam(team, victimTeam);
                // A zero-radius arrow has direct damage but no splash to push an ally.
                if (stuck && explosion.Radius <= 0f && !enemy) continue;

                var wallFactor = distance >= 3f && map is not null && !map.BlastPathClear(center, feet) ? .35f : 1f;
                var push = explosion.ResolvePush(map, center, feet, distance, wallFactor, self, enemy, out var suppression);
                // A weak bot launcher splash would lift by less than 7 cm, but the client still
                // enters its airborne state. Keep the horizontal impulse without the tiny hop.
                if (source is null && !self && explosion.Kind == BlastKind.Launcher && push.Y < BotLauncherMinimumLift)
                    push.Y = 0f;
                // The first vector is actor-specific. A report from the shooter is never the
                // victim's predicted push, even when that report placed the shared blast center.
                var firstVelocity = (self ? explosion.ReportedDisplacement :
                    explosion.GrenadePeerDisplacements?.GetValueOrDefault(victim.Uid) ??
                    (victim.Uid == explosion.PeerVictimUid ? explosion.PeerDisplacement : null)) ?? Vector3.Zero;
                var impact = new GameExplosionImpact(explosion.Slot, firstVelocity, push);
                var hasPush = push.LengthSquared() > .000001f;
                var nativePush = channels.ContainsValue(victim.Uid) && !(self && explosion.Kind == BlastKind.Bow);
                if (hasPush)
                {
                    victim.ActiveBlastMotion = null;
                    if (push.Y > 0f) victim.Fall.TrackExplosionLaunch(feet.Y, now);
                }
                if (self)
                    Log.Information("Blast self push uid={Uid} slot={Slot} feet={Feet} center={Center} d={Distance:F2} radius={Radius:F2} push={Push} route={Route}",
                        victim.Uid, explosion.Slot, feet, center, distance, explosion.Radius, push,
                        suppression ?? (hasPush ? nativePush ? "121" : "110" : "zero-push"));

                if (!enemy)
                {
                    if (hasPush && nativePush)
                        batch.NativeBlastPushes.Add(new(owner.Uid, victim.Uid, impact));
                    else if (hasPush)
                        QueueBlastMotion(victim, owner.Generation, feet, push, batch);
                    continue;
                }

                var falloff = stuck ? 1f : MathF.Max(.35f, 1f - distance / explosion.Radius);
                var armor = victim.CombatAttributesInitialized ? victim.Armor :
                    source?.ResolveExplosionDefense(victim.CharacterId).Armor ?? victim.Armor;
                var splashDamage = Math.Max(1, (int)MathF.Round(baseDamage * falloff * wallFactor));
                var adjustedDamage = PlayerStore.ApplyArmorToDamage(splashDamage, armor, penetration);
                var previousHealth = victim.CurrentHealth;
                var result = ApplyCombatDamageNoLock(room, attacker, victim, adjustedDamage, true, null, batch, now,
                    players, hitRule: rule, explosion: impact, weaponDamagePrepared: true);
                Log.Information("Blast damage room={RoomId} attacker={Attacker} victim={Victim} slot={Slot} attached={Attached} d={Distance:F2} radius={Radius:F2} baseDamage={BaseDamage} falloff={Falloff:F2} wall={Wall:F2} armor={Armor:F1} arp={Penetration:F1} afterArmor={AfterArmor} hpLost={HpLost} hp={Before}->{After} push={Push}",
                    room.RoomId, owner.Uid, victim.Uid, explosion.Slot, stuck, distance, explosion.Radius, baseDamage, falloff,
                    wallFactor, armor, penetration, adjustedDamage, previousHealth - result.VictimHealth, previousHealth, result.VictimHealth, push);
                if (!nativePush && hasPush && victim.CurrentHealth > 0)
                    QueueBlastMotion(victim, owner.Generation, feet, push, batch);
                if (room.Scores.Result is not null) break;
            }
            // Damage is broadcast before the push-only frames. Use the final counters
            // for those frames so a simultaneous self push cannot rewind the HUD.
            for (var i = 0; i < batch.NativeBlastPushes.Count; i++)
            {
                var launch = batch.NativeBlastPushes[i];
                batch.NativeBlastPushes[i] = launch with
                {
                    Impact = CaptureExplosionImpactNoLock(room, attacker, players[launch.VictimUid], launch.Impact)
                };
            }
        }
        if (batch.Damage.Count == 0 && batch.NativeBlastPushes.Count == 0 && batch.BlastMotions.Count == 0) return (0, false);
        await BroadcastSamuraiCombatAsync(room.RoomId, batch);
        return (batch.Damage.Count, batch.NativeBlastPushes.Any(p => p.VictimUid == owner.Uid) ||
            batch.BlastMotions.Any(p => p.Player.Uid == owner.Uid));
    }

    private static GameExplosionImpact CaptureExplosionImpactNoLock(PracticeRoomSession room, GamePlayerRuntime attacker,
        GamePlayerRuntime victim, GameExplosionImpact impact) => impact with
    {
        AttackerKills = room.Scores.Players.GetValueOrDefault(attacker.CharacterId).Kills,
        VictimDeaths = room.Scores.Players.GetValueOrDefault(victim.CharacterId).Deaths,
        AttackerDamageDealt = room.Scores.DamageDealt.GetValueOrDefault(attacker.CharacterId)
    };

    private static void QueueBlastMotion(GamePlayerRuntime victim, long generation, Vector3 feet, Vector3 push,
        SamuraiCombatBatch batch)
    {
        var motion = new BlastMotion(victim, generation, feet, push);
        victim.ActiveBlastMotion = motion;
        batch.BlastMotions.Add(motion);
    }

    private async Task RunBlastMotionAsync(PracticeRoomSession room, BlastMotion motion)
    {
        const int stepMs = 40;
        const float step = stepMs / 1000f;
        const float characterGravity = WeaponExplosion.CharacterGravity;
        const int landingEchoWindowMs = 160;
        var player = motion.Player;
        RoomBot? bot;
        lock (_lock) bot = _botsByRoom.GetValueOrDefault(room.RoomId)?.FirstOrDefault(candidate => candidate.Uid == player.Uid);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(stepMs));
            if (bot is not null) await timer.WaitForNextTickAsync();
            var map = AiNavigation.ForLevel(room.LevelId);
            var point = motion.Start;
            var velocity = motion.Velocity;
            var fallbackFloor = point.Y;
            if (map is not null && map.TryIntersectSegment(point + Vector3.UnitY * .25f, point - Vector3.UnitY * 24f,
                    out var ground, out _)) fallbackFloor = MathF.Min(fallbackFloor, ground.Y);

            var apexY = point.Y;
            for (var frame = 0; frame < 75; frame++)
            {
                var next = point + velocity * step - Vector3.UnitY * (.5f * characterGravity * step * step);
                velocity.Y -= characterGravity * step;
                var bodyOffset = Vector3.UnitY * .9f;
                if (map is not null && map.TryIntersectSegment(point + bodyOffset, next + bodyOffset, out _, out _, wallsOnly: true))
                {
                    next.X = point.X;
                    next.Z = point.Z;
                    velocity.X = 0f;
                    velocity.Z = 0f;
                }
                var landed = false;
                if (velocity.Y <= 0f)
                {
                    if (map is not null && map.TryIntersectSegment(point + Vector3.UnitY * .04f, next - Vector3.UnitY * .03f,
                            out var landing, out var surface) && MathF.Abs(surface.Y) > .35f)
                    {
                        next.Y = landing.Y;
                        landed = true;
                    }
                    else if (next.Y <= fallbackFloor)
                    {
                        next.Y = fallbackFloor;
                        landed = true;
                    }
                }
                else if (map is not null && map.TryIntersectSegment(point + bodyOffset, next + bodyOffset,
                             out var ceiling, out var ceilingNormal) && MathF.Abs(ceilingNormal.Y) > .35f)
                {
                    next.Y = MathF.Max(point.Y, ceiling.Y - bodyOffset.Y - .03f);
                    velocity.Y = 0f;
                }

                apexY = MathF.Max(apexY, next.Y);
                var position = PracticeRoomChannelProtocol.BuildBlastPosition(next);
                PracticeRoomChannelProtocol[] botViewers;
                GameMovementDelta? botMovement = null;
                SamuraiCombatBatch? fallBatch = null;
                lock (_lock)
                {
                    if (!_roomsById.TryGetValue(room.RoomId, out var current) || !ReferenceEquals(room, current) ||
                        room.RoomState != 2 || room.Scores.Generation != motion.Generation || room.Scores.Result is not null ||
                        !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var roster) ||
                        !roster.TryGetValue(player.Uid, out var active) || !ReferenceEquals(active, player) ||
                        !ReferenceEquals(player.ActiveBlastMotion, motion) || player.CurrentHealth <= 0 ||
                        !_gameChannelsByRoomId.TryGetValue(room.RoomId, out var channels)) return;

                    motion.Position = position;
                    player.LastPosition = position with
                    {
                        YawRaw = player.LastPosition?.YawRaw,
                        Facing0Raw = player.LastPosition?.Facing0Raw,
                        Facing1Raw = player.LastPosition?.Facing1Raw
                    };
                    // Bow self-push uses the next movement acknowledgement. Actors without a
                    // channel need a standalone movement stream for observers.
                    botViewers = channels.ContainsValue(player.Uid) ? [] :
                        channels.Keys.Where(channel => bot is null || _botReadyChannels.Contains(channel)).ToArray();
                    if (botViewers.Length > 0)
                    {
                        if (bot is not null)
                        {
                            botMovement = BuildBotMovement(bot, player.LastPosition.Value, landed ? (byte)0x02 : (byte)0,
                                Environment.TickCount64, stepMs);
                        }
                        else
                        {
                            var (flags, payload) = PracticeRoomChannelProtocol.BuildTeleportMovementPayload(position);
                            botMovement = new(player.Uid, (byte)MathF.Round(stepMs * 255f / 1000f), flags, payload, position.LastSeenAt);
                        }
                        UpdateGameMovement(room.RoomId, botMovement);
                    }
                    if (landed)
                    {
                        var now = Environment.TickCount64;
                        if (bot is null) motion.LandingExpiresAt = now + landingEchoWindowMs;
                        var channel = channels.FirstOrDefault(entry => entry.Value == player.Uid).Key;
                        if (channel is not null)
                        {
                            var landing = new FallLanding(apexY - next.Y, now, AfterExplosion: true);
                            fallBatch = SettleGameFallNoLock(room, channel, player, player.Fall.CompleteLanding(landing, now), now, "blast-motion");
                        }
                    }
                }
                if (botMovement is not null)
                {
                    await room.BotMovementGate.WaitAsync();
                    try
                    {
                        lock (_lock)
                            if (!_roomsById.TryGetValue(room.RoomId, out var current) || !ReferenceEquals(room, current) ||
                                room.Scores.Generation != motion.Generation || room.Scores.Result is not null ||
                                !ReferenceEquals(player.ActiveBlastMotion, motion) || player.CurrentHealth <= 0) return;
                        foreach (var channel in botViewers)
                        {
                            try { await channel.SendPacket110GameMovementAsync(botMovement); }
                            catch { UnregisterGameChannel(room.RoomId, channel, out _); }
                        }
                    }
                    finally { room.BotMovementGate.Release(); }
                }
                if (landed)
                {
                    if (fallBatch is not null) await BroadcastSamuraiCombatAsync(room.RoomId, fallBatch);
                    if (bot is null) await Task.Delay(landingEchoWindowMs);
                    return;
                }
                point = next;
                await timer.WaitForNextTickAsync();
            }
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(player.ActiveBlastMotion, motion))
                {
                    if (bot is not null)
                    {
                        bot.Route.Clear();
                        bot.Goal = -1;
                        bot.BlockedTicks = 0;
                        bot.NextPlan = 0;
                    }
                    player.ActiveBlastMotion = null;
                }
            }
        }
    }
}
