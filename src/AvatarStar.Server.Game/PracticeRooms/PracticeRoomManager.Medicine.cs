namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomManager
{
    internal bool TryApplyBattleMedicine(PracticeRoomSession room, PracticeRoomChannelProtocol source, byte uid,
        PlayerStore.PlayerState player, PlayerStore.PlayerState.GameLoadoutItem item, BattleMedicine medicine,
        out SamuraiCombatBatch batch, out GameClient? lobbyClient, out long remaining)
    {
        batch = new SamuraiCombatBatch();
        lobbyClient = null;
        remaining = 0;
        lock (_lock)
        {
            if (!ReferenceEquals(_roomsById.GetValueOrDefault(room.RoomId), room) || room.RoomState != 2 || room.Scores.Result is not null ||
                !_gameChannelsByRoomId.TryGetValue(room.RoomId, out var channels) || !channels.TryGetValue(source, out var channelUid) || channelUid != uid ||
                !_gamePlayersByRoomId.TryGetValue(room.RoomId, out var players) || !players.TryGetValue(uid, out var actor) ||
                actor.CharacterId != player.Character.Id || actor.CurrentHealth <= 0 || ResolveGamePlayerTeamId(room, actor) == GameTeamSpectator)
                return false;

            var now = Environment.TickCount64;
            var state = actor.Profession;
            if (state.MedicineReadyAt.TryGetValue(item.Resource, out var readyAt) && now < readyAt)
                return false;
            if (!player.TryConsumeBattleMedicine(item, out remaining)) return false;

            state.MedicineReadyAt[item.Resource] = now + medicine.CooldownSeconds * 1000L;
            batch.Generation = room.Scores.Generation;
            lobbyClient = _gameClientsByCharacterId.GetValueOrDefault(actor.CharacterId);
            if (medicine.ClearsPoison) ClearProfessionPoisonNoLock(actor, batch);
            if (medicine.DurationSeconds > 0)
            {
                state.MedicineBuffs[medicine.BuffId] = now + medicine.DurationSeconds * 1000L;
                batch.StatusEffects.Add(new(actor.Uid, actor.Uid, medicine.BuffId, true, medicine.DurationSeconds));
            }
            if (medicine.ResistsPoison) state.PoisonResistanceUntil = now + medicine.DurationSeconds * 1000L;
            if (medicine.TickSeconds > 0)
            {
                var interval = medicine.TickSeconds * 1000L;
                state.MedicineHeals.Add(new(medicine.BuffId, medicine.Heal, interval, now + interval, medicine.DurationSeconds / medicine.TickSeconds));
            }
            else
            {
                ApplyProfessionHealingNoLock(actor, actor, medicine.Heal, batch, now);
                if (medicine.Heal > 0)
                    batch.RecoveryEffects.Add(new(actor.Uid, actor.Uid, medicine.BuffId, actor.CurrentHealth));
            }
            return true;
        }
    }

    private static void TickBattleMedicineNoLock(GamePlayerRuntime player, SamuraiCombatBatch batch, long now)
    {
        if (player.CurrentHealth <= 0) return;
        var heals = player.Profession.MedicineHeals;
        for (var index = heals.Count - 1; index >= 0; index--)
        {
            var heal = heals[index];
            if (heal.NextTick > now) continue;
            ApplyProfessionHealingNoLock(player, player, heal.Amount, batch, now);
            batch.RecoveryEffects.Add(new(player.Uid, player.Uid, heal.BuffId, player.CurrentHealth, Periodic: true));
            if (heal.TicksLeft == 1) heals.RemoveAt(index);
            else heals[index] = heal with { NextTick = heal.NextTick + heal.Interval, TicksLeft = heal.TicksLeft - 1 };
        }

        foreach (var (buffId, endsAt) in player.Profession.MedicineBuffs)
        {
            if (endsAt > now) continue;
            player.Profession.MedicineBuffs.Remove(buffId);
            batch.StatusEffects.Add(new(player.Uid, player.Uid, buffId, false, 0f));
        }
        if (player.Profession.PoisonResistanceUntil <= now) player.Profession.PoisonResistanceUntil = 0;
    }
}
