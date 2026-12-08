using System.Text.Json;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;

internal static class OnlinePrizeTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var role = store.CreateCharacter(712, "Online prize", 0, config);
        role.EnsureStarterInventory();
        check((role.Gp, role.Mb, role.Tb, role.TotalExp) == (0, 0, 0, 0L) &&
              role.GetStorageResourceCount(3, "wim_steel") == 0 && role.GetStorageResourceCount(3, "intensify_luck") == 0,
            "new characters start with zero wallet, experience and refit materials");
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, new PracticeRoomManager(), role.Character.Id, 712);
        var detail = await lobby.Rpc("player_detail");
        var prize = await lobby.Rpc("player_ol_prize");
        check(detail.Contains("onlineEndTime = {180,900,1800}") && detail.Contains("timeOnline = 0") &&
              prize.Contains("currentPrizeLevel=1") && prize.Contains("[\"quantity\"]=500000") && prize.Contains("[\"quantity\"]=100000"),
            "the lobby wires the native reward button to all three thresholds and advertises the correct coins");
        check((await lobby.Rpc("player_ol_get_prize")).Contains(OnlinePrize.NotReady),
            "the reward RPC requires an authenticated character that entered the lobby");

        var today = DateTimeOffset.UtcNow.ToOffset(OnlinePrize.DayOffset);
        var start = new DateTimeOffset(today.Date.AddHours(12), OnlinePrize.DayOffset);
        role.BeginOnlinePrizeSession(start);
        role.BeginOnlinePrizeSession(start.AddMinutes(1));
        check(!role.TryClaimOnlinePrize(start.AddSeconds(179), out _, out _), "two sessions cannot make the reward accrue twice as fast");
        check(role.TryClaimOnlinePrize(start.AddMinutes(3), out var first, out _) && first == 1 &&
              (role.Gp, role.Mb, role.Tb, role.TotalExp) == (500000, 100000, 0, 99999L) &&
              !role.TryClaimOnlinePrize(start.AddMinutes(3), out _, out _), "first tier pays once at exactly three minutes");
        role.EndOnlinePrizeSession(start.AddMinutes(4));
        role.EndOnlinePrizeSession(start.AddMinutes(5));
        var saved = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(role.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(saved);
        restored.BeginOnlinePrizeSession(start.AddHours(1));
        check(!restored.TryClaimOnlinePrize(start.AddHours(1).AddSeconds(599), out _, out _) &&
              restored.TryClaimOnlinePrize(start.AddHours(1).AddMinutes(10), out var second, out _) && second == 2,
            "snapshot preserves five online minutes and the first claim without counting time disconnected");
        check(!restored.TryClaimOnlinePrize(start.AddHours(1).AddSeconds(1499), out _, out _) &&
              restored.TryClaimOnlinePrize(start.AddHours(1).AddMinutes(25), out var third, out _) && third == 3 &&
              !restored.TryClaimOnlinePrize(start.AddHours(2), out _, out var reason) && reason == OnlinePrize.Finished &&
              (restored.Gp, restored.Mb, restored.Tb, restored.TotalExp) == (1500000, 300000, 0, 299997L),
            "30-minute tier and daily claim cap grant the requested totals");
        var atMidnight = restored.GetOnlinePrizeSnapshot(start.AddHours(12).AddSeconds(2));
        check(atMidnight.ClaimedTiers == 0 && atMidnight.OnlineMilliseconds == 2000,
            "a session crossing midnight restarts its daily reward and counts only today's online time");
        check(GameClient.GetOnlinePrizeClientTime(new(ClaimedTiers: 1, OnlineMilliseconds: 1_800_000)) == (900, false) &&
              GameClient.GetOnlinePrizeClientTime(new(ClaimedTiers: 3, OnlineMilliseconds: 1_800_000)) == (1800, true),
            "the native lobby displays the earliest unclaimed tier and the completed state at the right boundaries");

        // Exercise a legacy snapshot and its round trip through the one-time migration.
        saved.StarterEconomyUpdated = false;
        saved.RewardFlags.Add("starter_refit_materials_v1");
        saved.Gp = 100_000_007;
        saved.Mb = 99_999_998;
        saved.Tb = 99_999_999;
        saved.Storages[3] = new() { [1] = new InventoryItem { Pid = "8000", Slot = 1, Type = 3, Resource = "wim_steel",
            Category = 108, UnitType = 1, Quantity = 1_000_004, Unit = 1_000_004 } };
        var migrated = PlayerStore.PlayerState.FromSnapshot(saved);
        var migratedAgain = PlayerStore.PlayerState.FromSnapshot(migrated.ToSnapshot());
        check((migratedAgain.Gp, migratedAgain.Mb, migratedAgain.Tb) == (8, 0, 0) &&
              migratedAgain.GetStorageResourceCount(3, "wim_steel") == 5,
            "legacy starting grants are deducted once and any excess over the starter allotment is preserved");
    }
}
