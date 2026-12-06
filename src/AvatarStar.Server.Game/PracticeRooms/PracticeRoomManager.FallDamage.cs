using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private const float SafeFallMeters = 12.65f;
    private const int FallLandingDedupMs = 600;
    private const int FallLandingConfirmMs = 120;

    internal sealed record FallLanding(float Meters, long At);

    // Owned by one actor and mutated only under the room-manager lock.
    internal sealed class FallTracking
    {
        private const float DescentSpeed = -3f;
        private const float ImpactSpeed = -6f;
        private long? _sampleAt;
        private float _lastY;
        private float _startY;
        private float _speed;
        private int _impactSamples;
        private bool _descending;
        internal long PositionSuppressedUntil { get; set; }
        internal long DeviceUntil { get; private set; }
        internal long KnockbackUntil { get; private set; }
        internal long? LastDamageAt { get; set; }
        internal FallLanding? Pending { get; private set; }

        internal void ResetPosition()
        {
            _sampleAt = null;
            _speed = 0;
            _descending = false;
            _impactSamples = 0;
            Pending = null;
        }

        internal void GraceAfterServerMove(long now)
        {
            ResetPosition();
            DeviceUntil = now + 400;
        }

        internal void TrackCannonLaunch()
        {
            // A new launch starts a fresh trajectory, even during earlier knockback grace.
            ResetPosition();
            KnockbackUntil = 0;
            PositionSuppressedUntil = 0;
        }

        internal void SuppressKnockback(long now)
        {
            ResetPosition();
            KnockbackUntil = now + 6000;
        }

        internal FallLanding? Observe(short? rawY, byte flags, long now, out bool confirmed)
        {
            confirmed = false;
            if ((flags & 0x10) != 0)
            {
                DeviceUntil = now + 400;
                ResetPosition();
                return null;
            }
            if (rawY is not { } position) return null;

            var y = position / MovementRawCoordinateScale;
            var elapsed = now - _sampleAt.GetValueOrDefault();
            var dy = y - _lastY;
            if (!_sampleAt.HasValue || elapsed <= 0 || elapsed > 3000 || MathF.Abs(dy) > 25f ||
                now < PositionSuppressedUntil || now < DeviceUntil || now < KnockbackUntil)
            {
                ResetPosition();
                _sampleAt = now;
                _lastY = y;
                return null;
            }

            var incomingSpeed = _speed;
            var speed = dy * 1000f / elapsed;
            if (speed < DescentSpeed && !_descending)
            {
                _descending = true;
                _startY = _lastY;
            }
            _lastY = y;
            _sampleAt = now;
            _speed = speed;
            if (!_descending) return null;

            if (speed < DescentSpeed)
            {
                Pending = null;
                if (speed <= ImpactSpeed) _impactSamples++;
                return null;
            }
            if (Pending is { } pending && now - pending.At <= 400 && MathF.Abs(dy) <= .15f)
            {
                confirmed = true;
                return pending;
            }
            Pending = null;
            if (MathF.Abs(dy) > .10f)
            {
                if (dy > .15f) ResetPosition();
                return null;
            }
            var drop = _startY - y;
            if (_impactSamples < 2 || incomingSpeed > ImpactSpeed || drop < SafeFallMeters)
            {
                ResetPosition();
                return null;
            }
            return Pending = new(drop, now);
        }
    }

    internal sealed record GameFallDamage(PracticeRoomChannelProtocol Channel, GamePlayerRuntime Player,
        GameActorVitals Vitals, int Damage, bool Killed);

    internal void ResetGameFallTracking(int roomId, byte uid)
    {
        lock (_lock)
        {
            if (_gamePlayersByRoomId.GetValueOrDefault(roomId)?.GetValueOrDefault(uid) is not { } player) return;
            // A queued report from before a server-driven move belongs to the previous position.
            player.Fall.GraceAfterServerMove(Environment.TickCount64);
        }
    }

    internal Task ReportGameFallAsync(PracticeRoomSession room, PracticeRoomChannelProtocol channel, byte uid, float meters)
    {
        if (!float.IsFinite(meters) || meters is < 8f or > 200f) return Task.CompletedTask;
        SamuraiCombatBatch? batch;
        lock (_lock)
        {
            var now = Environment.TickCount64;
            if (!TryGetFallingPlayerNoLock(room, channel, uid, out var player)) return Task.CompletedTask;
            player.Fall.ResetPosition();
            player.Fall.PositionSuppressedUntil = now + 800;
            batch = SettleGameFallNoLock(room, channel, player, meters, now);
        }
        return batch is null ? Task.CompletedTask : BroadcastSamuraiCombatAsync(room.RoomId, batch);
    }

    internal Task ObserveGameFallAsync(PracticeRoomSession room, PracticeRoomChannelProtocol channel, byte uid, short? rawY, byte flags, long now)
    {
        SamuraiCombatBatch? batch = null;
        lock (_lock)
        {
            if (!TryGetFallingPlayerNoLock(room, channel, uid, out var player)) return Task.CompletedTask;
            if (player.Fall.Observe(rawY, flags, now, out var confirmed) is not { } landing) return Task.CompletedTask;
            if (confirmed)
            {
                player.Fall.ResetPosition();
                batch = SettleGameFallNoLock(room, channel, player, landing.Meters, now);
            }
            else
            {
                _ = ConfirmGameFallAfterDelayAsync(room, room.Scores.Generation, channel, player, landing);
            }
        }
        return batch is null ? Task.CompletedTask : BroadcastSamuraiCombatAsync(room.RoomId, batch);
    }

    private async Task ConfirmGameFallAfterDelayAsync(PracticeRoomSession room, long generation,
        PracticeRoomChannelProtocol channel, GamePlayerRuntime player, FallLanding landing)
    {
        try
        {
            await Task.Delay(FallLandingConfirmMs);
            SamuraiCombatBatch? batch;
            lock (_lock)
            {
                if (room.Scores.Generation != generation ||
                    !TryGetFallingPlayerNoLock(room, channel, player.Uid, out var current) || !ReferenceEquals(player, current) ||
                    !ReferenceEquals(player.Fall.Pending, landing)) return;
                player.Fall.ResetPosition();
                batch = SettleGameFallNoLock(room, channel, player, landing.Meters, Environment.TickCount64);
            }
            if (batch is not null) await BroadcastSamuraiCombatAsync(room.RoomId, batch);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Fall confirmation failed in room {RoomId} for uid={Uid}", room.RoomId, player.Uid);
        }
    }

    private bool TryGetFallingPlayerNoLock(PracticeRoomSession room, PracticeRoomChannelProtocol channel, byte uid,
        out GamePlayerRuntime player)
    {
        player = null!;
        if (!ReferenceEquals(_roomsById.GetValueOrDefault(room.RoomId), room) || room.Scores.Result is not null ||
            _gameChannelsByRoomId.GetValueOrDefault(room.RoomId) is not { } channels ||
            !channels.TryGetValue(channel, out var channelUid) || channelUid != uid ||
            _gamePlayersByRoomId.GetValueOrDefault(room.RoomId)?.GetValueOrDefault(uid) is not { CurrentHealth: > 0 } actor ||
            ResolveGamePlayerTeamId(room, actor) == GameTeamSpectator) return false;
        player = actor;
        return true;
    }

    private static SamuraiCombatBatch? SettleGameFallNoLock(PracticeRoomSession room, PracticeRoomChannelProtocol channel,
        GamePlayerRuntime player, float meters, long now)
    {
        var fall = player.Fall;
        if (now < fall.KnockbackUntil || now < fall.DeviceUntil ||
            fall.LastDamageAt is { } last && now - last < FallLandingDedupMs) return null;
        var damage = (int)MathF.Round(MathF.Max(0f, meters - SafeFallMeters) * 3.5f, MidpointRounding.AwayFromZero) * 10;
        if (damage <= 0) return null;

        fall.LastDamageAt = now;
        var batch = new SamuraiCombatBatch { Generation = room.Scores.Generation };
        var previous = player.CurrentHealth;
        var incoming = Math.Min(damage, player.MaxHealth);
        if (player.Boss.SkillId == BossSkillCatalog.IronWall && IsBossLowHealth(player))
            incoming = Math.Max(1, (int)MathF.Round(incoming * .75f));
        player.Profession.StoreDamage(incoming, player.MaxHealth);
        var afterShield = player.Profession.Mitigate(incoming, now);
        // Environmental damage can consume a barrier without targeting other actors.
        var applied = ApplyBossBarrierNoLock(player, afterShield, batch, out _);
        player.CurrentHealth = Math.Max(0, previous - applied);
        var killed = player.CurrentHealth == 0;
        if (killed)
        {
            RecordGameDeathNoLock(room, player, player);
            ClearSamuraiEffects(player, batch);
            player.Profession.ClearLifeEffects();
            ClearBossLifeNoLock(player, batch, now);
        }
        else
        {
            if (player.Profession.PerseveranceLevel > 0 && player.CurrentHealth * 2L < player.MaxHealth &&
                player.Profession.NextRecoveryAt == 0)
                player.Profession.NextRecoveryAt = now + 2000;
            UpdateBossHealthNoLock(player, batch, now);
        }
        batch.FallDamage = new(channel, player, CaptureGameActorVitals(player, now), previous - player.CurrentHealth, killed);
        Log.Information("Fall damage room={RoomId} uid={Uid} drop={Meters:F2} damage={Damage} hp={Health} killed={Killed}",
            room.RoomId, player.Uid, meters, previous - player.CurrentHealth, player.CurrentHealth, killed);
        return batch;
    }
}
