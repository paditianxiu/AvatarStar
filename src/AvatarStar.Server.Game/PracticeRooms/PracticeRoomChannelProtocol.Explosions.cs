using System.Numerics;
using AvatarStar.Server.Utilities;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private const int MaxPendingExplosives = 16;
    private const float MaxReportedBlastTravel = 120f;
    private readonly object _explosionLock = new();
    private readonly List<PendingExplosion> _pendingExplosions = [];

    private sealed record PendingExplosion(PracticeRoomManager.ExplosionOwner Owner, byte Slot,
        PlayerStore.PlayerState.GameLoadoutItem Item, Vector3 Origin, float? FeetY, long ExpiresAt, bool Thrown)
    {
        public Vector3? ReportedDisplacement { get; set; }
    }

    private void ClearPendingExplosions()
    {
        lock (_explosionLock) _pendingExplosions.Clear();
    }

    private PendingExplosion? ArmExplosion(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, Vector3 origin, bool thrown, long lifetimeMs)
    {
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out var feetY)) return null;
        var now = Environment.TickCount64;
        var pending = new PendingExplosion(owner, item.Slot, item, origin, feetY, now + lifetimeMs, thrown);
        lock (_explosionLock)
        {
            _pendingExplosions.RemoveAll(p => p.ExpiresAt < now || p.Owner != owner);
            if (_pendingExplosions.Count >= MaxPendingExplosives ||
                (thrown && _pendingExplosions.Any(p => p.Thrown && p.Slot == item.Slot))) return null;
            _pendingExplosions.Add(pending);
        }
        return pending;
    }

    private async Task FireHeavyProjectileAsync(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, PracticeRoomManager.GameShootAction shot)
    {
        var origin = new Vector3(ActionPoseRawToWorldCoordinate(shot.OriginXRaw),
            ActionPoseRawToWorldCoordinate(shot.OriginYRaw), ActionPoseRawToWorldCoordinate(shot.OriginZRaw));
        var lifetime = Math.Clamp(ResolveGameWeaponRuntimeStatsForClient(item).ExplodeTime, 3f, 15f);
        if (ArmExplosion(room, item, origin, thrown: false, (long)(lifetime * 1000) + 250) is null) return;
        var sent = await _practiceRoomManager.BroadcastGameShootAsync(room.RoomId, this, shot);
        Log.Information("Channel packet106 <- {Remote}: armed projectile uid={Uid} slot={Slot} resource={Resource} peers={Peers}",
            _remoteLabel, shot.Uid, item.Slot, item.Resource, sent);
    }

    private async Task ThrowGrenadeAsync(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, Vector3 origin, Vector3 velocity, short yaw, short pitch)
    {
        if (!IsFiniteGameVector3(origin.X, origin.Y, origin.Z) ||
            !IsFiniteGameVector3(velocity.X, velocity.Y, velocity.Z) || velocity.LengthSquared() > 60f * 60f) return;

        var stats = ResolveGameWeaponRuntimeStatsForClient(item);
        var fuseMs = (int)(Math.Clamp(stats.ExplodeTime, .1f, 10f) * 1000);
        var rearmMs = (int)(Math.Clamp(stats.CoolDown, 1f, 30f) * 1000);
        var pending = ArmExplosion(room, item, origin, thrown: true, fuseMs + 500);
        if (pending is null) return;

        await _practiceRoomManager.BroadcastGrenadeThrowAsync(pending.Owner, this, item.Slot, origin, velocity, yaw, pitch);
        await SendPacket117RemoteReloadActionAsync(pending.Owner.Uid);
        _ = FinishGrenadeAsync(pending, velocity, fuseMs);
        _ = RearmGrenadeAsync(pending, rearmMs);
        Log.Information("Channel packet112 <- {Remote}: grenade throw uid={Uid} slot={Slot} fuseMs={FuseMs} rearmMs={RearmMs}",
            _remoteLabel, pending.Owner.Uid, item.Slot, fuseMs, rearmMs);
    }

    private async Task FinishGrenadeAsync(PendingExplosion pending, Vector3 velocity, int fuseMs)
    {
        try
        {
            // Give the client's collision report a short window to arrive at the end of the fuse.
            await Task.Delay(fuseMs + 120);
            Vector3? displacement;
            lock (_explosionLock)
            {
                if (!_pendingExplosions.Remove(pending)) return;
                displacement = pending.ReportedDisplacement;
            }
            var center = displacement is { } delta ? pending.Origin - delta :
                EstimateGrenadeCenter(pending, velocity, fuseMs / 1000f);
            await ExplodeAsync(pending, center, displacement);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Grenade resolution failed for {Remote} slot={Slot}", _remoteLabel, pending.Slot);
        }
    }

    private static Vector3 EstimateGrenadeCenter(PendingExplosion pending, Vector3 velocity, float fuse)
    {
        const float gravity = 4.9f;
        var floor = MathF.Min(pending.FeetY ?? pending.Origin.Y - 1f, pending.Origin.Y - .05f);
        var height = pending.Origin.Y - floor;
        var landTime = (velocity.Y + MathF.Sqrt(velocity.Y * velocity.Y + 2 * gravity * height)) / gravity;
        var airTime = MathF.Min(fuse, landTime);
        var horizontalTime = airTime + MathF.Max(0, fuse - landTime) * .15f;
        return new Vector3(pending.Origin.X + velocity.X * horizontalTime,
            MathF.Max(floor, pending.Origin.Y + velocity.Y * airTime - .5f * gravity * airTime * airTime),
            pending.Origin.Z + velocity.Z * horizontalTime);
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
        lock (_explosionLock)
        {
            var now = Environment.TickCount64;
            if (!_pendingExplosions.Any(p => p.Owner == owner && p.ExpiresAt >= now &&
                                            NormalizeGameEquipmentSubtype(p.Item.Subtype) == 14)) return;
        }
        // The owner's 114 report following this echo supplies the shell's current position.
        await _practiceRoomManager.BroadcastGrenadeLauncherDetonationAsync(owner, this, command);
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
            var now = Environment.TickCount64;
            if (slot == 0)
            {
                // Some launcher detonation reports omit the slot. Accept those only when
                // there is exactly one eligible shell and no other projectile it could describe.
                var candidates = _pendingExplosions.Where(p => p.Owner == owner && p.ExpiresAt >= now).Take(2).ToArray();
                pending = candidates.Length == 1 && NormalizeGameEquipmentSubtype(candidates[0].Item.Subtype) == 14
                    ? candidates[0]
                    : null;
            }
            else
            {
                pending = _pendingExplosions.FirstOrDefault(p => p.Owner == owner && p.Slot == slot && p.ExpiresAt >= now);
            }
            if (pending is null || pending.ReportedDisplacement is not null) return false;
            if (pending.Thrown)
            {
                pending.ReportedDisplacement = displacement;
                return true;
            }
            _pendingExplosions.Remove(pending);
        }
        await ExplodeAsync(pending, pending.Origin - displacement, displacement);
        return true;
    }

    private async Task ExplodeAsync(PendingExplosion pending, Vector3 center, Vector3? displacement)
    {
        var item = pending.Item;
        var launcher = NormalizeGameEquipmentSubtype(item.Subtype) == 14;
        var radius = TryGetWeaponTipNumber(item, "distance", out var distance) && distance > 0
            ? Math.Clamp(NormalizeWeaponDistance(distance), .5f, 30f)
            : ResolveWeaponDamageRadius(item, 5f);
        var (enemyHits, selfPush) = await _practiceRoomManager.ApplyWeaponExplosionAsync(pending.Owner, this,
            pending.Slot, center, radius, ResolveGameWeaponDamage(item), ResolveGameWeaponHitRule(item),
            launcher ? 2.4f : 2.8f, pending.Thrown ? 12.7f : launcher ? 13.7f : 16.615f);
        Log.Information("Weapon explosion {Resource} uid={Uid} slot={Slot} center={Center} radius={Radius} reported={Reported} enemyHits={EnemyHits} selfPush={SelfPush}",
            item.Resource, pending.Owner.Uid, pending.Slot, center, radius, displacement.HasValue, enemyHits, selfPush);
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

    private Task SendWeaponExplosionImpactAsync(PracticeRoomManager.GameDamageAction hit,
        PracticeRoomManager.GameExplosionImpact impact)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(121);
        writer.WriteByte(0x00);
        writer.WriteByte(0x70);
        writer.WriteByte(0x4E); // Native 36-byte explosion form with two velocity vectors.
        writer.WriteByte(0x0F);
        writer.WriteByte(hit.AttackerUid);
        writer.WriteByte(hit.VictimUid);
        writer.WriteByte(impact.Slot);
        writer.WriteByte(0);
        writer.WriteShort(0);
        for (var i = 0; i < 4; i++) writer.WriteShort(hit.Killed ? (short)1 : (short)0);
        writer.WriteInt(hit.VictimHealth);
        WriteCompressedVector3(writer, 0f, 0f, 0f);
        var push = impact.Push;
        WriteCompressedVector3(writer, push.X, push.Y, push.Z);
        return SendPacketAsync(writer);
    }
}
