using System.Globalization;
using AvatarStar.Server.Utilities;
using Serilog;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private PlayerStore.PlayerState? _onlinePrizePlayer;

    private void StartOnlinePrizeSession(PlayerStore.PlayerState player)
    {
        if (ReferenceEquals(_onlinePrizePlayer, player)) return;
        StopOnlinePrizeSession();
        _onlinePrizePlayer = player;
        player.BeginOnlinePrizeSession(DateTimeOffset.UtcNow);
    }

    private void StopOnlinePrizeSession()
    {
        _onlinePrizePlayer?.EndOnlinePrizeSession(DateTimeOffset.UtcNow);
        _onlinePrizePlayer = null;
    }

    private PlayerStore.PlayerState? GetOnlinePrizePlayer()
    {
        if (!_accountDataLoaded || _onlinePrizePlayer?.Character.Id != _activeRoleId ||
            !_playerStore.OwnsCharacter(_accountId, _activeRoleId)) return null;
        var player = _playerStore.GetOrCreate((int)_activeRoleId);
        StartOnlinePrizeSession(player);
        return player;
    }

    internal static (int Seconds, bool Claimed) GetOnlinePrizeClientTime(OnlinePrizeProgress progress)
    {
        var claimed = Math.Clamp(progress.ClaimedTiers, 0, OnlinePrize.Thresholds.Count);
        var previous = claimed == 0 ? 0 : OnlinePrize.Thresholds[claimed - 1];
        var next = claimed >= OnlinePrize.Thresholds.Count ? previous : OnlinePrize.Thresholds[claimed];
        // The lobby Lua only recognizes the current interval and exact boundaries.
        // Leave the first unclaimed tier ready if the player stayed online past it.
        var seconds = (int)Math.Clamp(progress.OnlineMilliseconds / 1000, previous, next);
        return (seconds, claimed > 0 && seconds == previous);
    }

    internal static string BuildOnlinePrizeLua(OnlinePrizeProgress progress)
    {
        var currentTier = progress.ClaimedTiers + 1;
        var items = Enumerable.Range(1, OnlinePrize.Thresholds.Count).Select(tier =>
            "{[\"prizeLevel\"]=" + tier + (tier == currentTier ?
                "," + OnlinePrizeCurrencyEntry(1, 1, OnlinePrize.Gold) + "," + OnlinePrizeCurrencyEntry(2, 2, OnlinePrize.Coins)
                : string.Empty) + "}");
        return $"currentPrizeLevel={currentTier}\nprizeList={{{string.Join(',', items)}}}";
    }

    private static string OnlinePrizeCurrencyEntry(int slot, int currency, int amount) =>
        $"[{slot}]={{[\"type\"]=7,[\"itemId\"]=\"{currency}\",[\"quantity\"]={amount},[\"grade\"]=1,[\"unitType\"]=3}}";

    private async Task HandleOnlinePrizeClaimAsync(PacketWriter writer)
    {
        if (!_accountDataLoaded || _accountId <= 0)
        {
            writer.WriteString("error=" + LuaEscape(OnlinePrize.NotReady));
            await SendAsync(writer);
            return;
        }

        var accountLock = _gameDataRepository.GetAccountLock(_accountId);
        PlayerStore.PlayerState? paid = null;
        await accountLock.WaitAsync();
        try
        {
            var player = GetOnlinePrizePlayer();
            var now = DateTimeOffset.UtcNow;
            var error = OnlinePrize.NotReady;
            if (player is not null && player.TryClaimOnlinePrize(now, out var tier, out error))
            {
                try
                {
                    await _gameDataRepository.SaveAccountAsync(_accountId, _playerStore.CreateSnapshot(_accountId));
                }
                catch (Exception ex)
                {
                    player.RollbackOnlinePrize(now, tier);
                    Log.Error(ex, "Failed to save online prize for role {RoleId}, tier {Tier}", player.Character.Id, tier);
                    writer.WriteString("error=" + LuaEscape(OnlinePrize.NotReady));
                    await SendAsync(writer);
                    return;
                }

                var progress = player.GetOnlinePrizeSnapshot(DateTimeOffset.UtcNow);
                var remaining = tier < OnlinePrize.Thresholds.Count
                    ? Math.Max(0, OnlinePrize.Thresholds[tier] - progress.OnlineMilliseconds / 1000)
                    : 0;
                writer.WriteString(string.Create(CultureInfo.InvariantCulture,
                    $"error=nil prizeLevel={tier} gp={OnlinePrize.Gold} exp={OnlinePrize.Experience} tk={OnlinePrize.Coins} tb=0 nextPrizeSeconds={remaining}"));
                paid = player;
            }
            else
            {
                writer.WriteString("error=" + LuaEscape(error));
            }
        }
        finally
        {
            accountLock.Release();
        }

        await SendAsync(writer);
        if (paid is not null) await SendPlayerWalletUpdateAsync(paid);
    }
}
