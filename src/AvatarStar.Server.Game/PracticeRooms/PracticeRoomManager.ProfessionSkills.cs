using System.Numerics;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    internal readonly record struct GameStatusEffect(byte SourceUid, byte TargetUid, byte BuffId, bool Open, float? Seconds = null);
    internal readonly record struct GameRecoveryEffect(byte SourceUid, byte TargetUid, byte BuffId, int Health, bool Periodic = false);

    private static void ApplyProfessionWeaponPoisonNoLock(GamePlayerRuntime source, GamePlayerRuntime target,
        GameDamageHitRule weapon, int roll, SamuraiCombatBatch batch, long now)
    {
        // Gas Bomb is bound to the grenade launcher (subtype 14). Hand grenades are subtype 10.
        var damage = source.Profession.RollPoison(weapon.Knife, weapon.WeaponSubtype == 14, roll);
        if (damage <= 0 || target.Profession.ResistPoison(damage, now) <= 0) return;

        var current = target.Profession.Poison;
        target.Profession.Poison = new(source.Uid, source.CharacterId, damage,
            current?.NextTick ?? now + ProfessionCombatState.PoisonTickMs, ProfessionCombatState.PoisonTicks);
        if (current is null)
            batch.StatusEffects.Add(new(target.Uid, target.Uid, ProfessionCombatState.PoisonBuffId, true));
    }

    private static void ApplyLifePuppetNoLock(GamePlayerRuntime source, GamePlayerRuntime target, int roll,
        SamuraiCombatBatch batch, long now)
    {
        var recoveryPercent = source.Profession.RollLifePuppet(roll);
        if (recoveryPercent == 0) return;

        target.Profession.LifePuppet = new(source.Uid, source.CharacterId, recoveryPercent,
            now + ProfessionCombatState.LifePuppetSeconds * 1000);
        batch.StatusEffects.Add(new(source.Uid, target.Uid, ProfessionCombatState.LifePuppetBuffId, true,
            ProfessionCombatState.LifePuppetSeconds));
    }

    private static void ClearLifePuppetNoLock(GamePlayerRuntime target, SamuraiCombatBatch batch)
    {
        if (target.Profession.LifePuppet is null) return;
        target.Profession.LifePuppet = null;
        batch.StatusEffects.Add(new(target.Uid, target.Uid, ProfessionCombatState.LifePuppetBuffId, false));
    }

    private static void ClearProfessionPoisonNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch)
    {
        if (player.Profession.Poison is null) return;
        player.Profession.Poison = null;
        batch.StatusEffects.Add(new(player.Uid, player.Uid, ProfessionCombatState.PoisonBuffId, false));
    }

    private static void CloseProfessionShieldNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch, long now)
    {
        player.Profession.ClearShield();
        batch.Healing.Add(new(player.Uid, 0, CaptureGameActorVitals(player, now)));
        batch.StatusEffects.Add(new(player.Uid, player.Uid, 8, false, 0f));
    }

    private static void ClearProfessionLifeEffectsNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch)
    {
        ClearProfessionPoisonNoLock(player, batch);
        ClearLifePuppetNoLock(player, batch);
        foreach (var buffId in player.Profession.MedicineBuffs.Keys)
            batch.StatusEffects.Add(new(player.Uid, player.Uid, buffId, false, 0f));
        if (player.Profession.ShieldUntil != 0)
            batch.StatusEffects.Add(new(player.Uid, player.Uid, 8, false, 0f));
        if (player.Profession.ConductionUntil != 0)
            batch.StatusEffects.Add(new(player.Uid, player.Uid, 60, false, 0f));
        if (player.Profession.OverreactionUntil != 0)
        {
            batch.StatusEffects.Add(new(player.Uid, player.Uid, 67, false, 0f));
            batch.StatusEffects.Add(new(player.Uid, player.Uid, 68, false, 0f));
            batch.StatusEffects.Add(new(player.Uid, player.Uid, 73, false, 0f));
        }
        player.Profession.ClearLifeEffects();
    }

    internal void ConfigureBattlePlayer(int roomId, byte uid, byte team, PlayerStore.PlayerState? state)
    {
        lock (_lock)
        {
            // A stale spawn or a mismatched character must not overwrite this actor's stats.
            if (state is null || !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.TryGetValue(uid, out var actor) || actor.CharacterId != state.Character.Id) return;

            // Readiness messages also refresh stats. Only a real respawn revives an initialized actor.
            UpdateGamePlayerState(roomId, uid, team, state.GetBattleMaxHealth(), reviveIfDead: false);
            ConfigureSamurai(roomId, uid, state);
            ConfigureProfessionSkills(roomId, uid, state);
        }
    }

    internal void ConfigureProfessionSkills(int roomId, byte uid, PlayerStore.PlayerState? state)
    {
        lock (_lock)
        {
            if (state is null || !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.TryGetValue(uid, out var actor) || actor.CharacterId != state.Character.Id) return;

            var attributes = state.GetEquippedAttributeTotals();
            var occupation = state.Character.Occupation;
            actor.CombatAttributesInitialized = true;
            actor.Boss.SkillId = state.ActiveBossSkillId;
            actor.Armor = (float)Math.Clamp(attributes.GetValueOrDefault("armor"), 0d, int.MaxValue);
            actor.ArmorPenetration = (float)Math.Clamp(attributes.GetValueOrDefault("arp"), 0d, int.MaxValue);
            actor.CureQuantity = attributes.GetValueOrDefault("cureQuantity");
            actor.PassiveRecoveryAmount = PlayerStore.PassiveRecoveryAmount(attributes.GetValueOrDefault("recoveryCapacity"));
            actor.Profession.PerseveranceLevel = occupation == 1 ? state.GetSkillLevel(7) : 0;
            actor.Profession.DamageConverterLevel = occupation == 1 ? state.GetSkillLevel(12) : 0;
            actor.Profession.FatalShotLevel = occupation == 2 ? state.GetSkillLevel(5) : 0;
            actor.Profession.ConductionLevel = occupation == 3 ? state.GetSkillLevel(38) : 0;
            actor.Profession.LifeDrainLevel = occupation == 3 ? state.GetSkillLevel(39) : 0;
            actor.Profession.PoisonPierceLevel = occupation == 2 ? state.GetSkillLevel(8) : 0;
            actor.Profession.GasBombLevel = occupation == 3 ? state.GetSkillLevel(41) : 0;
            actor.Profession.PetSkillLevel = state.GetEquippedPet()?.SkillLevel ?? 0;
        }
    }

    internal (byte Uid, GameActorVitals Vitals)[] ApplyProfessionShield(int roomId, byte casterUid, int level, float radius)
    {
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.Scores.Result is not null ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.TryGetValue(casterUid, out var caster) || caster.CurrentHealth <= 0) return [];

            var team = ResolveGamePlayerTeamId(room, caster);
            if (team == GameTeamSpectator) return [];
            var amount = ProfessionCombatState.ResolveShieldHealth(caster.MaxHealth, level);
            var now = Environment.TickCount64;
            caster.Profession.ApplyShield(amount, now);
            var grants = new List<(byte Uid, GameActorVitals Vitals)> { (casterUid, CaptureGameActorVitals(caster, now)) };
            if (!TryResolveProximityWorldPosition(caster, false, out var origin)) return grants.ToArray();

            foreach (var ally in players.Values)
            {
                if (ally.Uid != casterUid && ally.CurrentHealth > 0 && IsSameGameTeam(team, ResolveGamePlayerTeamId(room, ally)) &&
                    TryResolveProximityWorldPosition(ally, false, out var position) &&
                    DistanceSquared(origin.X, origin.Y, origin.Z, position.X, position.Y, position.Z) <= radius * radius)
                {
                    ally.Profession.ApplyShield(amount, now);
                    grants.Add((ally.Uid, CaptureGameActorVitals(ally, now)));
                }
            }
            return grants.ToArray();
        }
    }

    internal async Task BroadcastProfessionShieldAsync(int roomId, PracticeRoomChannelProtocol source, byte casterUid,
        byte slot, int level, (byte Uid, GameActorVitals Vitals)[] grants)
    {
        PracticeRoomChannelProtocol[] targets;
        lock (_lock)
        {
            if (!_gameChannelsByRoomId.TryGetValue(roomId, out var channels) ||
                !channels.TryGetValue(source, out var sourceUid) || sourceUid != casterUid) return;
            targets = channels.Keys.ToArray();
        }

        StartProfessionEffectLoopIfNeeded(roomId);
        foreach (var target in targets)
        {
            try
            {
                foreach (var (uid, vitals) in grants)
                {
                    // The shield bar arrives before its timed effect for each recipient (9511 #239–244).
                    await target.SendGameActorVitalsAsync(uid, vitals);
                    if (target == source && uid == casterUid)
                        await target.SendPacket162SkillEffectOpenAsync(1, slot, 8, level, "profession-shield");
                    else
                        await target.SendProfessionShieldEffectAsync(casterUid, uid, vitals.ShieldSeconds);
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Failed to synchronize profession shield in room {RoomId}", roomId);
                UnregisterGameChannel(roomId, target, out _);
            }
        }
    }

    internal async Task BroadcastProfessionHasteAsync(int roomId, PracticeRoomChannelProtocol source, byte casterUid,
        byte slot, int level, float radius)
    {
        PracticeRoomChannelProtocol[] channels;
        byte[] recipients;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.Scores.Result is not null ||
                !_gameChannelsByRoomId.TryGetValue(roomId, out var byChannel) ||
                !byChannel.TryGetValue(source, out var sourceUid) || sourceUid != casterUid ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.TryGetValue(casterUid, out var caster) || caster.CurrentHealth <= 0) return;

            var team = ResolveGamePlayerTeamId(room, caster);
            if (team == GameTeamSpectator) return;
            var hasOrigin = TryResolveProximityWorldPosition(caster, false, out var origin);
            recipients = players.Values.Where(player => player == caster || (hasOrigin && player.CurrentHealth > 0 &&
                    IsSameGameTeam(team, ResolveGamePlayerTeamId(room, player)) &&
                    TryResolveProximityWorldPosition(player, false, out var position) &&
                    DistanceSquared(origin.X, origin.Y, origin.Z, position.X, position.Y, position.Z) <= radius * radius))
                .Select(player => player.Uid).Order().ToArray();
            channels = byChannel.Keys.ToArray();
        }

        foreach (var channel in channels)
        {
            try
            {
                if (channel != source)
                    await channel.SendPacket160GameSkillActivateAsync(casterUid, slot, "haste-peer", hasSlotEffect: false, relay: true);
                foreach (var recipient in recipients)
                    await channel.SendProfessionHasteAsync(casterUid, recipient, slot, level, channel == source && recipient == casterUid);
            }
            catch
            {
                UnregisterGameChannel(roomId, channel, out _);
            }
        }
    }

    internal async Task ApplyProfessionOverreactionAsync(int roomId, PracticeRoomChannelProtocol source, byte casterUid, byte slot, int skillLevel)
    {
        PracticeRoomChannelProtocol[] channels;
        GameActorVitals vitals;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.Scores.Result is not null ||
                !_gameChannelsByRoomId.TryGetValue(roomId, out var byChannel) ||
                !byChannel.TryGetValue(source, out var sourceUid) || sourceUid != casterUid ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.TryGetValue(casterUid, out var caster) || caster.CurrentHealth <= 0) return;

            var now = Environment.TickCount64;
            var previousMaxHealth = caster.MaxHealth;
            caster.Profession.OverreactionBonusHealth = ProfessionCombatState.ResolveOverreactionBonus(caster.BaseMaxHealth, skillLevel);
            caster.Profession.OverreactionUntil = now + 8_000;
            caster.CurrentHealth = Math.Min(caster.MaxHealth, caster.CurrentHealth + caster.MaxHealth - previousMaxHealth);
            vitals = CaptureGameActorVitals(caster, now);
            channels = byChannel.Keys.ToArray();
        }

        foreach (var channel in channels)
        {
            try
            {
                if (channel != source)
                    await channel.SendPacket160GameSkillActivateAsync(casterUid, slot, "overreaction-peer", hasSlotEffect: false, relay: true);
                await channel.SendProfessionOverreactionAsync(casterUid, vitals, active: true);
            }
            catch
            {
                UnregisterGameChannel(roomId, channel, out _);
            }
        }
        StartProfessionEffectLoopIfNeeded(roomId);
    }

    private readonly HashSet<(int RoomId, long Generation)> _professionEffectLoops = [];

    internal SamuraiCombatBatch? ApplyLifeConduction(int roomId, byte casterUid, float radius)
    {
        var batch = new SamuraiCombatBatch();
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.Scores.Result is not null ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) || !players.TryGetValue(casterUid, out var caster) ||
                caster.Profession.ConductionLevel <= 0 || !TryResolveProximityWorldPosition(caster, false, out var origin)) return null;

            var cost = Math.Max(1, caster.MaxHealth / 10);
            var team = ResolveGamePlayerTeamId(room, caster);
            if (caster.CurrentHealth <= cost || team == GameTeamSpectator) return null;

            var ally = players.Values.Where(player => player != caster && player.CurrentHealth > 0 && player.CurrentHealth < player.MaxHealth &&
                    IsSameGameTeam(team, ResolveGamePlayerTeamId(room, player)) &&
                    TryResolveProximityWorldPosition(player, false, out var pos) &&
                    DistanceSquared(origin.X, origin.Y, origin.Z, pos.X, pos.Y, pos.Z) <= radius * radius)
                .OrderBy(player => player.CurrentHealth).ThenBy(player => player.Uid).FirstOrDefault();
            if (ally is null) return null;

            var now = Environment.TickCount64;
            batch.Generation = room.Scores.Generation;
            caster.CurrentHealth -= cost;
            UpdateBossHealthNoLock(caster, batch, now);
            caster.Profession.ConductionUntil = now + 10_000;
            batch.Healing.Add(new(casterUid, -cost, CaptureGameActorVitals(caster, now)));
            ApplyProfessionHealingNoLock(caster, ally, caster.Profession.ResolveConductionHeal(cost), batch, now);
            if (batch.Healing.Count > 1)
                batch.RecoveryEffects.Add(new(casterUid, ally.Uid, 62, ally.CurrentHealth));
        }

        return batch;
    }

    private static void ApplyProfessionHealingNoLock(GamePlayerRuntime healer, GamePlayerRuntime target, int amount,
        SamuraiCombatBatch batch, long now, bool passiveRecovery = false)
    {
        if (amount <= 0 || target.CurrentHealth <= 0 || target.CurrentHealth >= target.MaxHealth) return;

        var previous = target.CurrentHealth;
        var outgoingHeal = passiveRecovery ? amount : ApplyBossHealingBonus(healer,
            PlayerStore.ScaleOutgoingHealing(amount, healer.CureQuantity), now);
        var effectiveHeal = target.Profession.ModifyHealing(outgoingHeal, now);
        target.CurrentHealth = previous + Math.Clamp(effectiveHeal, 0, target.MaxHealth - previous);
        if (target.CurrentHealth == target.MaxHealth) target.NextPassiveRecoveryAt = 0;
        UpdateBossHealthNoLock(target, batch, now);
        batch.Healing.Add(new(target.Uid, target.CurrentHealth - previous, CaptureGameActorVitals(target, now)));
    }

    private void StartProfessionEffectLoopIfNeeded(int roomId)
    {
        (int RoomId, long Generation) key;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out var room) || room.Scores.Result is not null ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                !players.Values.Any(player => HasPendingProfessionEffects(player))) return;

            key = (roomId, room.Scores.Generation);
            if (!_professionEffectLoops.Add(key)) return;
        }

        _ = RunProfessionEffectLoopAsync(key);
    }

    private static bool HasPendingProfessionEffects(GamePlayerRuntime player) =>
        player.CurrentHealth > 0 && (player.Profession.NextRecoveryAt > 0 || player.Profession.Poison is not null ||
            player.Profession.OverreactionUntil > 0 ||
            player.Profession.CanReleaseStoredDamage(player.MaxHealth) || HasPendingPetHealing(player) || HasPendingBossEffects(player) ||
            player.Profession.MedicineHeals.Count > 0 || player.Profession.MedicineBuffs.Count > 0 ||
            player.Profession.ShieldUntil != 0 || player.Profession.ConductionUntil != 0 || player.Profession.LifePuppet is not null ||
            (player.PassiveRecoveryAmount > 0 && player.CurrentHealth < player.MaxHealth));

    private static bool HasPendingPetHealing(GamePlayerRuntime player) => player.Profession.PetSkillLevel > 0 &&
        (player.Profession.PetHealTicksLeft > 0 || player.CurrentHealth <= player.MaxHealth / 2);

    private static void UpdatePetHealingNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch, long now)
    {
        if (player.CurrentHealth <= 0 || !HasPendingPetHealing(player)) return;

        var effect = player.Profession;
        if (effect.PetHealTicksLeft == 0)
        {
            if (now < effect.PetHealReadyAt) return;
            effect.PetHealTicksLeft = PlayerStore.PlayerState.PetHealTicks;
            effect.NextPetHealAt = now + PlayerStore.PlayerState.PetHealIntervalMs;
            effect.PetHealReadyAt = now + PlayerStore.PlayerState.PetHealCooldownMs;
            return;
        }
        if (now < effect.NextPetHealAt) return;

        effect.PetHealTicksLeft--;
        effect.NextPetHealAt = now + PlayerStore.PlayerState.PetHealIntervalMs;
        ApplyProfessionHealingNoLock(player, player, PlayerStore.PlayerState.PetHealAmount(effect.PetSkillLevel), batch, now);
    }

    private static void TryReleaseStoredDamageNoLock(PracticeRoomSession room, Dictionary<byte, GamePlayerRuntime> players,
        GamePlayerRuntime actor, SamuraiCombatBatch batch, long now)
    {
        if (actor.CurrentHealth <= 0 || !actor.Profession.CanReleaseStoredDamage(actor.MaxHealth) ||
            !TryResolveProximityWorldPosition(actor, false, out var position)) return;

        var origin = new Vector3(position.X, position.Y, position.Z);
        var enemies = FindProfessionEnemies(room, players, actor, origin, 8f);
        if (!enemies.Any(enemy => Vector3.DistanceSquared(enemy.Position, origin) <= 9f)) return;

        var damage = actor.Profession.ReleaseStoredDamage(actor.MaxHealth);
        foreach (var (enemy, _) in enemies)
        {
            ApplyCombatDamageNoLock(room, actor, enemy, damage, false, null, batch, now, players);
            if (room.Scores.Result is not null) break;
        }
    }

    private async Task RunProfessionEffectLoopAsync((int RoomId, long Generation) key)
    {
        while (true)
        {
            await Task.Delay(250);
            var batch = new SamuraiCombatBatch { Generation = key.Generation };
            lock (_lock)
            {
                if (!_roomsById.TryGetValue(key.RoomId, out var room) || room.Scores.Generation != key.Generation ||
                    room.RoomState != 2 || room.Scores.Result is not null ||
                    !_gamePlayersByRoomId.TryGetValue(key.RoomId, out var players) ||
                    !players.Values.Any(player => HasPendingProfessionEffects(player)))
                {
                    _professionEffectLoops.Remove(key);
                    return;
                }

                var now = Environment.TickCount64;
                foreach (var player in players.Values)
                {
                    if (player.Profession.OverreactionUntil != 0 && player.Profession.OverreactionUntil <= now)
                    {
                        player.Profession.OverreactionUntil = 0;
                        player.Profession.OverreactionBonusHealth = 0;
                        player.CurrentHealth = Math.Min(player.CurrentHealth, player.MaxHealth);
                        UpdateBossHealthNoLock(player, batch, now);
                        batch.OverreactionExpired.Add((player.Uid, CaptureGameActorVitals(player, now)));
                    }

                    if (player.Profession.ShieldUntil != 0 && player.Profession.ShieldUntil <= now)
                        CloseProfessionShieldNoLock(player, batch, now);
                    if (player.Profession.ConductionUntil != 0 && player.Profession.ConductionUntil <= now)
                    {
                        player.Profession.ConductionUntil = 0;
                        batch.StatusEffects.Add(new(player.Uid, player.Uid, 60, false, 0f));
                    }
                    if (player.Profession.LifePuppet is { } puppet && (puppet.EndsAt <= now ||
                        !players.TryGetValue(puppet.SourceUid, out var puppetSource) || puppetSource.CharacterId != puppet.SourceCharacterId ||
                        !IsEnemyTeam(ResolveGamePlayerTeamId(room, puppetSource), ResolveGamePlayerTeamId(room, player))))
                        ClearLifePuppetNoLock(player, batch);
                    if (player.Profession.Poison is { } poison && poison.NextTick <= now)
                    {
                        if (player.CurrentHealth <= 0 || !players.TryGetValue(poison.SourceUid, out var source) ||
                            source.CharacterId != poison.SourceCharacterId ||
                            !IsEnemyTeam(ResolveGamePlayerTeamId(room, source), ResolveGamePlayerTeamId(room, player)))
                        {
                            ClearProfessionPoisonNoLock(player, batch);
                        }
                        else
                        {
                            if (poison.TicksLeft <= 1) ClearProfessionPoisonNoLock(player, batch);
                            else player.Profession.Poison = poison with { NextTick = now + ProfessionCombatState.PoisonTickMs, TicksLeft = poison.TicksLeft - 1 };
                            var damage = player.Profession.ResistPoison(poison.Damage, now);
                            if (damage > 0) ApplyCombatDamageNoLock(room, source, player, damage, false, null, batch, now, players);
                            if (room.Scores.Result is not null) break;
                        }
                    }

                    TickBossEffectsNoLock(room, players, player, batch, now);
                    if (room.Scores.Result is not null) break;
                    TryReleaseStoredDamageNoLock(room, players, player, batch, now);
                    if (room.Scores.Result is not null) break;

                    TickPassiveRecoveryNoLock(player, batch, now);
                    TickBattleMedicineNoLock(player, batch, now);
                    UpdatePetHealingNoLock(player, batch, now);
                    if (player.Profession.NextRecoveryAt == 0 || player.Profession.NextRecoveryAt > now) continue;
                    if (player.Profession.PerseveranceLevel > 0 && player.CurrentHealth > 0 && player.CurrentHealth * 2 < player.MaxHealth)
                        ApplyProfessionHealingNoLock(player, player, ProfessionCombatState.ResolvePerseveranceHealing(player.Profession.PerseveranceLevel), batch, now);
                    player.Profession.NextRecoveryAt = player.CurrentHealth > 0 && player.CurrentHealth * 2 < player.MaxHealth &&
                        player.Profession.PerseveranceLevel > 0 ? now + 2000 : 0;
                }
            }

            if (batch.Healing.Count > 0 || batch.Damage.Count > 0 || batch.BossBuffs.Count > 0 ||
                batch.StatusEffects.Count > 0 || batch.RecoveryEffects.Count > 0 || batch.OverreactionExpired.Count > 0)
                await BroadcastSamuraiCombatAsync(key.RoomId, batch);
        }
    }

    private static void TickPassiveRecoveryNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch, long now)
    {
        if (player.PassiveRecoveryAmount <= 0 || player.CurrentHealth <= 0 || player.CurrentHealth >= player.MaxHealth)
        {
            player.NextPassiveRecoveryAt = 0;
            return;
        }
        if (player.NextPassiveRecoveryAt == 0) player.NextPassiveRecoveryAt = now + 5000;
        if (now < player.NextPassiveRecoveryAt) return;

        player.NextPassiveRecoveryAt = now + 5000;
        ApplyProfessionHealingNoLock(player, player, player.PassiveRecoveryAmount, batch, now, passiveRecovery: true);
    }

    private static readonly int[] TrapDamage = [450, 500, 560, 630, 700];

    internal async Task RunProfessionTrapAsync(int roomId, byte casterUid, int level, PlacedProfessionDevice device)
    {
        if (level <= 0) return;
        var deadline = Environment.TickCount64 + 180_000;
        PracticeRoomSession initialRoom;
        GamePlayerRuntime initialCaster;
        long generation;
        lock (_lock)
        {
            if (!_roomsById.TryGetValue(roomId, out initialRoom!) ||
                !_gamePlayersByRoomId.TryGetValue(roomId, out var players) || !players.TryGetValue(casterUid, out initialCaster!)) return;
            generation = initialRoom.Scores.Generation;
        }

        await Task.WhenAll(Task.Delay(1500), device.WaitForLandingAsync());
        while (Environment.TickCount64 < deadline)
        {
            await Task.Delay(100);
            var batch = new SamuraiCombatBatch { Generation = generation };
            lock (_lock)
            {
                if (!_roomsById.TryGetValue(roomId, out var room) || room != initialRoom || room.Scores.Generation != generation ||
                    room.RoomState != 2 || room.Scores.Result is not null ||
                    !_gamePlayersByRoomId.TryGetValue(roomId, out var players) ||
                    !players.TryGetValue(casterUid, out var caster) || caster != initialCaster) return;

                var position = device.Position;
                var targets = FindProfessionEnemies(room, players, caster, position, 8f);
                if (!targets.Any(target => Vector3.DistanceSquared(position, target.Position) <= 9f)) continue;

                var baseDamage = TrapDamage[Math.Min(level, TrapDamage.Length) - 1];
                foreach (var (target, targetPosition) in targets)
                {
                    var scale = Math.Clamp(1f - Vector3.Distance(position, targetPosition) / 8f, 0f, 1f);
                    var damage = Math.Max(1, (int)MathF.Round(baseDamage * scale));
                    ApplyCombatDamageNoLock(room, caster, target, damage, false, null, batch, Environment.TickCount64, players);
                    if (room.Scores.Result is not null) break;
                }
            }

            await BroadcastSamuraiCombatAsync(roomId, batch);
            return;
        }
    }

    private static List<(GamePlayerRuntime Player, Vector3 Position)> FindProfessionEnemies(
        PracticeRoomSession room, Dictionary<byte, GamePlayerRuntime> players, GamePlayerRuntime caster, Vector3 origin, float radius)
    {
        var result = new List<(GamePlayerRuntime, Vector3)>();
        var team = ResolveGamePlayerTeamId(room, caster);
        foreach (var player in players.Values)
        {
            if (player == caster || player.CurrentHealth <= 0 || !IsEnemyTeam(team, ResolveGamePlayerTeamId(room, player)) ||
                !TryResolveProximityWorldPosition(player, false, out var position) ||
                DistanceSquared(position.X, position.Y, position.Z, origin.X, origin.Y, origin.Z) > radius * radius) continue;
            result.Add((player, new Vector3(position.X, position.Y, position.Z)));
        }
        return result;
    }

    internal bool CanCastProfessionSkill(int roomId, byte uid)
    {
        lock (_lock)
        {
            return _roomsById.TryGetValue(roomId, out var room) && room.RoomState == 2 && room.Scores.Result is null &&
                _gamePlayersByRoomId.TryGetValue(roomId, out var players) && players.TryGetValue(uid, out var actor) &&
                actor.CurrentHealth > 0 && ResolveGamePlayerTeamId(room, actor) != GameTeamSpectator;
        }
    }
}
