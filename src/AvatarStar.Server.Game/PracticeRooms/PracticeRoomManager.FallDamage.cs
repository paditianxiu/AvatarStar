using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private const float SafeFallMeters = 12.65f;
    private const int FallLandingDedupMs = 600;
    private const int FallLandingConfirmMs = 120;
    private const int BackDeviceLandingReportWindowMs = 400;
    private const int FallReportGraceMs = 800;

    internal static int CalculateFallDamage(float meters) =>
        (int)MathF.Round(MathF.Max(0f, meters - SafeFallMeters) * 35f / 10f) * 10;

    internal const byte BackDeviceMovementFlag = 0x10;

    internal sealed record FallLanding(float Meters, long At, bool AfterExplosion = false,
        bool AfterBackDevice = false, float? ReportedMeters = null);

    // Owned by one actor and mutated only under the room-manager lock.
    internal sealed class FallTracking
    {
        private const float DescentSpeed = -3f;
        private const float ImpactSpeed = -6f;
        private const int BlastTakeoffGraceMs = 300;
        private long? _sampleAt;
        private float _lastY;
        private float _peakY;
        private int _impactSamples;
        private bool _descending;
        private bool _afterExplosion;
        internal bool IsExplosionFlight => _afterExplosion;
        internal long BlastTakeoffUntil { get; private set; }
        internal long PositionSuppressedUntil { get; set; }
        private bool _backDeviceActive;
        private bool _afterBackDevice;
        private long _backDeviceReleasedAt;
        private float? _deviceDescentReport;
        private long _deviceDescentReportAt;
        private bool _deviceFastDescending;
        private long _backDeviceReportSuppressedUntil;
        internal bool SuppressesBackDeviceReport(long now) =>
            _backDeviceActive || now < _backDeviceReportSuppressedUntil ||
            _afterBackDevice && (now - _backDeviceReleasedAt <= BackDeviceLandingReportWindowMs ||
                _descending && _sampleAt is { } sampleAt && now - sampleAt <= BackDeviceLandingReportWindowMs);
        internal void RememberBackDeviceLandingReport(float meters, long now)
        {
            // Retail CS113 can straddle the first unflagged CS105 in either order.
            var canBeLanding = _backDeviceActive && _deviceFastDescending ||
                _afterBackDevice && (Pending is not null || _descending && _impactSamples > 0);
            if (!canBeLanding || _deviceDescentReport.HasValue || _sampleAt is not { } sampleAt ||
                now - sampleAt > BackDeviceLandingReportWindowMs) return;
            _deviceDescentReport = meters;
            _deviceDescentReportAt = now;
        }

        internal long ServerMoveUntil { get; private set; }
        internal long? LastDamageAt { get; set; }
        internal FallLanding? Pending { get; private set; }

        internal void ResetPosition()
        {
            _sampleAt = null;
            _afterExplosion = false;
            _backDeviceActive = false;
            _afterBackDevice = false;
            _deviceFastDescending = false;
            _deviceDescentReport = null;
            _descending = false;
            _impactSamples = 0;
            Pending = null;
        }

        internal void GraceAfterServerMove(long now)
        {
            ResetPosition();
            ServerMoveUntil = now + 400;
            _backDeviceReportSuppressedUntil = 0;
            BlastTakeoffUntil = 0;
            PositionSuppressedUntil = 0;
        }

        internal void TrackExplosionLaunch(float feetY, long now)
        {
            ResetPosition();
            _afterExplosion = true;
            _sampleAt = now;
            _peakY = _lastY = feetY;
            // A landing report queued at impact belongs to the previous trajectory.
            // Later CS113 reports already describe a completed fall in client physics.
            BlastTakeoffUntil = now + BlastTakeoffGraceMs;
            _backDeviceReportSuppressedUntil = 0;
            PositionSuppressedUntil = 0;
        }

        internal FallLanding CompleteLanding(FallLanding landing, long now)
        {
            if (landing.AfterBackDevice && _deviceDescentReport is { } reported &&
                Math.Abs(landing.At - _deviceDescentReportAt) <= BackDeviceLandingReportWindowMs)
                landing = landing with { Meters = reported, ReportedMeters = reported };

            ResetPosition();
            if (landing.AfterBackDevice) _backDeviceReportSuppressedUntil = now + FallReportGraceMs;
            return landing;
        }

        internal FallLanding? Observe(short? rawY, byte flags, long now, out bool confirmed)
        {
            confirmed = false;
            if ((flags & BackDeviceMovementFlag) != 0)
            {
                // A device tick can carry only the flight flag. Keep the most recent
                // supported position so the first falling tick does not move the origin down.
                var previousSampleAt = _sampleAt;
                if (previousSampleAt is { } latestSample && now < latestSample) return null;
                var wasSupported = _backDeviceActive;
                var deviceFastDescending = wasSupported && _deviceFastDescending;
                if (wasSupported && rawY is { } supportedY && previousSampleAt is { } lastSample)
                {
                    var dt = now - lastSample;
                    var deltaY = supportedY / MovementRawCoordinateScale - _lastY;
                    deviceFastDescending = dt is >= 0 and <= BackDeviceLandingReportWindowMs &&
                        deltaY is < -.05f and > -25f && deltaY * 1000f / Math.Max(1L, dt) <= ImpactSpeed;
                }
                var previousReport = _deviceDescentReport;
                ResetPosition();
                _deviceFastDescending = deviceFastDescending;
                if (deviceFastDescending && now - _deviceDescentReportAt <= BackDeviceLandingReportWindowMs)
                    _deviceDescentReport = previousReport;
                _backDeviceActive = true;
                if (rawY is { } deviceY)
                {
                    _sampleAt = now;
                    _lastY = deviceY / MovementRawCoordinateScale;
                }
                else
                {
                    _sampleAt = previousSampleAt;
                }
                _peakY = _lastY;
                return null;
            }
            if (rawY is not { } position) return null;

            var y = position / MovementRawCoordinateScale;
            var elapsed = now - _sampleAt.GetValueOrDefault();
            var dy = y - _lastY;
            if (_sampleAt.HasValue && elapsed < 0) return null;
            if (!_sampleAt.HasValue || MathF.Abs(dy) > 25f ||
                now < PositionSuppressedUntil || now < ServerMoveUntil)
            {
                var releasedDevice = _backDeviceActive;
                ResetPosition();
                _afterBackDevice = releasedDevice;
                if (releasedDevice) _backDeviceReleasedAt = now;
                _sampleAt = now;
                _peakY = _lastY = y;
                return null;
            }

            if (_backDeviceActive)
            {
                _backDeviceActive = false;
                _afterBackDevice = true;
                _backDeviceReleasedAt = now;
                if (_deviceFastDescending && elapsed <= BackDeviceLandingReportWindowMs)
                {
                    _descending = true;
                    _impactSamples = 1;
                }
            }

            // Several queued position frames can arrive in the same clock tick.
            // Preserve the trajectory and distinguish a stationary sample from movement.
            // While standing still the client can send only heartbeats for several seconds.
            // Keep that ledge height as the origin of the first new downward sample.
            var speed = dy * 1000f / Math.Clamp(elapsed, 1L, 250L);
            if (speed < DescentSpeed && !_descending)
            {
                _descending = true;
                _peakY = MathF.Max(_peakY, _lastY);
            }
            _lastY = y;
            _sampleAt = now;
            if (!_descending)
            {
                // A fixed or rising surface is a fresh baseline. Keep the apex while
                // the character begins a slow descent before the fast-fall threshold.
                if (dy >= 0f) _peakY = y;
                return null;
            }

            if (speed < DescentSpeed)
            {
                Pending = null;
                if (speed <= ImpactSpeed) _impactSamples++;
                return null;
            }
            if (Pending is { } pending && now - pending.At <= 400 && dy > -.15f)
            {
                // Give CS113 the full confirmation window to replace a position estimate.
                confirmed = pending.AfterBackDevice;
                return confirmed ? pending : null;
            }
            Pending = null;
            if (MathF.Abs(dy) > .10f)
            {
                if (dy > .15f)
                {
                    _descending = false;
                    _impactSamples = 0;
                    _peakY = y;
                }
                return null;
            }
            var meters = MathF.Max(0f, _peakY - y);
            if (now < BlastTakeoffUntil || _impactSamples == 0 ||
                (!_afterBackDevice && meters < SafeFallMeters))
            {
                _descending = false;
                _impactSamples = 0;
                _peakY = y;
                return null;
            }
            return Pending = new(meters, now, _afterExplosion, _afterBackDevice);
        }
    }

    internal sealed record GameFallDamage(PracticeRoomChannelProtocol Channel, GamePlayerRuntime Player,
        GameActorVitals Vitals, bool HadImpact, bool Killed);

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
            var fall = player.Fall;
            if (now < fall.ServerMoveUntil || now < fall.BlastTakeoffUntil ||
                player.ActiveBlastMotion is not null ||
                fall.LastDamageAt is { } last && now - last < FallLandingDedupMs) return Task.CompletedTask;
            // The reported drop can include supported descent. Use the movement trajectory
            // that starts at the last device-supported height for this landing instead.
            if (fall.SuppressesBackDeviceReport(now))
            {
                fall.RememberBackDeviceLandingReport(meters, now);
                return Task.CompletedTask;
            }
            var landing = new FallLanding(meters, now, fall.IsExplosionFlight);
            fall.ResetPosition();
            fall.PositionSuppressedUntil = now + FallReportGraceMs;
            batch = SettleGameFallNoLock(room, channel, player, landing, now, "113");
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
                batch = SettleGameFallNoLock(room, channel, player, player.Fall.CompleteLanding(landing, now), now, "105");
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
                var now = Environment.TickCount64;
                batch = SettleGameFallNoLock(room, channel, player, player.Fall.CompleteLanding(landing, now), now, "105");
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
        GamePlayerRuntime player, FallLanding landing, long now, string source)
    {
        var meters = landing.Meters;
        var fall = player.Fall;
        if (fall.LastDamageAt is { } last && now - last < FallLandingDedupMs) return null;
        var damage = CalculateFallDamage(meters);
        if (landing.AfterExplosion)
            Log.Information("Explosion landing room={RoomId} uid={Uid} source={Source} drop={Meters:F2} rawDamage={Damage}",
                room.RoomId, player.Uid, source, meters, damage);
        if (landing.AfterBackDevice)
            Log.Information("Back device landing room={RoomId} uid={Uid} drop={Meters:F2} reported={Reported:F2} rawDamage={Damage}",
                room.RoomId, player.Uid, meters, landing.ReportedMeters, damage);
        if (damage <= 0)
            return landing.AfterExplosion ? new SamuraiCombatBatch
            {
                Generation = room.Scores.Generation,
                FallDamage = new(channel, player, CaptureGameActorVitals(player, now), false, false)
            } : null;

        fall.LastDamageAt = now;
        var batch = new SamuraiCombatBatch { Generation = room.Scores.Generation };
        var previous = player.CurrentHealth;
        var incoming = Math.Min(damage, player.MaxHealth);
        if (player.Boss.SkillId == BossSkillCatalog.IronWall && IsBossLowHealth(player))
            incoming = Math.Max(1, (int)MathF.Round(incoming * .75f));
        var hadShield = player.Profession.ShieldHealth > 0;
        var afterShield = player.Profession.AbsorbWithShield(incoming, now);
        // Environmental damage can consume a barrier without targeting other actors.
        var applied = ApplyBossBarrierNoLock(player, afterShield, batch, out _);
        player.CurrentHealth = Math.Max(0, previous - applied);
        var killed = player.CurrentHealth == 0;
        if (killed)
        {
            RecordGameDeathNoLock(room, player, player);
            ClearSamuraiEffects(player, batch);
            ClearProfessionLifeEffectsNoLock(player, batch);
            ClearBossLifeNoLock(player, batch, now);
        }
        else
        {
            if (hadShield && player.Profession.ShieldHealth == 0) CloseProfessionShieldNoLock(player, batch, now);
            if (player.Profession.PerseveranceLevel > 0 && player.CurrentHealth * 2L < player.MaxHealth &&
                player.Profession.NextRecoveryAt == 0)
                player.Profession.NextRecoveryAt = now + 2000;
            UpdateBossHealthNoLock(player, batch, now);
        }
        batch.FallDamage = new(channel, player, CaptureGameActorVitals(player, now), true, killed);
        Log.Information("Fall damage room={RoomId} uid={Uid} source={Source} drop={Meters:F2} formulaDamage={FormulaDamage} damage={Damage} hp={Before}->{Health} killed={Killed}",
            room.RoomId, player.Uid, landing.ReportedMeters.HasValue ? "113+105" : source, meters, damage,
            previous - player.CurrentHealth, previous, player.CurrentHealth, killed);
        return batch;
    }
}
