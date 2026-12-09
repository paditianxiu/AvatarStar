using System.Numerics;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    // Preserve the existing bolt travel estimate. A bolt has no detonation delay.
    private const float CrossbowFlightSpeed = 45f;

    internal readonly record struct GameDirectWeaponImpact(byte Slot, int Shield, GamePlayerScore AttackerScore,
        int VictimDeaths, int AttackerDamageDealt);

    internal sealed record PendingCrossbowHit(ExplosionOwner Owner, PracticeRoomChannelProtocol? Source,
        GameShootAction Shot, GamePlayerRuntime Target, int TargetDeaths, int Damage, GameDamageHitRule HitRule,
        Vector3 Origin, Vector3 Direction, float Distance, long Arrival);

    internal PendingCrossbowHit? PreparePlayerCrossbowHit(PracticeRoomSession room, PracticeRoomChannelProtocol source,
        GameShootAction shot, int damage, GameDamageHitRule rule)
    {
        lock (_lock)
        {
            if (!TryGetExplosionOwner(room, source, shot.Uid, out var owner, out _)) return null;
            var (x, y, z) = ShootOriginToWorld(shot);
            var origin = new Vector3(x, y, z);
            var direction = ResolveProjectileShotDirection(shot, positivePitch: true);
            return PrepareCrossbowHitNoLock(owner, source, shot, origin, direction, damage, rule,
                _gamePlayersByRoomId[room.RoomId], Environment.TickCount64);
        }
    }

    private PendingCrossbowHit? PrepareCrossbowHitNoLock(ExplosionOwner owner, PracticeRoomChannelProtocol? source,
        GameShootAction shot, Vector3 origin, Vector3 direction, int damage, GameDamageHitRule rule,
        Dictionary<byte, GamePlayerRuntime> players, long now)
    {
        var attacker = players[owner.Uid];
        var (target, distance) = FindCrossbowContact(owner.Room, attacker, players, origin, direction, rule.MaxRange,
            source is null ? .32f : .55f);
        if (target is null || !IsEnemyTeam(ResolveGamePlayerTeamId(owner.Room, attacker), ResolveGamePlayerTeamId(owner.Room, target)))
            return null;

        return new(owner, source, shot, target, owner.Room.Scores.Players.GetValueOrDefault(target.CharacterId).Deaths,
            damage, rule, origin, direction, distance, now + (long)Math.Ceiling(distance / CrossbowFlightSpeed * 1000d));
    }

    private static (GamePlayerRuntime? Target, float Distance) FindCrossbowContact(PracticeRoomSession room,
        GamePlayerRuntime attacker, Dictionary<byte, GamePlayerRuntime> players, Vector3 origin, Vector3 direction,
        float range, float radius)
    {
        var map = AiNavigation.ForLevel(room.LevelId);
        var limit = range;
        if (map is not null && map.TryIntersectSegment(origin, origin + direction * range, out var wall, out _))
            limit = Vector3.Distance(origin, wall);

        GamePlayerRuntime? contact = null;
        var distance = limit;
        foreach (var candidate in players.Values)
        {
            if (candidate == attacker || candidate.CurrentHealth <= 0 ||
                ResolveGamePlayerTeamId(room, candidate) == GameTeamSpectator ||
                !TryGetExplosionFeet(candidate, out var feet)) continue;

            var along = RayBodyContact(origin, direction, feet, radius);
            if (along >= distance) continue;
            distance = along;
            contact = candidate;
        }
        return (contact, distance);
    }

    internal async Task ResolveCrossbowHitAsync(PendingCrossbowHit bolt)
    {
        var room = bolt.Owner.Room;
        try
        {
            var delay = bolt.Arrival - Environment.TickCount64;
            if (delay > 0) await Task.Delay((int)delay);
            var batch = new SamuraiCombatBatch();
            lock (_lock)
            {
                var ownerCurrent = bolt.Source is { } source
                    ? IsExplosionOwnerCurrent(bolt.Owner, source, requireAlive: false)
                    : IsBotExplosionOwnerCurrentNoLock(bolt.Owner);
                if (!ownerCurrent) return;

                var players = _gamePlayersByRoomId[room.RoomId];
                var attacker = players[bolt.Owner.Uid];
                var target = bolt.Target;
                if (room.Scores.Players.GetValueOrDefault(target.CharacterId).Deaths != bolt.TargetDeaths ||
                    !IsEnemyTeam(ResolveGamePlayerTeamId(room, attacker), ResolveGamePlayerTeamId(room, target))) return;

                // The bolt still has to meet the same actor on its path. It never follows them off the ray.
                var (contact, _) = FindCrossbowContact(room, attacker, players, bolt.Origin, bolt.Direction,
                    Math.Min(bolt.HitRule.MaxRange, bolt.Distance + 1f), bolt.Source is null ? .32f : .55f);
                if (contact != target) return;

                ApplyCombatDamageNoLock(room, attacker, target, bolt.Damage, true, null, batch, Environment.TickCount64,
                    players, new GameWeaponHit(bolt.Shot, PlayShot: false), bolt.HitRule);
            }
            await BroadcastSamuraiCombatAsync(room.RoomId, batch);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Crossbow impact failed in room {RoomId}, uid={Uid}, slot={Slot}",
                room.RoomId, bolt.Shot.Uid, bolt.Shot.SlotOneBased);
        }
    }
}
