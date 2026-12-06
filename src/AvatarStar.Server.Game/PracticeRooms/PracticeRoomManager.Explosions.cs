using System.Numerics;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    internal readonly record struct ExplosionOwner(PracticeRoomSession Room, long Generation, byte Uid, object PlayerIdentity);
    internal readonly record struct GameExplosionImpact(byte Slot, Vector3 Push);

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

    internal async Task<(int EnemyHits, bool SelfPush)> ApplyWeaponExplosionAsync(ExplosionOwner owner,
        PracticeRoomChannelProtocol source, byte slot, Vector3 center, float radius, int damage,
        GameDamageHitRule rule, float horizontalPush, float lift)
    {
        var room = owner.Room;
        var batch = new SamuraiCombatBatch { Generation = owner.Generation };
        lock (_lock)
        {
            if (!IsExplosionOwnerCurrent(owner, source, requireAlive: false)) return (0, false);
            var players = _gamePlayersByRoomId[room.RoomId];
            var attacker = players[owner.Uid];
            var team = ResolveGamePlayerTeamId(room, attacker);
            var now = Environment.TickCount64;
            foreach (var victim in players.Values.OrderBy(player => player.Uid))
            {
                var self = ReferenceEquals(attacker, victim);
                if (victim.CurrentHealth <= 0 ||
                    (!self && !IsEnemyTeam(team, ResolveGamePlayerTeamId(room, victim))) ||
                    !TryResolveProximityWorldPosition(victim, false, out var position)) continue;

                var delta = new Vector3(position.X, position.Y, position.Z) - center;
                var distance = delta.Length();
                if (distance > radius) continue;

                var falloff = MathF.Max(.35f, 1f - distance / radius);
                var direction = new Vector2(delta.X, delta.Z);
                if (direction.LengthSquared() > .0001f) direction = Vector2.Normalize(direction);
                var push = new Vector3(direction.X * horizontalPush * falloff, lift * falloff,
                    direction.Y * horizontalPush * falloff);
                if (self)
                {
                    var knockback = new GameKnockbackAction(GameKnockbackAction.BlowUpBuffType,
                        push.X, MathF.Min(push.Y, 13f), push.Z);
                    batch.BlastSelfPush = new(victim.Uid, knockback);
                    continue;
                }

                var impact = new GameExplosionImpact(slot, push);

                ApplyCombatDamageNoLock(room, attacker, victim, Math.Max(1, (int)MathF.Round(damage * falloff)),
                    true, null, batch, now, hitRule: rule, explosion: impact);
                if (room.Scores.Result is not null) break;
            }
        }
        if (batch.Damage.Count == 0 && batch.BlastSelfPush is null) return (0, false);
        await BroadcastSamuraiCombatAsync(room.RoomId, batch);
        return (batch.Damage.Count, batch.BlastSelfPush.HasValue);
    }
}
