using System.Numerics;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    private const int BossBarrierCapacity = 400;
    private const float BossBarrierEffectSeconds = 10;
    private const float BossAreaRadius = 4f;
    private const float BoltAllyRadius = 3f;
    private const byte BossBarrierBuff = 0x96;
    private const byte HellFireBleedBuff = 0x36;
    private const byte BoltSpeedBuff = 0x3B;

    internal sealed class BossCombatState
    {
        internal int SkillId { get; set; }
        internal bool LowHealth { get; set; }
        internal int Barrier { get; set; }
        internal long BoltAllyUntil { get; set; }
        internal long BurnScanUntil { get; set; }
        internal long NextBurnScan { get; set; }
        internal HashSet<byte> BurnTargets { get; } = [];
        internal BossBleed? Bleed { get; set; }
    }

    internal sealed record BossBleed(byte Source, long CharacterId, long NextTick, int TicksLeft);
    internal sealed record BossBuffChange(byte Uid, byte BuffId, bool Open, float Duration = 0, byte Value = 0);

    private static bool IsBossLowHealth(GamePlayerRuntime player) =>
        player.CurrentHealth > 0 && (long)player.CurrentHealth * 10 < (long)player.MaxHealth * 3;

    private static void UpdateBossHealthNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch, long now)
    {
        var boss = player.Boss;
        var low = IsBossLowHealth(player);
        if (boss.LowHealth == low) return;
        boss.LowHealth = low;
        switch (boss.SkillId)
        {
            case BossSkillCatalog.IronWall:
                batch.BossBuffs.Add(new(player.Uid, 0x35, low));
                break;
            case BossSkillCatalog.HellFire:
                batch.BossBuffs.Add(new(player.Uid, 0x37, low));
                if (low && boss.BurnScanUntil <= now)
                {
                    boss.BurnTargets.Clear();
                    boss.NextBurnScan = now;
                    boss.BurnScanUntil = now + 8_000;
                }
                break;
            case BossSkillCatalog.Bolt:
                var allyBonus = player.CurrentHealth > 0 && boss.BoltAllyUntil > now;
                batch.BossBuffs.Add(new(player.Uid, BoltSpeedBuff, low || allyBonus, Value: low ? (byte)6 : (byte)5));
                batch.BossBuffs.Add(new(player.Uid, 0x60, low));
                break;
            case BossSkillCatalog.EnergyBarrier:
                if (low)
                {
                    boss.Barrier = BossBarrierCapacity;
                    batch.BossBuffs.Add(new(player.Uid, BossBarrierBuff, true, BossBarrierEffectSeconds));
                }
                else CloseBossBarrierNoLock(player, batch);
                break;
        }
    }

    private static void CloseBossBarrierNoLock(GamePlayerRuntime actor, SamuraiCombatBatch batch)
    {
        if (actor.Boss.Barrier <= 0) return;
        actor.Boss.Barrier = 0;
        batch.BossBuffs.Add(new(actor.Uid, BossBarrierBuff, false));
    }

    private static void ClearBossLifeNoLock(GamePlayerRuntime actor, SamuraiCombatBatch batch, long now)
    {
        UpdateBossHealthNoLock(actor, batch, now);
        if (actor.Boss.BoltAllyUntil != 0) batch.BossBuffs.Add(new(actor.Uid, BoltSpeedBuff, false));
        if (actor.Boss.Bleed is not null) batch.BossBuffs.Add(new(actor.Uid, HellFireBleedBuff, false));
        actor.Boss.BoltAllyUntil = 0;
        actor.Boss.Bleed = null;
        actor.Boss.BurnScanUntil = 0;
        actor.Boss.BurnTargets.Clear();
        CloseBossBarrierNoLock(actor, batch);
    }

    private static int ApplyBossBarrierNoLock(GamePlayerRuntime victim, int damage, SamuraiCombatBatch batch, out bool burst)
    {
        var remaining = victim.Boss.Barrier;
        burst = damage >= remaining && remaining > 0;
        if (burst) CloseBossBarrierNoLock(victim, batch);
        else if (remaining > 0) victim.Boss.Barrier -= damage;
        return Math.Max(0, damage - remaining);
    }

    private static bool BossTargetsInRange(GamePlayerRuntime origin, GamePlayerRuntime target, float radius) =>
        TryResolveProximityWorldPosition(origin, false, out var a) && TryResolveProximityWorldPosition(target, false, out var b) &&
        DistanceSquared(a.X, a.Y, a.Z, b.X, b.Y, b.Z) <= radius * radius;

    private static int ApplyBossHealingBonus(GamePlayerRuntime healer, int amount, long now)
    {
        var bonus = healer.Boss.SkillId == BossSkillCatalog.Bolt && IsBossLowHealth(healer) ? 15 :
            healer.Boss.BoltAllyUntil > now ? 10 : 0;
        return (int)MathF.Round(amount * (1 + bonus / 100f));
    }

    private static bool HasPendingBossEffects(GamePlayerRuntime actor) => actor.Boss.BoltAllyUntil != 0 || actor.Boss.Bleed is not null || actor.Boss.BurnScanUntil != 0 ||
        actor.Boss.SkillId == BossSkillCatalog.Bolt && IsBossLowHealth(actor);

    private static void TickBossEffectsNoLock(PracticeRoomSession room, Dictionary<byte, GamePlayerRuntime> players,
        GamePlayerRuntime actor, SamuraiCombatBatch batch, long now)
    {
        var boss = actor.Boss;
        if (boss.BoltAllyUntil != 0 && boss.BoltAllyUntil <= now)
        {
            boss.BoltAllyUntil = 0;
            if (!(boss.SkillId == BossSkillCatalog.Bolt && IsBossLowHealth(actor)))
                batch.BossBuffs.Add(new(actor.Uid, BoltSpeedBuff, false));
        }
        if (actor.CurrentHealth <= 0) return;
        var team = ResolveGamePlayerTeamId(room, actor);
        if (team == GameTeamSpectator) return;

        if (boss.SkillId == BossSkillCatalog.Bolt && IsBossLowHealth(actor))
        {
            foreach (var ally in players.Values)
            {
                if (ally == actor || ally.CurrentHealth <= 0 || ally.Boss.BoltAllyUntil > now ||
                    !IsSameGameTeam(team, ResolveGamePlayerTeamId(room, ally)) || !BossTargetsInRange(actor, ally, BoltAllyRadius)) continue;
                ally.Boss.BoltAllyUntil = now + 10_000;
                if (!(ally.Boss.SkillId == BossSkillCatalog.Bolt && IsBossLowHealth(ally)))
                    batch.BossBuffs.Add(new(ally.Uid, BoltSpeedBuff, true, Value: 5));
            }
        }
        if (boss.BurnScanUntil != 0 && boss.BurnScanUntil <= now) boss.BurnScanUntil = 0;
        if (boss.BurnScanUntil > now && boss.NextBurnScan <= now)
        {
            boss.NextBurnScan = now + 1000;
            foreach (var enemy in players.Values)
            {
                if (enemy.CurrentHealth <= 0 || !IsEnemyTeam(team, ResolveGamePlayerTeamId(room, enemy)) ||
                    !BossTargetsInRange(actor, enemy, BossAreaRadius) || !boss.BurnTargets.Add(enemy.Uid)) continue;
                enemy.Boss.Bleed = new(actor.Uid, actor.CharacterId, now + 1000, 8);
                batch.BossBuffs.Add(new(enemy.Uid, HellFireBleedBuff, true, 8));
            }
        }
        if (boss.Bleed is { } bleed && bleed.NextTick <= now)
        {
            var validSource = players.TryGetValue(bleed.Source, out var source) && source.CharacterId == bleed.CharacterId &&
                IsEnemyTeam(team, ResolveGamePlayerTeamId(room, source));
            boss.Bleed = validSource && bleed.TicksLeft > 1
                ? bleed with { NextTick = now + 1000, TicksLeft = bleed.TicksLeft - 1 }
                : null;
            if (!validSource) batch.BossBuffs.Add(new(actor.Uid, HellFireBleedBuff, false));
            else ApplyCombatDamageNoLock(room, source!, actor, Math.Max(1, (int)MathF.Round(actor.MaxHealth * .05f)),
                false, null, batch, now, roomPlayers: players);
        }
    }
}
