using System.Numerics;
using AvatarStar.Server.Utilities;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private const int MaxPendingExplosives = 16;
    private const float MaxReportedBlastTravel = 120f;
    private const float GrenadeGravity = 4.9f;
    private const int ImpactReportGraceMs = 120;
    private const int RocketMinimumImpactWindowMs = 150;
    private const float RocketFlightSpeed = 25.3f;
    private const int RocketEarlyImpactWindowMs = 60;
    private const float RocketEarlyImpactTolerance = .6f;
    private const float BowFlightSpeed = 360f;
    private const int BowFuseReportLeadMs = 250;
    private const float LauncherShellGravity = 18f;
    private const float LauncherRollDrag = 1.6f;
    private const float LauncherShellRadius = .15f;
    private const int LauncherDetonateReportMs = 40;
    private const int LauncherFuseReportLeadMs = 250;
    private const int LauncherDetonateCommand = 0x40;
    private const float LauncherFlightSpeed = 28f;
    private readonly object _explosionLock = new();
    private readonly List<PendingExplosion> _pendingExplosions = [];
    private readonly Dictionary<(PracticeRoomManager.ExplosionOwner, byte), long> _grenadeReadyAt = [];

    private sealed record PendingExplosion(PracticeRoomManager.ExplosionOwner Owner,
        PlayerStore.PlayerState.GameLoadoutItem Item, BlastKind Kind, Vector3 Origin, Vector3 Direction,
        Vector3 EstimatedCenter, int DelayMs, byte AttachedUid = 0, bool ExcludeShooter = false,
        Vector3 ThrowVelocity = default, float ThrowTime = 0f, int EarliestDetonationMs = 0)
    {
        public byte Slot => Item.Slot;
        public long LaunchedAt { get; } = Environment.TickCount64;
        public long? DetonateRequestedAt { get; set; }
        public Vector3? ReportedDisplacement { get; set; }
        public long? ImpactReportedAt { get; set; }
    }

    private void ClearPendingExplosions()
    {
        lock (_explosionLock)
        {
            _pendingExplosions.Clear();
            _grenadeReadyAt.Clear();
        }
    }

    private bool ArmExplosion(PendingExplosion pending, int rearmMs = 0)
    {
        lock (_explosionLock)
        {
            _pendingExplosions.RemoveAll(p => p.Owner != pending.Owner);
            if (_pendingExplosions.Count >= MaxPendingExplosives) return false;
            if (pending.Kind == BlastKind.Grenade)
            {
                var now = Environment.TickCount64;
                foreach (var (key, readyAt) in _grenadeReadyAt.ToArray())
                    if (key.Item1 != pending.Owner || readyAt <= now) _grenadeReadyAt.Remove(key);
                var slot = (pending.Owner, pending.Slot);
                if (_grenadeReadyAt.ContainsKey(slot) || _pendingExplosions.Any(p => p.Slot == pending.Slot)) return false;
                _grenadeReadyAt[slot] = now + rearmMs;
            }
            _pendingExplosions.Add(pending);
            return true;
        }
    }

    private async Task FireExplosiveProjectileAsync(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, PracticeRoomManager.GameShootAction shot, byte clientTargetUid)
    {
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return;
        var kind = item.Resource.StartsWith("crossbow_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Crossbow
            : item.Resource.StartsWith("bow_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Bow
            : item.Resource.StartsWith("grenadelauncher_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Launcher
            : item.Resource.StartsWith("rpg_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Rocket
            : NormalizeGameEquipmentSubtype(item.Subtype) switch
            {
                12 => BlastKind.Bow, 16 => BlastKind.Crossbow, 14 => BlastKind.Launcher, _ => BlastKind.Rocket
            };
        var origin = new Vector3(ActionPoseRawToWorldCoordinate(shot.OriginXRaw),
            ActionPoseRawToWorldCoordinate(shot.OriginYRaw), ActionPoseRawToWorldCoordinate(shot.OriginZRaw));
        var hitRule = ResolveGameWeaponHitRule(item);
        var aim = _practiceRoomManager.ResolveExplosionAim(owner, shot, origin, kind, hitRule.MaxRange, clientTargetUid);
        var speed = kind switch { BlastKind.Launcher => LauncherFlightSpeed, BlastKind.Rocket => RocketFlightSpeed, BlastKind.Bow => BowFlightSpeed, _ => 45f };
        var fuse = aim.Missed && !kind.IsArrow() ? .6f : Vector3.Distance(origin, aim.Center) / speed;
        if (kind == BlastKind.Launcher)
            fuse = ResolveGameWeaponRuntimeStatsForClient(item).ExplodeTime;
        else if (kind.IsArrow() && TryGetWeaponTipNumber(item, "explodeTime", out var configured) && configured > 0f)
            fuse = configured;
        var fuseMs = (int)MathF.Ceiling(Math.Clamp(fuse, 0f, 30f) * 1000f);
        var waitMs = fuseMs + ImpactReportGraceMs;
        if (kind == BlastKind.Rocket)
        {
            // Give the real projectile time to hit even when the estimated ray
            // intersects a nearby wall that the projectile did not actually hit.
            var travelMs = Math.Clamp(hitRule.MaxRange, 12f, 75f) / speed * 1000f;
            waitMs = Math.Max(RocketMinimumImpactWindowMs, (int)travelMs + ImpactReportGraceMs);
        }
        var pending = new PendingExplosion(owner, item, kind, origin, aim.Direction, aim.Center,
            waitMs, kind.IsArrow() ? aim.TargetUid : (byte)0,
            ExcludeShooter: aim.Missed && (kind is BlastKind.Rocket || kind.IsArrow()),
            EarliestDetonationMs: kind.IsArrow() ? fuseMs : 0);
        if (!ArmExplosion(pending)) return;
        RecordAcceptedWeaponShot(room, item, owner);
        // CS106 is the firing frame. Arm and start the flight clock on that frame,
        // independently of the time it takes to send the animation to peers.
        var relay = _practiceRoomManager.BroadcastGameShootAsync(room.RoomId, this, shot);
        _ = RunDelayedExplosionAsync(pending);
        await CloseOpenSkillAbilitiesAsync("packet106-projectile", 15);
        var sent = await relay;
        Log.Information("Channel packet106 <- {Remote}: armed projectile uid={Uid} slot={Slot} resource={Resource} peers={Peers}",
            _remoteLabel, shot.Uid, item.Slot, item.Resource, sent);
    }

    private async Task ThrowGrenadeAsync(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, Vector3 origin, Vector3 velocity, short yaw, short pitch)
    {
        if (!IsFiniteGameVector3(origin.X, origin.Y, origin.Z) ||
            !IsFiniteGameVector3(velocity.X, velocity.Y, velocity.Z) || velocity.LengthSquared() > 60f * 60f ||
            !_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out var feetY)) return;

        // Replay the same timer sent to the client. Contact with the floor only predicts a position.
        var fuse = Math.Clamp(ResolveGameWeaponRuntimeStatsForClient(item).ExplodeTime, .1f, 30f);
        var floor = MathF.Min(feetY ?? origin.Y - 1f, origin.Y - .05f);
        var map = AiNavigation.ForLevel(room.LevelId);
        if (map is not null && map.TryIntersectSegment(origin, origin - Vector3.UnitY * 40f, out var ground, out _))
            floor = MathF.Min(ground.Y, origin.Y - .05f);
        var landTime = (velocity.Y + MathF.Sqrt(velocity.Y * velocity.Y + 2 * GrenadeGravity * (origin.Y - floor))) / GrenadeGravity;
        var airTime = MathF.Min(fuse, landTime);
        var center = GrenadePoint(origin, velocity, airTime);
        center.Y = MathF.Max(floor, center.Y);
        var estimated = ClipGrenadePath(map, origin, velocity, center, airTime, out var wallTime);
        if (wallTime is null && map is not null && airTime >= landTime)
        {
            // A platform at the thrower is not necessarily underneath the projectile.
            // Test a short vertical segment at the projected landing position before using its height.
            if (map.TryIntersectSegment(center + Vector3.UnitY * .5f, center - Vector3.UnitY * 2f, out var landing, out _))
                estimated = landing;
        }
        var pending = new PendingExplosion(owner, item, BlastKind.Grenade, origin, velocity, estimated,
            (int)(fuse * 1000) + ImpactReportGraceMs, ThrowVelocity: velocity, ThrowTime: airTime);
        var rearmMs = (int)(Math.Clamp(ResolveGameWeaponRuntimeStatsForClient(item).CoolDown, 1f, 30f) * 1000);
        if (!ArmExplosion(pending, rearmMs)) return;

        await _practiceRoomManager.BroadcastGrenadeThrowAsync(owner, this, item.Slot, origin, velocity, yaw, pitch);
        _ = RunDelayedExplosionAsync(pending);
        await SendPacket117RemoteReloadActionAsync(owner.Uid);
        _ = RearmGrenadeAsync(pending, rearmMs);
        Log.Information("Channel packet112 <- {Remote}: grenade throw uid={Uid} slot={Slot} blastMs={BlastMs} rearmMs={RearmMs}",
            _remoteLabel, owner.Uid, item.Slot, pending.DelayMs, rearmMs);
    }

    private async Task RunDelayedExplosionAsync(PendingExplosion pending, bool manualDetonation = false)
    {
        try
        {
            var deadline = manualDetonation
                ? pending.DetonateRequestedAt!.Value + LauncherDetonateReportMs
                : pending.LaunchedAt + pending.DelayMs;
            var remaining = deadline - Environment.TickCount64;
            if (remaining > 0) await Task.Delay((int)remaining);
            lock (_explosionLock)
            {
                // A queued right-click has its own report window. Only one path may take a shell.
                if (!manualDetonation && pending.DetonateRequestedAt.HasValue) return;
                if (!_pendingExplosions.Remove(pending)) return;
            }
            if (pending.Kind == BlastKind.Rocket && pending.ReportedDisplacement is null)
            {
                Log.Debug("Rocket impact expired uid={Uid} slot={Slot}", pending.Owner.Uid, pending.Slot);
                return;
            }
            await ExplodeAsync(pending);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Projectile resolution failed for {Remote} slot={Slot}", _remoteLabel, pending.Slot);
        }
    }

    private static Vector3 GrenadePoint(Vector3 origin, Vector3 velocity, float t) =>
        origin + velocity * t - Vector3.UnitY * (.5f * GrenadeGravity * t * t);

    private static Vector3 ClipGrenadePath(AiNavigation? map, Vector3 origin, Vector3 velocity, Vector3 center,
        float duration, out float? collisionTime)
    {
        collisionTime = null;
        if (map is null || duration <= 0f) return center;
        // Fit the linear component to the reported endpoint while keeping the same ballistic curvature.
        velocity += (center - GrenadePoint(origin, velocity, duration)) / duration;
        var previous = origin;
        for (var step = 1; step <= 16; step++)
        {
            var time = duration * step / 16f;
            var next = GrenadePoint(origin, velocity, time);
            var incident = velocity - Vector3.UnitY * (GrenadeGravity * (time - duration / 32f));
            if (map.TryIntersectSegment(previous, next, out var wall, out _, wallsOnly: true, incidentVelocity: incident))
            {
                var fraction = Vector3.Distance(previous, wall) / Vector3.Distance(previous, next);
                collisionTime = duration * (step - 1 + fraction) / 16f;
                return wall;
            }
            previous = next;
        }
        return center;
    }

    private bool IsGrenadeRearming(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (NormalizeGameEquipmentSubtype(item.Subtype) != 10) return false;
        lock (_explosionLock)
            return _grenadeReadyAt.Any(entry => entry.Key.Item2 == item.Slot && entry.Value > Environment.TickCount64);
    }

    private async Task RearmGrenadeAsync(PendingExplosion pending, int rearmMs)
    {
        try
        {
            await Task.Delay(rearmMs);
            if (_currentGameRoom != pending.Owner.Room ||
                !_practiceRoomManager.IsExplosionOwnerCurrent(pending.Owner, this, requireAlive: true) ||
                ResolveLocalLoadoutItem(pending.Slot) != pending.Item) return;
            await SendLocalReloadReadyAsync(pending.Slot, "grenade-rearm");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Grenade rearm failed for {Remote} slot={Slot}", _remoteLabel, pending.Slot);
        }
    }

    private async Task DetonateQueuedLauncherShellAsync(PracticeRoomManager.PracticeRoomSession room, int command)
    {
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return;
        PendingExplosion? pending;
        lock (_explosionLock)
        {
            pending = _pendingExplosions.FirstOrDefault(p => p.Owner == owner && p.Kind == BlastKind.Launcher &&
                !p.DetonateRequestedAt.HasValue);
            if (pending is not null) pending.DetonateRequestedAt = Environment.TickCount64;
        }
        if (pending is null)
        {
            Log.Debug("Channel packet107 <- {Remote}: launcher detonate with no queued shell raw=0x{Raw:X8}",
                _remoteLabel, command);
            return;
        }

        await _practiceRoomManager.BroadcastGrenadeLauncherDetonationAsync(owner, this, command);
        _ = RunDelayedExplosionAsync(pending, manualDetonation: true);
    }

    private async Task<bool> TryHandleExplosionNotifyAsync(byte[] payload, byte slot)
    {
        if (payload.Length != 18 || _currentGameRoom is not { } room ||
            !_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _, requireAlive: false)) return false;
        // CS114 encodes the displacement from the impact back to the launch point.
        var displacement = new Vector3(BitConverter.ToSingle(payload, 5), BitConverter.ToSingle(payload, 9),
            BitConverter.ToSingle(payload, 13));
        if (!IsFiniteGameVector3(displacement.X, displacement.Y, displacement.Z) ||
            displacement.LengthSquared() > MaxReportedBlastTravel * MaxReportedBlastTravel) return false;

        PendingExplosion? pending;
        lock (_explosionLock)
        {
            var candidates = _pendingExplosions.Where(p => p.Owner == owner &&
                (slot == 0 ? p.Kind == BlastKind.Launcher : p.Slot == slot));
            // A 114 acknowledges an explicitly requested detonation first.
            pending = candidates.FirstOrDefault(p => p.DetonateRequestedAt.HasValue) ?? candidates.FirstOrDefault();
            if (pending is { Kind: BlastKind.Launcher, DetonateRequestedAt: null } &&
                Environment.TickCount64 - pending.LaunchedAt < pending.DelayMs - ImpactReportGraceMs - LauncherFuseReportLeadMs)
            {
                // A report from a shell settled by the right-click timeout must not detonate the next shell.
                return false;
            }
            if (pending is null || pending.ReportedDisplacement is not null) return false;
            var now = Environment.TickCount64;
            var ageMs = now - pending.LaunchedAt;
            if (pending.Kind == BlastKind.Bow && ageMs + BowFuseReportLeadMs < pending.EarliestDetonationMs)
            {
                // Repeated 114s from the previous arrow can overlap the next shot after switching slots.
                // Only reports near this arrow's own fuse can override its ray impact.
                return true;
            }
            if (pending.Kind == BlastKind.Rocket)
            {
                var distance = displacement.Length();
                // An old impact report can arrive just after a weapon switch and another shot.
                // Keep the new shot armed unless the early impact is physically reachable.
                if (distance < .0001f || (ageMs < RocketEarlyImpactWindowMs &&
                    distance > RocketFlightSpeed * ageMs / 1000f + RocketEarlyImpactTolerance)) return false;
            }
            pending.ReportedDisplacement = displacement;
            pending.ImpactReportedAt = now;
            if (pending.Kind.IsArrow() && ageMs < pending.EarliestDetonationMs)
                return true;
            _pendingExplosions.Remove(pending);
        }
        await ExplodeAsync(pending);
        return true;
    }

    internal (float Armor, float ArmorPenetration) ResolveExplosionDefense(long characterId) =>
        _playerStore.GetCombatAttributes(characterId);

    private async Task ExplodeAsync(PendingExplosion pending)
    {
        var item = pending.Item;
        var displacement = pending.ReportedDisplacement;
        var center = pending.EstimatedCenter;
        var map = AiNavigation.ForLevel(pending.Owner.Room.LevelId);
        var useImpact = false;
        if (pending.Kind == BlastKind.Launcher)
        {
            var detonatedAt = pending.DetonateRequestedAt ?? pending.ImpactReportedAt ??
                (pending.LaunchedAt + pending.DelayMs - ImpactReportGraceMs);
            var elapsed = Math.Clamp((detonatedAt - pending.LaunchedAt) / 1000f, 0f, 30f);
            useImpact = displacement is { } report && IsLauncherTravelReport(report, elapsed);
            center = useImpact ? pending.Origin - displacement!.Value : ResolveLauncherShellCenter(pending, map, elapsed);
        }
        else if (displacement is { } delta && pending.AttachedUid == 0)
        {
            useImpact = !pending.Kind.IsArrow() || delta.LengthSquared() >= .25f;
            if (useImpact)
            {
                center = pending.Origin - delta;
                if (pending.Kind == BlastKind.Grenade)
                    center = ClipGrenadePath(map, pending.Origin, pending.ThrowVelocity, center, pending.ThrowTime, out _);
            }
            else if (pending.Kind == BlastKind.Bow && map is not null &&
                TryResolveShortBowImpact(map, pending.Origin, pending.Direction, delta, out var nearbyImpact))
            {
                // Bow 114 can carry only the impact axis. Require a nearby world intersection
                // consistent with the shot so a direction alone cannot move the explosion to the shooter.
                center = nearbyImpact;
                useImpact = true;
            }
        }
        var radius = ResolveExplosionRadius(item, pending.Kind);
        var explosion = new WeaponExplosion(pending.Kind, pending.Slot, center, radius, pending.Direction,
            displacement, pending.AttachedUid, pending.ExcludeShooter && !useImpact);
        var (enemyHits, selfPush) = await _practiceRoomManager.ApplyWeaponExplosionAsync(pending.Owner, this,
            explosion, ResolveGameWeaponDamage(item), ResolveGameWeaponHitRule(item));
        Log.Information("Weapon explosion {Resource} uid={Uid} slot={Slot} center={Center} radius={Radius} report={Report} centerFromReport={CenterFromReport} enemyHits={EnemyHits} selfPush={SelfPush}",
            item.Resource, pending.Owner.Uid, pending.Slot, center, radius, displacement, useImpact, enemyHits, selfPush);
    }

    internal static bool IsLauncherTravelReport(Vector3 report, float elapsed)
    {
        var distance = report.Length();
        var nominalTravel = LauncherFlightSpeed * elapsed;
        // The capture distinguishes shell travel from a short push axis once it has flown 3 m.
        return distance >= .5f && (nominalTravel <= 3f || distance >= nominalTravel * .4f);
    }

    private static bool TryResolveShortBowImpact(AiNavigation map, Vector3 origin, Vector3 shotDirection,
        Vector3 report, out Vector3 center)
    {
        center = default;
        if (report.LengthSquared() < .09f) return false;
        var direction = -Vector3.Normalize(report);
        if (Vector3.Dot(shotDirection, direction) < .5f) return false;
        return map.TryIntersectSegment(origin, origin + direction * 3f, out center, out _);
    }

    private static Vector3 ResolveLauncherShellCenter(PendingExplosion pending, AiNavigation? map, float elapsed)
    {
        var progress = LauncherFlightSpeed * elapsed;
        if (map is null)
            return progress < Vector3.Distance(pending.Origin, pending.EstimatedCenter)
                ? pending.Origin + pending.Direction * progress : pending.EstimatedCenter;

        const float simulationStep = 1f / 60f;
        var point = pending.Origin;
        var velocity = pending.Direction * LauncherFlightSpeed;
        while (elapsed > 0f)
        {
            var step = MathF.Min(simulationStep, elapsed);
            elapsed -= step;
            velocity.Y -= LauncherShellGravity * step;
            var next = point + velocity * step;
            if (map.TryIntersectSegment(point, next, out var hit, out var normal))
            {
                // The shell keeps its tangential velocity when it hits a surface.
                if (Vector3.Dot(velocity, normal) > 0f) normal = -normal;
                point = hit + normal * LauncherShellRadius;
                velocity -= normal * Vector3.Dot(velocity, normal);
            }
            else
            {
                point = next;
            }

            if (velocity.Y <= .05f && map.TryIntersectSegment(point + Vector3.UnitY * .25f,
                    point - Vector3.UnitY * .35f, out var floor, out var floorNormal) && MathF.Abs(floorNormal.Y) > .55f)
            {
                point.Y = floor.Y + LauncherShellRadius;
                velocity.Y = MathF.Max(0f, velocity.Y);
                velocity *= MathF.Exp(-LauncherRollDrag * step);
                if (velocity.LengthSquared() < 1f) break;
            }
        }
        return point;
    }

    internal static PracticeRoomManager.GamePosition BuildBlastPosition(Vector3 point) =>
        new(WorldToRawCoordinate(point.X), WorldToRawCoordinate(point.Y), WorldToRawCoordinate(point.Z),
            null, null, null, DateTimeOffset.UtcNow);

    private static PracticeRoomManager.GameMovementDelta ApplyBlastPosition(
        PracticeRoomManager.GameMovementDelta movement, PracticeRoomManager.GamePosition position)
    {
        const byte positionFlag = 0x04;
        var original = movement.OptionalPayload;
        var offset = ((movement.Flags & 0x01) != 0 ? 1 : 0) + ((movement.Flags & 0x08) != 0 ? 2 : 0);
        var existingSize = (movement.Flags & positionFlag) != 0 ? 6 : 0;
        var payload = new byte[original.Length - existingSize + 6];
        original.AsSpan(0, offset).CopyTo(payload);
        var coordinates = payload.AsSpan(offset, 6);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(coordinates, position.XRaw);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(coordinates[2..], position.YRaw);
        System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(coordinates[4..], position.ZRaw);
        original.AsSpan(offset + existingSize).CopyTo(payload.AsSpan(offset + 6));
        return movement with { Flags = (byte)(movement.Flags | positionFlag), OptionalPayload = payload };
    }

    internal Task SendGrenadeThrowEchoAsync(byte uid, byte slot, Vector3 origin, Vector3 velocity, short yaw, short pitch)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(119);
        writer.WriteByte(uid);
        writer.WriteByte(slot);
        writer.WriteFloat(origin.X);
        writer.WriteFloat(origin.Y);
        writer.WriteFloat(origin.Z);
        writer.WriteFloat(velocity.X);
        writer.WriteFloat(velocity.Y);
        writer.WriteFloat(velocity.Z);
        writer.WriteShort(yaw);
        writer.WriteShort(pitch);
        return SendPacketAsync(writer);
    }

    private async Task SendWeaponExplosionImpactAsync(PracticeRoomManager.GameDamageAction hit,
        PracticeRoomManager.GameExplosionImpact impact)
    {
        var vitals = default(PracticeRoomManager.GameActorVitals);
        var hasVitals = _currentGameRoom is { } room &&
            _practiceRoomManager.TryGetGameActorVitals(room.RoomId, hit.VictimUid, out vitals);
        await SendExplosion121Async(hit.AttackerUid, hit.VictimUid, hit.VictimHealth,
            hit.Killed ? 0 : vitals.Shield, hit.Killed, impact, "damage");
        if (!hit.Killed && hit.VictimUid == _localGameUid && hasVitals)
            await SendGameActorVitalsAsync(hit.VictimUid, vitals);
    }

    internal async Task SendBlastPushOnlyAsync(int roomId, PracticeRoomManager.GameBlastPush blast)
    {
        if (_currentGameRoom?.RoomId != roomId || blast.VictimUid != _localGameUid ||
            !_practiceRoomManager.TryGetGameActorVitals(roomId, blast.VictimUid, out var vitals) || vitals.Health <= 0) return;

        // Use the native launch shape with unchanged health and shield and zero kill flags.
        // This event stays out of the combat damage path, including guard, poison and scoring.
        await SendExplosion121Async(blast.AttackerUid, blast.VictimUid, vitals.Health, vitals.Shield,
            false, blast.Impact, "push-only");
        await SendGameActorVitalsAsync(blast.VictimUid, vitals);
        if (vitals.ShieldSeconds > 0f)
            await SendProfessionShieldEffectAsync(blast.VictimUid, blast.VictimUid, vitals.ShieldSeconds);
    }

    private static short ToGameShieldWord(int shield) => unchecked((short)Math.Clamp(shield, 0, ushort.MaxValue));

    private async Task SendExplosion121Async(byte attackerUid, byte victimUid, int health, int shield, bool killed,
        PracticeRoomManager.GameExplosionImpact impact, string reason)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(121);
        writer.WriteByte(0x00);
        writer.WriteByte(0x70);
        writer.WriteByte(0x4E);
        writer.WriteByte(0x0F);
        writer.WriteByte(attackerUid);
        writer.WriteByte(victimUid);
        writer.WriteByte(impact.Slot);
        writer.WriteByte(0);
        // In capture #650 this word is 0x024c, matching the active shield in #239.
        writer.WriteShort(ToGameShieldWord(shield));
        for (var i = 0; i < 4; i++) writer.WriteShort(killed ? (short)1 : (short)0);
        writer.WriteInt(health);
        var first = impact.FirstVelocity;
        WriteCompressedVector3(writer, first.X, first.Y, first.Z);
        var push = impact.Push;
        WriteCompressedVector3(writer, push.X, push.Y, push.Z);
        await SendPacketAsync(writer);
        if (victimUid == _localGameUid)
            Log.Information("Blast 121 -> {Remote}: attacker={Attacker} victim={Victim} slot={Slot} mode={Mode} health={Health} shield={Shield} v1={First} v2={Push}",
                _remoteLabel, attackerUid, victimUid, impact.Slot, reason, health, shield, first, push);
    }

    internal static float ResolveExplosionRadius(PlayerStore.PlayerState.GameLoadoutItem item, BlastKind kind)
    {
        if (!TryGetWeaponTipNumber(item, "distance", out var radius) || radius < 0f)
            return kind switch { BlastKind.Crossbow => 0f, BlastKind.Bow => 4f, BlastKind.Launcher => 4.5f, _ => 5f };
        var addition = (float)WeaponUpgrades.Value(ResolveWeaponAddition(item), WeaponUpgrades.BlastRadius);
        return Math.Clamp(NormalizeWeaponDistance(radius + addition), 0f, 30f);
    }

}
