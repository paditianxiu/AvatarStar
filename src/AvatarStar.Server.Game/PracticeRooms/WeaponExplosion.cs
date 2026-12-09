using System.Numerics;

namespace AvatarStar.Server.Game;

internal enum BlastKind { Grenade, Launcher, Rocket, Bow, Crossbow }

internal static class BlastKindExtensions
{
    internal static bool IsArrow(this BlastKind kind) => kind is BlastKind.Bow or BlastKind.Crossbow;
}

internal readonly record struct WeaponExplosion(BlastKind Kind, byte Slot, Vector3 Center, float Radius,
    Vector3 ShotDirection, Vector3? ReportedDisplacement, byte AttachedUid, bool ExcludeShooter,
    byte PeerVictimUid = 0, Vector3? PeerDisplacement = null,
    IReadOnlyDictionary<byte, Vector3>? GrenadePeerDisplacements = null)
{
    internal const float CharacterGravity = 16.9f;
    private const float WallProbeDistance = 1.2f;
    // Captured cannon and grenade self-launches top out around 12.5 m/s. Reserve a little
    // headroom and cap the final velocity, including point-blank ground and wall bonuses.
    private const float SelfLaunchSpeedCap = 13f;
    private const float WallHorizontalSpeedCap = 2.9f;

    internal Vector3 ResolvePush(AiNavigation? map, Vector3 center, Vector3 feet, float distance, float wallFactor,
        bool self, bool enemy, out string? suppression)
    {
        suppression = null;
        var falloff = distance <= 1f ? 1f : Radius > 0f ? Math.Clamp(1f - distance / Radius, 0f, 1f) : 0f;
        if (self)
        {
            if (ExcludeShooter)
            {
                suppression = "missing-impact";
                return Vector3.Zero;
            }
            if (Kind == BlastKind.Launcher)
            {
                falloff = MathF.Max(.35f, falloff);
                if (ReportedDisplacement is { } report && report.LengthSquared() < .09f)
                {
                    suppression = "launcher-small-114";
                    return Vector3.Zero;
                }
            }
            if (Kind is BlastKind.Grenade or BlastKind.Rocket && distance > 3.5f)
            {
                suppression = "self-range";
                return Vector3.Zero;
            }
            if (Kind == BlastKind.Launcher && feet.Y - center.Y > 2f)
            {
                suppression = "launcher-below-feet";
                return Vector3.Zero;
            }
            if (falloff <= 0f)
            {
                suppression = "zero-falloff";
                return Vector3.Zero;
            }
        }

        var delta = feet - center;
        var away = new Vector2(delta.X, delta.Z);
        if (self && distance < .5f) away = new(-ShotDirection.X, -ShotDirection.Z);
        else if (self && away.LengthSquared() <= .09f && ReportedDisplacement is { } report)
            away = new(report.X, report.Z);
        else if (self && away.LengthSquared() <= .09f) away = Vector2.Zero;
        var direction = away.LengthSquared() > .000001f ? Vector2.Normalize(away) : Vector2.Zero;
        var height = Math.Clamp((feet.Y + .9f - center.Y) / 1.2f, -1f, 1f);
        var horizontalHeight = 1f - .2f * height;
        var liftHeight = 1f + .3f * height;

        if (Kind == BlastKind.Rocket && enemy)
            return ToPush(direction, falloff * horizontalHeight * wallFactor, 12f * falloff * liftHeight * wallFactor);

        var (horizontal, lift) = Kind switch
        {
            BlastKind.Grenade => (2.8f, 12.7f),
            BlastKind.Launcher => (2.4f, 13.7f),
            BlastKind.Rocket => (2.8f, 16.615f),
            _ => (2.2f, 9.5f)
        };
        var wallGain = 1f;
        var nearWall = FindNearbyWall(map, feet + Vector3.UnitY * .9f, out var wallNormal, out var wallDistance);
        if (nearWall)
        {
            wallGain = 1f + .4f * (1f - wallDistance / WallProbeDistance);
            var normalComponent = Vector2.Dot(direction, wallNormal);
            if (normalComponent < 0f)
            {
                var tangent = direction - wallNormal * normalComponent;
                direction = tangent.LengthSquared() < .15f * .15f ? Vector2.Zero : Vector2.Normalize(tangent);
            }
        }
        if (self && Kind == BlastKind.Bow)
        {
            var airScale = ReportedDisplacement is null && center.Y - feet.Y > 1.2f ? .35f : 1f;
            return ToPush(direction, horizontal * airScale * wallFactor, lift * airScale * wallFactor);
        }

        var liftFalloff = self ? falloff : Kind switch
        {
            BlastKind.Grenade => 1f,
            BlastKind.Launcher => falloff * falloff,
            _ => falloff
        };
        horizontal *= falloff * wallFactor * wallGain * horizontalHeight;
        lift *= liftFalloff * wallFactor * wallGain * .9f * liftHeight;
        if (self && Kind == BlastKind.Grenade)
        {
            horizontal *= 1.3f;
            lift *= 1.3f;
        }
        if (self && Kind == BlastKind.Rocket) lift *= 1.3f;
        if (enemy && Kind == BlastKind.Launcher)
        {
            horizontal *= .7f;
            lift *= .5f;
        }
        if (self)
        {
            // Height is proportional to velocity squared, so the height ceiling falls off linearly.
            lift = Math.Clamp(lift, 0f, SelfLaunchSpeedCap * MathF.Sqrt(falloff));
            if (nearWall) horizontal = MathF.Min(horizontal, WallHorizontalSpeedCap);
        }
        var push = ToPush(direction, horizontal, lift);
        // The captured 121 launch has a horizontal axis even on an almost vertical hit.
        // A bow attached to its victim otherwise produces an exactly zero horizontal vector.
        if (!nearWall && lift > 0f && (Kind is BlastKind.Bow or BlastKind.Launcher) &&
            MathF.Abs(push.X) + MathF.Abs(push.Z) < .01f)
            push.X = .05f;
        return push;
    }

    private static Vector3 ToPush(Vector2 direction, float horizontal, float lift) =>
        new(direction.X * horizontal, lift, direction.Y * horizontal);

    private static bool FindNearbyWall(AiNavigation? map, Vector3 origin, out Vector2 normal, out float distance)
    {
        normal = default;
        distance = WallProbeDistance;
        if (map is null) return false;
        for (var i = 0; i < 8; i++)
        {
            var angle = i * MathF.PI / 4f;
            var offset = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * WallProbeDistance;
            if (!map.TryIntersectSegment(origin, origin + offset, out var hit, out var surface, wallsOnly: true)) continue;
            var probeDistance = Vector3.Distance(origin, hit);
            if (probeDistance >= distance) continue;
            distance = probeDistance;
            if (Vector3.Dot(surface, offset) > 0f) surface = -surface;
            normal = Vector2.Normalize(new Vector2(surface.X, surface.Z));
        }
        return distance < WallProbeDistance;
    }
}
