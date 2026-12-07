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

    internal sealed record FallLanding(float Meters, long At, float? CannonObservedMeters = null,
        bool AfterBackDevice = false, float? ReportedMeters = null);

    // Owned by one actor and mutated only under the room-manager lock.
    internal sealed class FallTracking
    {
        private const float DescentSpeed = -3f;
        private const float ImpactSpeed = -6f;
        private long? _sampleAt;
        private float _lastY;
        private float _peakY;
        private float _speed;
        private int _impactSamples;
        private bool _descending;
        private float? _cannonApexLimit;
        internal bool IsCannonFlight => _cannonApexLimit.HasValue;
        internal long CannonReportSuppressedUntil { get; private set; }
        internal long PositionSuppressedUntil { get; set; }
        private bool _backDeviceActive;
        private bool _afterBackDevice;
        private float? _deviceDescentReport;
        private long _deviceDescentReportAt;
        private bool _deviceFastDescending;
        private long _backDeviceReportSuppressedUntil;
        internal bool SuppressesBackDeviceReport(long now) =>
            _backDeviceActive || _afterBackDevice || now < _backDeviceReportSuppressedUntil;
        internal void RememberBackDeviceLandingReport(float meters, long now)
        {
            // The client can report impact immediately before the first unflagged CS105.
            // A report during hover or supported glide cannot set the landing distance.
            if (!_backDeviceActive || !_deviceFastDescending || _deviceDescentReport.HasValue ||
                _sampleAt is not { } sampleAt || now - sampleAt > BackDeviceLandingReportWindowMs) return;
            _deviceDescentReport = meters;
            _deviceDescentReportAt = now;
        }

        internal long ServerMoveUntil { get; private set; }
        internal long KnockbackUntil { get; private set; }
        internal long? LastDamageAt { get; set; }
        internal FallLanding? Pending { get; private set; }

        internal void ResetPosition()
        {
            _sampleAt = null;
            _cannonApexLimit = null;
            _backDeviceActive = false;
            _afterBackDevice = false;
            _deviceFastDescending = false;
            _deviceDescentReport = null;
            _speed = 0;
            _descending = false;
            _impactSamples = 0;
            Pending = null;
        }

        internal void GraceAfterServerMove(long now)
        {
            ResetPosition();
            ServerMoveUntil = now + 400;
            _backDeviceReportSuppressedUntil = 0;
            CannonReportSuppressedUntil = 0;
            KnockbackUntil = 0;
            PositionSuppressedUntil = 0;
        }

        internal void TrackCannonLaunch(float feetY, float launchSpeed, long now)
        {
            // Native knockback animation can add vertical travel to CS105 and CS113.
            // Credit at most the rise of the issued impulse, and keep the actual landing Y.
            // A second shot in midair must not use that extra animation height as its origin.
            var launchY = MathF.Min(feetY, _cannonApexLimit ?? feetY);
            ResetPosition();
            _cannonApexLimit = launchY + launchSpeed * launchSpeed / (2f * WeaponExplosion.CharacterGravity);
            _sampleAt = now;
            _peakY = _lastY = feetY;
            // The native impact report can arrive after a brief pause is mistaken for
            // landing. Keep the original launch window even if the tracker resets early.
            var sameHeightFlightMs = (long)Math.Ceiling(2000f * MathF.Max(0f, launchSpeed) / WeaponExplosion.CharacterGravity);
            CannonReportSuppressedUntil = Math.Max(CannonReportSuppressedUntil, now + sameHeightFlightMs + FallReportGraceMs);
            KnockbackUntil = 0;
            PositionSuppressedUntil = 0;
        }

        internal void CompleteLanding(FallLanding landing, long now)
        {
            ResetPosition();
            if (landing.CannonObservedMeters.HasValue)
                CannonReportSuppressedUntil = Math.Max(CannonReportSuppressedUntil, now + FallReportGraceMs);
            if (landing.AfterBackDevice) _backDeviceReportSuppressedUntil = now + FallReportGraceMs;
        }

        internal void SuppressKnockback(long now)
        {
            ResetPosition();
            KnockbackUntil = now + 6000;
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
                KnockbackUntil = 0;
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
            if (!_sampleAt.HasValue || elapsed > 3000 || MathF.Abs(dy) > 25f ||
                now < PositionSuppressedUntil || now < KnockbackUntil ||
                !IsCannonFlight && now < ServerMoveUntil)
            {
                var releasedDevice = _backDeviceActive;
                ResetPosition();
                _afterBackDevice = releasedDevice;
                _sampleAt = now;
                _peakY = _lastY = y;
                return null;
            }

            if (_backDeviceActive)
            {
                _backDeviceActive = false;
                _afterBackDevice = true;
                if (_deviceDescentReport.HasValue && now - _deviceDescentReportAt <= BackDeviceLandingReportWindowMs)
                {
                    _descending = true;
                    _impactSamples = 1;
                    _speed = ImpactSpeed;
                }
            }

            // Several queued position frames can arrive in the same clock tick.
            // Preserve the trajectory and distinguish a stationary sample from movement.
            var incomingSpeed = _speed;
            var speed = dy * 1000f / Math.Max(1L, elapsed);
            if (speed < DescentSpeed && !_descending)
            {
                _descending = true;
                _peakY = MathF.Max(_peakY, _lastY);
            }
            _lastY = y;
            _sampleAt = now;
            _speed = speed;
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
                confirmed = true;
                return pending;
            }
            Pending = null;
            if (MathF.Abs(dy) > .10f)
            {
                if (dy > .15f) ResetPosition();
                return null;
            }
            var observed = _peakY - y;
            var trackedLaunch = IsCannonFlight || _afterBackDevice;
            if (_impactSamples < (trackedLaunch ? 1 : 2) || incomingSpeed > ImpactSpeed ||
                (!trackedLaunch && observed < SafeFallMeters))
            {
                ResetPosition();
                return null;
            }
            var meters = MathF.Max(0f, MathF.Min(_peakY, _cannonApexLimit ?? _peakY) - y);
            var report = _afterBackDevice && now - _deviceDescentReportAt <= BackDeviceLandingReportWindowMs
                ? _deviceDescentReport : null;
            return Pending = new(report ?? meters, now, IsCannonFlight ? observed : null, _afterBackDevice, report);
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
            if (!TryGetFallingPlayerNoLock(room, channel, uid, out var player) ||
                now < player.Fall.KnockbackUntil ||
                player.Fall.LastDamageAt is { } last && now - last < FallLandingDedupMs) return Task.CompletedTask;
            // The reported drop can include supported descent. Use the movement trajectory
            // that starts at the last device-supported height for this landing instead.
            if (player.Fall.SuppressesBackDeviceReport(now))
            {
                player.Fall.RememberBackDeviceLandingReport(meters, now);
                return Task.CompletedTask;
            }
            if (now < player.Fall.CannonReportSuppressedUntil || player.Fall.IsCannonFlight)
            {
                Log.Information("Cannon fall report room={RoomId} uid={Uid} reported={Meters:F2} tracking={Tracking}",
                    room.RoomId, uid, meters, player.Fall.IsCannonFlight);
                return Task.CompletedTask;
            }
            if (now < player.Fall.ServerMoveUntil) return Task.CompletedTask;
            player.Fall.ResetPosition();
            player.Fall.PositionSuppressedUntil = now + 800;
            batch = SettleGameFallNoLock(room, channel, player, new(meters, now), now, "113");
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
                player.Fall.CompleteLanding(landing, now);
                batch = SettleGameFallNoLock(room, channel, player, landing, now, "105");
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
                player.Fall.CompleteLanding(landing, now);
                batch = SettleGameFallNoLock(room, channel, player, landing, now, "105");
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
        if (now < fall.KnockbackUntil ||
            fall.LastDamageAt is { } last && now - last < FallLandingDedupMs) return null;
        var damage = CalculateFallDamage(meters);
        if (landing.CannonObservedMeters is { } observed)
            Log.Information("Cannon landing room={RoomId} uid={Uid} observed={Observed:F2} credited={Credited:F2} rawDamage={Damage}",
                room.RoomId, player.Uid, observed, meters, damage);
        if (landing.AfterBackDevice)
            Log.Information("Back device landing room={RoomId} uid={Uid} drop={Meters:F2} reported={Reported:F2} rawDamage={Damage}",
                room.RoomId, player.Uid, meters, landing.ReportedMeters, damage);
        if (damage <= 0)
            return landing.CannonObservedMeters.HasValue ? new SamuraiCombatBatch
            {
                Generation = room.Scores.Generation,
                FallDamage = new(channel, player, CaptureGameActorVitals(player, now), 0, false)
            } : null;

        fall.LastDamageAt = now;
        var batch = new SamuraiCombatBatch { Generation = room.Scores.Generation };
        var previous = player.CurrentHealth;
        var incoming = Math.Min(damage, player.MaxHealth);
        if (player.Boss.SkillId == BossSkillCatalog.IronWall && IsBossLowHealth(player))
            incoming = Math.Max(1, (int)MathF.Round(incoming * .75f));
        var afterShield = player.Profession.AbsorbWithShield(incoming, now);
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
        Log.Information("Fall damage room={RoomId} uid={Uid} source={Source} drop={Meters:F2} formulaDamage={FormulaDamage} damage={Damage} hp={Before}->{Health} killed={Killed}",
            room.RoomId, player.Uid, landing.ReportedMeters.HasValue ? "113+105" : source, meters, damage,
            previous - player.CurrentHealth, previous, player.CurrentHealth, killed);
        return batch;
    }
}
