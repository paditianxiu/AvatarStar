using System.Reflection;
using System.Text.Json;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using Luaon.Linq;

internal static class DepotExpansionTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(77, "Depot tester", 0, config);
        var other = store.CreateCharacter(77, "Second depot", 0, config);
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, new PracticeRoomManager(), player.Character.Id, 77);
        typeof(GameClient).GetField("_accountDataLoaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(lobby.Client, true);

        var priceReply = Parse(await lobby.Rpc("storage_expand_price", ("t", "2")));
        var prices = (LTable)priceReply["price"];
        check(Number((LTable)prices[1], "price") == 1000 && Number((LTable)prices[2], "price") == 10 &&
              Number((LTable)prices[3], "currency") == 4, "the depot returns the three reference expansion prices");
        var initial = Parse(await lobby.Rpc("storage_storage_list", ("t", "2"), ("p", "17"), ("s", "24")));
        check(Number(initial, "pages") == 17 && Number(initial, "page") == 17, "an empty depot page remains selectable");
        var failed = await lobby.Rpc("storage_expand", ("t", "2"), ("c", "1"));
        check(failed.Contains("conditionkey_128") && failed.Contains("pageCount=17") && player.Gp == 0,
            "insufficient gold returns the current page count and leaves the wallet alone");
        player.Gp = 40_000;
        player.Mb = 10;
        player.Tb = 10;
        var diamond = Parse(player.ExpandDepot(2, out _));
        var ticket = Parse(player.ExpandDepot(4, out _));
        check(Number(diamond, "pageCount") == 18 && Number(ticket, "pageCount") == 19 &&
              player.Gp == 40_000 && player.Mb == 0 && player.Tb == 0, "each payment method charges only its own wallet balance");
        for (var i = 19; i < 49; i++) player.ExpandDepot(1, out _);
        await Task.WhenAll(Task.Run(() => player.ExpandDepot(1, out _)), Task.Run(() => player.ExpandDepot(1, out _)));
        var capped = await lobby.Rpc("storage_expand", ("t", "3"), ("c", "1"));
        var lastPage = Parse(await lobby.Rpc("storage_storage_list", ("t", "3"), ("p", "600"), ("s", "24")));
        check(capped.Contains("conditionkey_131") && capped.Contains("pageCount=50") && player.Gp == 9000 &&
              Number(lastPage, "pages") == 50 && Number(lastPage, "page") == 50 && other.DepotPageCount == 17,
            "50-page cap holds through concurrent expansions, tab switches and character switches");
        var restored = PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(
            JsonSerializer.Serialize(player.ToSnapshot()))!);
        check(restored.DepotPageCount == 50, "the expanded depot survives a saved-character round trip");

        player.Gp = 5000;
        var petExpansion = Parse(player.ExpandPetWarehouse(1));
        var petPage = Parse(await lobby.Rpc("player_pet_list", ("p", "2")));
        check(Number(petExpansion, "expandedSlot") == 10 && player.Gp == 0 && Number(petPage, "unlockedSlot") == 10 &&
              Number(petPage, "page") == 2 && Number(petPage, "MaxPetSlotNum") == 30,
            "pet expansion returns the unlocked slots and can load the new page");
        var petInsufficient = await lobby.Rpc("player_pet_expand_slot", ("c", "1"));
        check(petInsufficient.Contains("conditionkey_128") && petInsufficient.Contains("expandedSlot=10"),
            "pet expansion reports insufficient gold with the current slot count");
        player.Gp = 25000;
        for (var i = 0; i < 4; i++) player.ExpandPetWarehouse(1);
        var petCapped = await lobby.Rpc("player_pet_expand_slot", ("c", "1"));
        var sixthPage = Parse(await lobby.Rpc("player_pet_list", ("p", "7")));
        check(petCapped.Contains("conditionkey_010") && petCapped.Contains("expandedSlot=30") && player.Gp == 5000 &&
              Number(sixthPage, "page") == 6 && Number(sixthPage, "unlockedSlot") == 30 &&
              player.ToSnapshot().PetUnlockedSlots == 30, "the pet warehouse stops charging at 30 slots and exposes six pages");
    }

    private static LTable Parse(string payload) => (LTable)LToken.Parse("{" + payload.Replace('\n', ',') + "}");
    private static long Number(LTable table, string key) => Convert.ToInt64(((LValue)table[key]).Value);
}
