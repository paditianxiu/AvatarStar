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
        Vector3 ThrowVelocity = default, float ThrowTime = 0f)
    {
        public byte Slot => Item.Slot;
        public long LaunchedAt { get; } = Environment.TickCount64;
        public long? DetonateRequestedAt { get; set; }
        public Vector3? ReportedDisplacement { get; set; }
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
        var speed = kind switch { BlastKind.Launcher => LauncherFlightSpeed, BlastKind.Rocket => 25.3f, BlastKind.Bow => 360f, _ => 45f };
        var fuse = aim.Missed && !kind.IsArrow() ? .6f : Vector3.Distance(origin, aim.Center) / speed;
        if (kind == BlastKind.Launcher)
            fuse = ResolveGameWeaponRuntimeStatsForClient(item).ExplodeTime;
        else if (kind.IsArrow() && TryGetWeaponTipNumber(item, "explodeTime", out var configured) && configured > 0f)
            fuse = configured;
        var pending = new PendingExplosion(owner, item, kind, origin, aim.Direction, aim.Center,
            (int)(Math.Clamp(fuse, .05f, 30f) * 1000) + ImpactReportGraceMs, kind.IsArrow() ? aim.TargetUid : (byte)0,
            ExcludeShooter: aim.Missed && (kind is BlastKind.Rocket || kind.IsArrow()));
        if (!ArmExplosion(pending)) return;
        var sent = await _practiceRoomManager.BroadcastGameShootAsync(room.RoomId, this, shot);
        _ = RunDelayedExplosionAsync(pending);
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
            await Task.Delay(manualDetonation ? LauncherDetonateReportMs : pending.DelayMs);
            lock (_explosionLock)
            {
                // A queued right-click has its own report window. Only one path may take a shell.
                if (!manualDetonation && pending.DetonateRequestedAt.HasValue) return;
                if (!_pendingExplosions.Remove(pending)) return;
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
            pending = candidates.FirstOrDefault();
            if (pending is { Kind: BlastKind.Launcher, DetonateRequestedAt: null } &&
                Environment.TickCount64 - pending.LaunchedAt < pending.DelayMs - ImpactReportGraceMs - LauncherFuseReportLeadMs)
            {
                // A report from a shell settled by the right-click timeout must not detonate the next shell.
                return false;
            }
            if (pending is null || pending.ReportedDisplacement is not null) return false;
            pending.ReportedDisplacement = displacement;
            if (pending.Kind.IsArrow()) return true;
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
        if (displacement is { } delta && pending.AttachedUid == 0)
        {
            center = pending.Origin - delta;
            if (pending.Kind == BlastKind.Grenade)
                center = ClipGrenadePath(AiNavigation.ForLevel(pending.Owner.Room.LevelId), pending.Origin,
                    pending.ThrowVelocity, center, pending.ThrowTime, out _);
        }
        else if (displacement is null && pending.DetonateRequestedAt is { } requestedAt)
        {
            // Without a report, clamp the fallback point to the distance travelled when clicked.
            var travelled = LauncherFlightSpeed * Math.Max(0, requestedAt - pending.LaunchedAt) / 1000f;
            if (travelled < Vector3.Distance(pending.Origin, center))
                center = pending.Origin + pending.Direction * travelled;
        }
        var radius = TryGetWeaponTipNumber(item, "distance", out var rawRadius) && rawRadius >= 0f
            ? Math.Clamp(NormalizeWeaponDistance(rawRadius), 0f, 30f)
            : pending.Kind switch { BlastKind.Crossbow => 0f, BlastKind.Bow => 4f, BlastKind.Launcher => 4.5f, _ => 5f };
        var explosion = new WeaponExplosion(pending.Kind, pending.Slot, center, radius, pending.Direction,
            displacement, pending.AttachedUid, (displacement is null || pending.Kind.IsArrow()) && pending.ExcludeShooter);
        var (enemyHits, selfPush) = await _practiceRoomManager.ApplyWeaponExplosionAsync(pending.Owner, this,
            explosion, ResolveGameWeaponDamage(item), ResolveGameWeaponHitRule(item));
        Log.Information("Weapon explosion {Resource} uid={Uid} slot={Slot} center={Center} radius={Radius} reported={Reported} enemyHits={EnemyHits} selfPush={SelfPush}",
            item.Resource, pending.Owner.Uid, pending.Slot, center, radius, displacement.HasValue, enemyHits, selfPush);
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
        var vitals = default(PracticeRoomManager.BlastVitals);
        var hasVitals = _currentGameRoom is { } room &&
            _practiceRoomManager.TryGetBlastVitals(room.RoomId, hit.VictimUid, out vitals);
        await SendExplosion121Async(hit.AttackerUid, hit.VictimUid, hit.VictimHealth,
            hit.Killed ? 0 : vitals.Shield, hit.Killed, impact, "damage");
        if (!hit.Killed && hit.VictimUid == _localGameUid && hasVitals)
            await SendBlastVitalsAsync(hit.VictimUid, vitals);
    }

    internal async Task SendBlastPushOnlyAsync(int roomId, PracticeRoomManager.GameBlastPush blast)
    {
        if (_currentGameRoom?.RoomId != roomId || blast.VictimUid != _localGameUid ||
            !_practiceRoomManager.TryGetBlastVitals(roomId, blast.VictimUid, out var vitals) || vitals.Health <= 0) return;

        // Use the native launch shape with unchanged health and shield and zero kill flags.
        // This event stays out of the combat damage path, including guard, poison and scoring.
        await SendExplosion121Async(blast.AttackerUid, blast.VictimUid, vitals.Health, vitals.Shield,
            false, blast.Impact, "push-only");
        await SendBlastVitalsAsync(blast.VictimUid, vitals);
        if (vitals.ShieldSeconds > 0f)
        {
            using var shield = new PacketWriter();
            shield.WriteShort(162);
            shield.WriteShort(0x0001);
            shield.WriteShort(0x0380);
            shield.WriteByte(blast.VictimUid);
            shield.WriteByte(blast.VictimUid);
            shield.WriteByte(8); // Defense shield ability from the captured shield-open frame.
            shield.WriteByte(0);
            shield.WriteFloat(vitals.ShieldSeconds);
            await SendPacketAsync(shield);
        }
    }

    private Task SendBlastVitalsAsync(byte uid, PracticeRoomManager.BlastVitals vitals)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(158);
        writer.WriteByte(uid);
        writer.WriteByte(0);
        writer.WriteInt(vitals.MaxHealth);
        writer.WriteInt(vitals.Health);
        // Capture #1224 has 4c 02 | 06 02 after a 0x024c shield was partially consumed.
        writer.WriteShort(ToBlastShieldWord(vitals.MaxShield));
        writer.WriteShort(ToBlastShieldWord(vitals.Shield));
        return SendPacketAsync(writer);
    }

    private static short ToBlastShieldWord(int shield) => unchecked((short)Math.Clamp(shield, 0, ushort.MaxValue));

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
        writer.WriteShort(ToBlastShieldWord(shield));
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
}
