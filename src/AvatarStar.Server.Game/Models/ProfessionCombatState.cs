namespace AvatarStar.Server.Game;

internal sealed class ProfessionCombatState
{
    private static readonly int[] PoisonPierceTick = [80, 110, 150, 200, 260];
    private static readonly int[] PoisonPierceChance = [10, 15, 20, 25, 30];
    private static readonly int[] GasBombTick = [100, 140, 180, 220, 260];
    private static readonly int[] GasBombChance = [20, 25, 30, 35, 40];
    private static readonly int[] LifeDrainPercent = [18, 26, 34, 42, 50];
    private static readonly int[] LifePuppetChance = [26, 32, 38, 44, 50];
    private static readonly int[] LifePuppetRecoveryPercent = [10, 15, 20, 25, 30];
    private static readonly int[] OverreactionHealthPercent = [32, 49, 66, 83, 100];
    private static readonly int[] ConductionHealPercent = [80, 98, 116, 134, 152];
    private static readonly int[] ConductionIncomingHealPercent = [45, 58, 71, 84, 100];
    private static readonly int[] ConverterDamagePercent = [11, 13, 15, 18, 21];
    private static readonly int[] ShieldPercent = [21, 23, 25, 29, 33];
    private static readonly int[] PerseverancePercent = [3, 4, 5, 7, 9];
    private static readonly int[] PerseveranceHealing = [40, 60, 80, 100, 120];
    private static readonly float[] CriticalRateBonus = [.03f, .05f, .08f, .11f, .15f];
    private static readonly float[] CriticalDamageBonus = [.20f, .26f, .32f, .40f, .50f];
    private static readonly float[] MachineGunRateBonus = [.10f, .13f, .16f, .20f, .25f];
    private static readonly float[] MachineGunSpreadPenalty = [.02f, .03f, .04f, .05f, .06f];

    internal int PerseveranceLevel { get; set; }
    internal int FatalShotLevel { get; set; }
    internal int DamageConverterLevel { get; set; }
    private int _storedDamage;

    internal void StoreDamage(int damage, int maxHealth)
    {
        if (DamageConverterLevel > 0)
            _storedDamage = (int)Math.Min(maxHealth, (long)_storedDamage + damage);
    }

    internal bool CanReleaseStoredDamage(int maxHealth) => DamageConverterLevel > 0 && _storedDamage >= maxHealth;

    internal int ReleaseStoredDamage(int maxHealth)
    {
        _storedDamage = 0;
        return maxHealth * AtLevel(ConverterDamagePercent, DamageConverterLevel) / 100;
    }
    internal int LifeDrainLevel { get; set; }
    internal const byte LifePuppetBuffId = 66;
    internal const int LifePuppetSeconds = 10;
    internal LifePuppetEffect? LifePuppet { get; set; }
    internal sealed record LifePuppetEffect(byte SourceUid, long SourceCharacterId, int RecoveryPercent, long EndsAt);

    internal int RollLifePuppet(int roll) => roll < AtLevel(LifePuppetChance, LifeDrainLevel)
        ? AtLevel(LifePuppetRecoveryPercent, LifeDrainLevel)
        : 0;
    internal int PoisonPierceLevel { get; set; }
    internal int GasBombLevel { get; set; }
    internal PoisonEffect? Poison { get; set; }
    internal sealed record PoisonEffect(byte SourceUid, long SourceCharacterId, int Damage, long NextTick, int TicksLeft);

    internal int RollPoison(bool knife, bool gasBomb, int roll)
    {
        if (knife && roll < AtLevel(PoisonPierceChance, PoisonPierceLevel)) return AtLevel(PoisonPierceTick, PoisonPierceLevel);
        if (gasBomb && roll < AtLevel(GasBombChance, GasBombLevel)) return AtLevel(GasBombTick, GasBombLevel);
        return 0;
    }

    internal Dictionary<string, long> MedicineReadyAt { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<MedicineHeal> MedicineHeals { get; } = [];
    internal Dictionary<byte, long> MedicineBuffs { get; } = [];
    internal long PoisonResistanceUntil { get; set; }
    internal sealed record MedicineHeal(byte BuffId, int Amount, long Interval, long NextTick, int TicksLeft);

    internal const byte PoisonBuffId = 7;
    internal const int PoisonTickMs = 2000;
    internal const int PoisonTicks = 6;

    internal int ResistPoison(int damage, long now)
    {
        var reduced = damage * (100 - AtLevel(PoisonPierceChance, PoisonPierceLevel)) / 100;
        return PoisonResistanceUntil > now ? reduced * 70 / 100 : reduced;
    }
    internal int OverreactionBonusHealth { get; set; }
    internal long OverreactionUntil { get; set; }
    internal int ConductionLevel { get; set; }
    internal long ConductionUntil { get; set; }
    internal long NextRecoveryAt { get; set; }
    internal int PetSkillLevel { get; set; }
    internal int PetHealTicksLeft { get; set; }
    internal long NextPetHealAt { get; set; }
    internal long PetHealReadyAt { get; set; }

    internal static int ResolveOverreactionBonus(int baseMaxHealth, int level) =>
        (int)Math.Clamp((baseMaxHealth * (long)AtLevel(OverreactionHealthPercent, level) + 50) / 100,
            0L, Math.Max(0, ushort.MaxValue - baseMaxHealth));

    internal int ResolveLifeDrain(int damage) => (int)((long)damage * AtLevel(LifeDrainPercent, LifeDrainLevel) / 100);
    internal int ResolveConductionHeal(int cost) => (int)((long)cost * AtLevel(ConductionHealPercent, ConductionLevel) / 100);
    internal int ModifyHealing(int amount, long now) => ConductionUntil > now
        ? (int)((long)amount * (100 + AtLevel(ConductionIncomingHealPercent, ConductionLevel)) / 100)
        : amount;
    internal int ShieldHealth { get; private set; }
    internal int ShieldMaxHealth { get; private set; }
    internal long ShieldUntil { get; private set; }

    internal static int ResolveShieldHealth(int casterMaxHealth, int level) =>
        Math.Max(1, (int)MathF.Round(casterMaxHealth * AtLevel(ShieldPercent, level) / 100f));

    internal static int ResolvePerseveranceHealing(int level) => AtLevel(PerseveranceHealing, level);

    internal static (float RateBonus, float SpreadPenalty) MachineGunBonuses(int level) =>
        (AtLevel(MachineGunRateBonus, level), AtLevel(MachineGunSpreadPenalty, level));

    internal static (float Interval, float Spread) TuneMachineGun(float interval, float spread, int level)
    {
        var (rateBonus, spreadPenalty) = MachineGunBonuses(level);
        return (interval / (1 + rateBonus), spread * (1 + spreadPenalty));
    }

    internal int ApplyCritical(int damage, float rate, float multiplier, double roll, byte weaponSubtype)
    {
        var fatalShotLevel = weaponSubtype == 2 ? FatalShotLevel : 0;
        rate = Math.Clamp(rate + AtLevel(CriticalRateBonus, fatalShotLevel), 0f, 1f);
        if (roll >= rate) return damage;

        multiplier = Math.Clamp(multiplier + AtLevel(CriticalDamageBonus, fatalShotLevel), 1f, 10f);
        return Math.Max(1, (int)MathF.Round(damage * multiplier, MidpointRounding.AwayFromZero));
    }

    internal void ApplyShield(int amount, long now)
    {
        if (ShieldUntil > now && ShieldHealth > amount) return;
        ShieldHealth = amount;
        ShieldMaxHealth = amount;
        ShieldUntil = now + 10_000;
    }

    internal int Mitigate(int damage, long now)
    {
        var reduction = AtLevel(PerseverancePercent, PerseveranceLevel);
        damage = Math.Max(1, (int)((long)damage * (100 - reduction) / 100));
        return AbsorbWithShield(damage, now);
    }

    internal int AbsorbWithShield(int damage, long now)
    {
        if (ShieldUntil <= now || ShieldHealth <= 0) return damage;

        var absorbed = Math.Min(damage, ShieldHealth);
        ShieldHealth -= absorbed;
        return damage - absorbed;
    }

    internal void ClearShield()
    {
        ShieldHealth = 0;
        ShieldMaxHealth = 0;
        ShieldUntil = 0;
    }

    internal void ResetForRespawn()
    {
        ClearLifeEffects();
        foreach (var resource in MedicineReadyAt.Keys)
            if (BattleMedicine.Find(resource)?.IsFood == true) MedicineReadyAt.Remove(resource);
    }

    internal void ClearLifeEffects()
    {
        ClearShield();
        ConductionUntil = 0;
        OverreactionBonusHealth = 0;
        OverreactionUntil = 0;
        NextRecoveryAt = 0;
        PetHealTicksLeft = 0;
        NextPetHealAt = 0;
        PetHealReadyAt = 0;
        Poison = null;
        LifePuppet = null;
        PoisonResistanceUntil = 0;
        MedicineHeals.Clear();
        MedicineBuffs.Clear();
        _storedDamage = 0;
    }

    private static T AtLevel<T>(T[] values, int level) where T : struct =>
        level <= 0 ? default : values[Math.Min(level, values.Length) - 1];
}
