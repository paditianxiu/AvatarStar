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
    private const int GrenadePeerReportGraceMs = 40;
    private const int RocketMinimumImpactWindowMs = 150;
    private const float RocketFlightSpeed = 25.3f;
    private const int RocketEarlyImpactWindowMs = 60;
    private const int PeerRocketReportGraceMs = 80;
    private const float RocketEarlyImpactTolerance = .6f;
    private const float BowFlightSpeed = 360f;
    private const int BowFuseReportLeadMs = 250;
    private const float LauncherShellGravity = 18f;
    private const float LauncherRollDrag = 1.6f;
    private const float LauncherShellRadius = .15f;
    private const int LauncherDetonateReportMs = 85;
    private const int LauncherFuseReportLeadMs = 250;
    private const int LauncherDetonateCommand = 0x40;
    private const float LauncherFlightSpeed = 28f;
    private const int ArrowShowerWindowMs = 3500;
    private readonly object _explosionLock = new();
    private long _nextExplosionToken;
    private ArrowShowerVolley? _arrowShower;
    private readonly List<PendingExplosion> _pendingExplosions = [];
    private readonly Dictionary<(PracticeRoomManager.ExplosionOwner, byte), long> _grenadeReadyAt = [];

    private sealed record PendingExplosion(PracticeRoomManager.ExplosionOwner Owner,
        PlayerStore.PlayerState.GameLoadoutItem Item, BlastKind Kind, Vector3 Origin, Vector3 Direction,
        Vector3 EstimatedCenter, int DelayMs, byte AttachedUid = 0, bool ExcludeShooter = false,
        Vector3 ThrowVelocity = default, float ThrowTime = 0f, int EarliestDetonationMs = 0)
    {
        public byte Slot => Item.Slot;
        public long LaunchedAt { get; } = Environment.TickCount64;
        public long Token { get; set; }
        public long? DetonateRequestedAt { get; set; }
        public Vector3? ReportedDisplacement { get; set; }
        public long? ImpactReportedAt { get; set; }
        public PeerBlastImpact? PeerImpact { get; set; }
        public Dictionary<byte, Vector3>? GrenadePeerDisplacements { get; set; }
        public Vector3? LauncherPosition { get; set; }
        public bool HasPredictedImpact { get; init; }
    }

    private sealed record ArrowShowerVolley(PracticeRoomManager.ExplosionOwner Owner, long ExpiresAt, int Count)
    {
        public long? ItemId { get; set; }
        public int Remaining { get; set; } = Count;
    }

    private readonly record struct PeerBlastImpact(byte VictimUid, Vector3 Center, Vector3 Displacement);

    private void ClearPendingExplosions()
    {
        lock (_explosionLock)
        {
            _pendingExplosions.Clear();
            _arrowShower = null;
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
            pending.Token = ++_nextExplosionToken;
            _pendingExplosions.Add(pending);
            return true;
        }
    }

    private void ArmArrowShower(PracticeRoomManager.PracticeRoomSession room, int level)
    {
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return;
        var count = ResolveSkillVolleyCount(CapturedSkillEffectFrames[GuardianArrowShowerSkillId].VolleyCounts!, level);
        var volley = new ArrowShowerVolley(owner, Environment.TickCount64 + ArrowShowerWindowMs, count);
        lock (_explosionLock) _arrowShower = volley;
        _ = ExpireArrowShowerAsync(volley);
    }

    private bool IsArrowShowerContinuation(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (!IsBowProjectileWeapon(item)) return false;
        PracticeRoomManager.ExplosionOwner owner;
        lock (_explosionLock)
        {
            if (_arrowShower is not { } volley || volley.ItemId != item.ItemId ||
                volley.ExpiresAt < Environment.TickCount64 || volley.Owner.Room != room) return false;
            owner = volley.Owner;
        }
        return _practiceRoomManager.IsExplosionOwnerCurrent(owner, this, requireAlive: true);
    }

    private void RecordArrowShowerProjectile(PendingExplosion pending)
    {
        if (!pending.Kind.IsArrow()) return;
        lock (_explosionLock)
        {
            if (_arrowShower is not { } volley || volley.Owner != pending.Owner ||
                volley.ExpiresAt < Environment.TickCount64 ||
                (volley.ItemId.HasValue && volley.ItemId != pending.Item.ItemId)) return;
            volley.ItemId = pending.Item.ItemId;
            if (--volley.Remaining > 0) return;
            _arrowShower = null;
        }
        ScheduleSkillAbilityOpen(3, .15f, "arrow-shower-volley-complete");
    }

    private async Task ExpireArrowShowerAsync(ArrowShowerVolley volley)
    {
        await Task.Delay(ArrowShowerWindowMs);
        lock (_explosionLock)
        {
            if (!ReferenceEquals(_arrowShower, volley)) return;
            _arrowShower = null;
        }
        if (_practiceRoomManager.IsExplosionOwnerCurrent(volley.Owner, this, requireAlive: true))
            ScheduleSkillAbilityOpen(3, 0f, "arrow-shower-volley-timeout");
    }

    internal static BlastKind ResolveProjectileBlastKind(PlayerStore.PlayerState.GameLoadoutItem item) =>
        item.Resource.StartsWith("bow_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Bow
            : item.Resource.StartsWith("grenadelauncher_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Launcher
            : item.Resource.StartsWith("rpg_", StringComparison.OrdinalIgnoreCase) ? BlastKind.Rocket
            : NormalizeGameEquipmentSubtype(item.Subtype) switch
            {
                12 => BlastKind.Bow, 14 => BlastKind.Launcher, _ => BlastKind.Rocket
            };

    internal static float ResolveProjectileFuse(PlayerStore.PlayerState.GameLoadoutItem item, BlastKind kind,
        Vector3 origin, PracticeRoomManager.ExplosionAim aim)
    {
        if (kind == BlastKind.Launcher)
            return Math.Clamp(ResolveGameWeaponRuntimeStats(item).ExplodeTime, 0f, 30f);
        if (kind.IsArrow() && TryGetWeaponTipNumber(item, "explodeTime", out var configured) && configured > 0f)
            return Math.Clamp(configured, 0f, 30f);
        var speed = kind == BlastKind.Bow ? BowFlightSpeed : RocketFlightSpeed;
        return aim.Missed && !kind.IsArrow() ? .6f : Math.Clamp(Vector3.Distance(origin, aim.Center) / speed, 0f, 30f);
    }

    private async Task FireExplosiveProjectileAsync(PracticeRoomManager.PracticeRoomSession room,
        PlayerStore.PlayerState.GameLoadoutItem item, PracticeRoomManager.GameShootAction shot, byte clientTargetUid)
    {
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return;
        var kind = ResolveProjectileBlastKind(item);
        var origin = new Vector3(ActionPoseRawToWorldCoordinate(shot.OriginXRaw),
            ActionPoseRawToWorldCoordinate(shot.OriginYRaw), ActionPoseRawToWorldCoordinate(shot.OriginZRaw));
        var hitRule = ResolveGameWeaponHitRule(item);
        var aim = _practiceRoomManager.ResolveExplosionAim(owner, shot, origin, kind, hitRule.MaxRange, clientTargetUid);
        var fuse = ResolveProjectileFuse(item, kind, origin, aim);
        var fuseMs = (int)MathF.Ceiling(fuse * 1000f);
        var waitMs = fuseMs + ImpactReportGraceMs;
        if (kind == BlastKind.Rocket)
        {
            // Give the real projectile time to hit even when the estimated ray
            // intersects a nearby wall that the projectile did not actually hit.
            var travelMs = Math.Clamp(hitRule.MaxRange, 12f, 75f) / RocketFlightSpeed * 1000f;
            waitMs = aim.Missed
                ? Math.Max(RocketMinimumImpactWindowMs, (int)travelMs + ImpactReportGraceMs)
                : Math.Max(RocketMinimumImpactWindowMs, fuseMs + ImpactReportGraceMs);
        }
        var pending = new PendingExplosion(owner, item, kind, origin, aim.Direction, aim.Center,
            waitMs, kind.IsArrow() ? aim.TargetUid : (byte)0,
            ExcludeShooter: aim.Missed && (kind is BlastKind.Rocket || kind.IsArrow()),
            EarliestDetonationMs: kind.IsArrow() ? fuseMs : 0)
        {
            HasPredictedImpact = !aim.Missed
        };
        if (!ArmExplosion(pending)) return;
        if (!IsArrowShowerContinuation(room, item)) RecordAcceptedWeaponShot(room, item, owner);
        RecordArrowShowerProjectile(pending);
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
        var estimated = PredictGrenadeContact(map, origin, velocity, floor, fuse, out var airTime);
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

    private async Task RunDelayedExplosionAsync(PendingExplosion pending, bool manualDetonation = false,
        long? reportDeadline = null)
    {
        try
        {
            var deadline = manualDetonation
                ? pending.DetonateRequestedAt!.Value + LauncherDetonateReportMs
                : reportDeadline ?? pending.LaunchedAt + pending.DelayMs;
            while (true)
            {
                var remaining = deadline - Environment.TickCount64;
                if (remaining > 0) await Task.Delay((int)remaining);
                lock (_explosionLock)
                {
                    // A queued right-click has its own report window. Only one path may take a shell.
                    if (!manualDetonation && pending.DetonateRequestedAt.HasValue) return;
                    if (!_pendingExplosions.Contains(pending)) return;
                    if (pending.Kind == BlastKind.Grenade && pending.ImpactReportedAt is { } reportedAt &&
                        Environment.TickCount64 < reportedAt + GrenadePeerReportGraceMs)
                    {
                        deadline = reportedAt + GrenadePeerReportGraceMs;
                        continue;
                    }
                    _pendingExplosions.Remove(pending);
                    break;
                }
            }
            if (pending.Kind == BlastKind.Rocket && !pending.HasPredictedImpact &&
                pending.ReportedDisplacement is null && pending.PeerImpact is null)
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

    internal static Vector3 PredictGrenadeContact(AiNavigation? map, Vector3 origin, Vector3 velocity,
        float fallbackFloor, float fuse, out float airTime)
    {
        airTime = fuse;
        if (map is null)
        {
            var height = MathF.Max(0f, origin.Y - fallbackFloor);
            var landTime = (velocity.Y + MathF.Sqrt(velocity.Y * velocity.Y + 2f * GrenadeGravity * height)) / GrenadeGravity;
            airTime = MathF.Min(fuse, landTime);
            return GrenadePoint(origin, velocity, airTime);
        }

        // The floor must be underneath the projectile. A throw off a ledge can
        // pass below the thrower's platform before it meets the lower floor.
        var steps = Math.Clamp((int)MathF.Ceiling(fuse * 30f), 16, 240);
        var previous = origin;
        for (var i = 1; i <= steps; i++)
        {
            var next = GrenadePoint(origin, velocity, fuse * i / steps);
            if (map.TryIntersectSegment(previous, next, out var contact, out var normal))
            {
                var segment = next - previous;
                var segmentTime = fuse / steps;
                if (MathF.Abs(normal.Y) > .35f || MathF.Abs(Vector3.Dot(segment / segmentTime, normal)) >= 2f)
                {
                    airTime = segmentTime * (i - 1 + Vector3.Distance(previous, contact) / segment.Length());
                    return contact;
                }
            }
            previous = next;
        }
        return previous;
    }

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

    private bool TryRecordLauncherPosition(PracticeRoomManager.PracticeRoomSession room, Vector3 position, Vector3 velocity)
    {
        var speed = velocity.Length();
        if (speed < LauncherFlightSpeed * .6f || speed > LauncherFlightSpeed * 1.4f ||
            !_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return false;

        lock (_explosionLock)
        {
            var shell = _pendingExplosions.LastOrDefault(p => p.Owner == owner && p.Kind == BlastKind.Launcher &&
                !p.DetonateRequestedAt.HasValue);
            if (shell is null) return false;
            var age = (Environment.TickCount64 - shell.LaunchedAt) / 1000f;
            var travel = Vector3.Distance(shell.Origin, position);
            if (travel > MathF.Min(MaxReportedBlastTravel, 40f * age + 1f) ||
                (shell.LauncherPosition is { } previous && travel + 1f < Vector3.Distance(shell.Origin, previous)))
                return false;
            shell.LauncherPosition = position;
            return true;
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

        Log.Information("Launcher detonate uid={Uid} slot={Slot} shot={Shot} command={Command:X8}",
            owner.Uid, pending.Slot, pending.Token, command);
        await _practiceRoomManager.BroadcastGrenadeLauncherDetonationAsync(owner, this, command);
        _ = RunDelayedExplosionAsync(pending, manualDetonation: true);
    }

    private async Task<bool> TryHandleExplosionNotifyAsync(byte[] payload, byte attackerUid, byte slot)
    {
        if (payload.Length is not (18 or 32) || _currentGameRoom is not { } room) return false;
        var displacement = new Vector3(BitConverter.ToSingle(payload, 5), BitConverter.ToSingle(payload, 9),
            BitConverter.ToSingle(payload, 13));
        if (!IsFiniteGameVector3(displacement.X, displacement.Y, displacement.Z) ||
            displacement.LengthSquared() > MaxReportedBlastTravel * MaxReportedBlastTravel) return false;
        if (attackerUid != _localGameUid)
        {
            return slot != 0 && _practiceRoomManager.TryRoutePeerBlastReport(room, this, _localGameUid,
                attackerUid, slot, displacement);
        }
        if (!_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _, requireAlive: false))
            return false;

        PendingExplosion? pending;
        lock (_explosionLock)
        {
            var candidates = _pendingExplosions.Where(p => p.Owner == owner && !p.ReportedDisplacement.HasValue &&
                (slot == 0 ? p.Kind == BlastKind.Launcher : p.Slot == slot));
            pending = candidates.FirstOrDefault(p => p.DetonateRequestedAt.HasValue) ?? candidates.FirstOrDefault();
            if (slot != 0 && (pending is null || pending is { Kind: BlastKind.Launcher, DetonateRequestedAt: null }))
            {
                // The client detonates its oldest shell but can echo the new selected slot.
                // An armed launcher in that slot does not own the echo of an earlier 107.
                var awaitingReport = _pendingExplosions.Where(p => p.Owner == owner && p.DetonateRequestedAt.HasValue)
                    .Take(2).ToArray();
                if (awaitingReport.Length == 1) pending = awaitingReport[0];
            }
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
                // An early impact can confirm a collision before the arrow's fuse. Only accept it
                // when it agrees with this arrow's computed impact, so stale reports cannot move it.
                var reportedCenter = pending.Origin - displacement;
                if (!pending.HasPredictedImpact || displacement.LengthSquared() < .25f ||
                    displacement.Length() > BowFlightSpeed * ageMs / 1000f + .6f ||
                    Vector3.DistanceSquared(reportedCenter, pending.EstimatedCenter) > .25f) return true;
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
            if (pending.Kind == BlastKind.Launcher)
                Log.Information("Launcher impact uid={Uid} shot={Shot} slot={Slot} reportSlot={ReportSlot} ageMs={AgeMs} report={Report}",
                    owner.Uid, pending.Token, pending.Slot, slot, ageMs, displacement);
            if (pending.Kind.IsArrow() && ageMs < pending.EarliestDetonationMs)
                return true;
            if (pending.Kind == BlastKind.Grenade)
            {
                // The thrower's 114 can arrive before nearby replicas finish their fuse.
                // Wait briefly for their prediction vectors before sending the native impact.
                _ = RunDelayedExplosionAsync(pending, reportDeadline: now + GrenadePeerReportGraceMs);
                return true;
            }
            _pendingExplosions.Remove(pending);
        }
        await ExplodeAsync(pending);
        return true;
    }

    internal bool TryRecordPeerBlastReport(PracticeRoomManager.ExplosionOwner owner, byte victimUid,
        Vector3 feet, byte slot, Vector3 displacement)
    {
        PendingExplosion? pending;
        lock (_explosionLock)
        {
            var now = Environment.TickCount64;
            var grenade = _pendingExplosions.FirstOrDefault(p => p.Owner == owner && p.Slot == slot && p.Kind == BlastKind.Grenade);
            if (grenade is not null)
            {
                var maxDisplacement = ResolveExplosionRadius(grenade.Item, grenade.Kind) + .5f;
                if (displacement.LengthSquared() > maxDisplacement * maxDisplacement ||
                    (grenade.ImpactReportedAt is { } reportedAt && now > reportedAt + GrenadePeerReportGraceMs)) return false;
                grenade.GrenadePeerDisplacements ??= new();
                grenade.GrenadePeerDisplacements.TryAdd(victimUid, displacement);
                return true;
            }
            pending = _pendingExplosions.FirstOrDefault(p => p.Owner == owner && p.Slot == slot &&
                !p.ReportedDisplacement.HasValue && !p.PeerImpact.HasValue &&
                (p.Kind == BlastKind.Rocket || p.Kind == BlastKind.Bow &&
                    now - p.LaunchedAt + BowFuseReportLeadMs >= p.EarliestDetonationMs));
            if (pending is null || pending.ReportedDisplacement.HasValue || pending.PeerImpact.HasValue ||
                pending.Kind is not (BlastKind.Bow or BlastKind.Rocket)) return false;
            var age = now - pending.LaunchedAt;
            if (pending.Kind == BlastKind.Bow && age + BowFuseReportLeadMs < pending.EarliestDetonationMs)
                return false;
            var radius = ResolveExplosionRadius(pending.Item, pending.Kind);
            if (displacement.LengthSquared() > radius * radius) return false;

            // The receiving client measures the impact at its own actor. Treat the
            // inferred point as a fallback only when the armed shot can reach it.
            var center = feet - displacement;
            var offset = center - pending.Origin;
            var along = Vector3.Dot(offset, pending.Direction);
            var maxTravel = pending.Kind == BlastKind.Rocket
                ? MathF.Min(75f, RocketFlightSpeed * age / 1000f + RocketEarlyImpactTolerance)
                : 75f;
            if (along < 0f || offset.LengthSquared() > maxTravel * maxTravel) return false;
            var map = AiNavigation.ForLevel(owner.Room.LevelId);
            var lateralLimit = pending.Kind == BlastKind.Rocket ? 1.25f : 2f;
            if (Vector3.DistanceSquared(offset, pending.Direction * along) > lateralLimit * lateralLimit)
            {
                // For a missed bow ray, corroborate the peer point with a nearby map floor
                // and the shot's horizontal bearing. Keep an established hit authoritative.
                var flatShot = pending.Direction with { Y = 0f };
                var flatOffset = offset with { Y = 0f };
                if (pending.Kind != BlastKind.Bow || pending.HasPredictedImpact || map is null ||
                    flatShot.LengthSquared() < .01f || flatOffset.LengthSquared() > 24f * 24f ||
                    Vector3.Dot(flatOffset, Vector3.Normalize(flatShot)) < .9f * flatOffset.Length() ||
                    !map.TryIntersectSegment(center + Vector3.UnitY * .6f, center - Vector3.UnitY * .6f,
                        out var ground, out var floorNormal) || MathF.Abs(floorNormal.Y) < .55f) return false;
                center = ground;
            }
            if (map is not null && map.TryIntersectSegment(pending.Origin, center, out _, out _, endpointClearance: .2f))
                return false;
            pending.PeerImpact = new(victimUid, center, displacement);
        }
        if (pending.Kind == BlastKind.Rocket) _ = FinishPeerRocketImpactAsync(pending);
        return true;
    }

    private async Task FinishPeerRocketImpactAsync(PendingExplosion pending)
    {
        try
        {
            await Task.Delay(PeerRocketReportGraceMs);
            lock (_explosionLock)
            {
                if (!_pendingExplosions.Remove(pending)) return;
            }
            await ExplodeAsync(pending);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Peer-confirmed rocket impact failed uid={Uid} slot={Slot}", pending.Owner.Uid, pending.Slot);
        }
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
        var centerSource = pending.HasPredictedImpact ? "predicted-contact" : "predicted";
        if (pending.Kind == BlastKind.Launcher)
        {
            var detonatedAt = pending.DetonateRequestedAt ?? pending.ImpactReportedAt ??
                (pending.LaunchedAt + pending.DelayMs - ImpactReportGraceMs);
            var elapsed = Math.Clamp((detonatedAt - pending.LaunchedAt) / 1000f, 0f, 30f);
            if (pending.LauncherPosition is { } shellPosition)
            {
                center = map is not null && map.TryIntersectSegment(pending.Origin, shellPosition,
                    out var hit, out _, endpointClearance: .15f) ? hit : shellPosition;
                centerSource = "shell-sync";
            }
            else if (displacement is { } report && IsLauncherTravelReport(report, elapsed))
            {
                center = pending.Origin - report;
                useImpact = true;
            }
            else
            {
                center = ResolveLauncherShellCenter(pending.Origin, pending.Direction, pending.EstimatedCenter, map, elapsed);
            }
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
        var peer = pending.PeerImpact;
        var usePeerImpact = !useImpact && pending.AttachedUid == 0 && peer.HasValue;
        if (usePeerImpact && peer is { } peerImpact) center = peerImpact.Center;
        var radius = ResolveExplosionRadius(item, pending.Kind);
        var explosion = new WeaponExplosion(pending.Kind, pending.Slot, center, radius, pending.Direction,
            displacement, pending.AttachedUid, pending.ExcludeShooter && !useImpact && !usePeerImpact,
            peer?.VictimUid ?? 0, peer?.Displacement, pending.GrenadePeerDisplacements);
        var (enemyHits, selfPush) = await _practiceRoomManager.ApplyWeaponExplosionAsync(pending.Owner, this,
            explosion, ResolveGameWeaponDamage(item), ResolveGameWeaponHitRule(item));
        if (useImpact) centerSource = "owner-report";
        if (usePeerImpact) centerSource = "peer-report";
        Log.Information("Weapon explosion {Resource} uid={Uid} slot={Slot} shot={Shot} origin={Origin} direction={Direction} center={Center} centerSource={CenterSource} radius={Radius} report={Report} enemyHits={EnemyHits} selfPush={SelfPush}",
            item.Resource, pending.Owner.Uid, pending.Slot, pending.Token, pending.Origin, pending.Direction, center,
            centerSource, radius, displacement, enemyHits, selfPush);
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
        if (!map.TryIntersectSegment(origin, origin + direction * 3f, out var hit, out var normal)) return false;
        // A steep downward bearing can confirm nearby ground even when the reconstructed
        // shot pitch points up. For walls and shallow bearings still require shot alignment.
        if (Vector3.Dot(shotDirection, direction) < .5f && (direction.Y > -.8f || MathF.Abs(normal.Y) < .7f))
            return false;
        center = hit;
        return true;
    }

    internal static Vector3 ResolveLauncherShellCenter(Vector3 origin, Vector3 direction, Vector3 estimatedCenter,
        AiNavigation? map, float elapsed)
    {
        var progress = LauncherFlightSpeed * elapsed;
        if (map is null)
            return progress < Vector3.Distance(origin, estimatedCenter)
                ? origin + direction * progress : estimatedCenter;

        const float simulationStep = 1f / 60f;
        var point = origin;
        var velocity = direction * LauncherFlightSpeed;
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
            hit.Killed ? 0 : vitals.Shield, impact, "damage");
        if (!hit.Killed && hasVitals)
            await SendGameActorVitalsAsync(hit.VictimUid, vitals with { Health = hit.VictimHealth });
    }

    internal async Task SendBlastPushOnlyAsync(int roomId, PracticeRoomManager.GameBlastPush blast)
    {
        if (_currentGameRoom?.RoomId != roomId || blast.VictimUid != _localGameUid ||
            !_practiceRoomManager.TryGetGameActorVitals(roomId, blast.VictimUid, out var vitals) || vitals.Health <= 0) return;

        // Use the native launch shape with unchanged health and shield and current match counters.
        // This event stays out of the combat damage path, including guard, poison and scoring.
        await SendExplosion121Async(blast.AttackerUid, blast.VictimUid, vitals.Health, vitals.Shield,
            blast.Impact, "push-only");
        await SendGameActorVitalsAsync(blast.VictimUid, vitals);
        if (vitals.ShieldSeconds > 0f)
            await SendProfessionShieldEffectAsync(blast.VictimUid, blast.VictimUid, vitals.ShieldSeconds);
    }

    private static short ToGameShieldWord(int shield) => unchecked((short)Math.Clamp(shield, 0, ushort.MaxValue));

    private async Task SendExplosion121Async(byte attackerUid, byte victimUid, int health, int shield,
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
        // In capture #5932/#5933, the direct hit and splash share the same cumulative
        // damage word at offset 16. This word is present even on nonlethal 0x4E frames.
        writer.WriteShort(GameScoreShort(impact.AttackerKills));
        writer.WriteShort(GameScoreShort(impact.VictimDeaths));
        writer.WriteInt(impact.AttackerDamageDealt);
        writer.WriteInt(health);
        var first = impact.FirstVelocity;
        WriteCompressedVector3(writer, first.X, first.Y, first.Z);
        var push = impact.Push;
        WriteCompressedVector3(writer, push.X, push.Y, push.Z);
        await SendPacketAsync(writer);
        if (victimUid == _localGameUid || attackerUid == _localGameUid)
            Log.Information("Blast 121 -> {Remote}: attacker={Attacker} victim={Victim} slot={Slot} mode={Mode} health={Health} shield={Shield} damageDealt={DamageDealt} v1={First} v2={Push}",
                _remoteLabel, attackerUid, victimUid, impact.Slot, reason, health, shield, impact.AttackerDamageDealt, first, push);
    }

    internal static float ResolveExplosionRadius(PlayerStore.PlayerState.GameLoadoutItem item, BlastKind kind)
    {
        if (!TryGetWeaponTipNumber(item, "distance", out var radius) || radius < 0f)
            return kind switch { BlastKind.Bow => 4f, BlastKind.Launcher => 4.5f, _ => 5f };
        var addition = (float)WeaponUpgrades.Value(ResolveWeaponAddition(item), WeaponUpgrades.BlastRadius);
        return Math.Clamp(NormalizeWeaponDistance(radius + addition), 0f, 30f);
    }

}
