using System.Text.Json;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;
using Luaon.Linq;

internal static class PetTests
{
    internal static void Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(17, "Pet tester", 1, config);
        var catalogue = Parse(player.BuildPetCatalogue(1));
        var firstPage = Table(catalogue["pets"]);
        var first = Table(firstPage[1]);
        check(Number(catalogue["pages"]) == 4 && firstPage.Count == 5 && Text(first["resource"]) == "dragon06" &&
            Text(first["icon"]) == "dragon0604" && Text(first["isOwn"]) == "N" &&
            Number(Table(Table(first["price"])[1])["price"]) == 1,
            "pet catalogue provides a valid five-item page with the preview resource, ownership and price");
        var lastPage = Parse(player.BuildPetCatalogue(int.MaxValue));
        check(Number(lastPage["page"]) == 4 && Table(lastPage["pets"]).Count == 1 &&
            Table(Parse(player.BuildPetWarehouse(1))["pets"]).Count == 0,
            "pet catalogue pages remain bounded and the new character warehouse starts empty");
        player.Gp = 10_000;
        player.Mb = 100;
        var gold = player.Gp;
        check(player.BuyPet(23, 6, 11).StartsWith("error=") && player.BuyPet(23, 3, 17).StartsWith("error=") && player.Gp == gold,
            "invalid pet slots and stale catalogue prices leave the wallet untouched");
        var id = Text(Parse(player.BuyPet(23, 3, 11))["id"]);
        var pets = Table(Parse(player.BuildPetWarehouse(1))["pets"]);
        check(player.Gp == gold - 1 && pets.Count == 1 && Number(Table(pets[1])["seq"]) == 3 &&
            Text(Table(Table(Parse(player.BuildPetCatalogue(1))["pets"])[1])["isOwn"]) == "Y",
            "adoption charges the quoted price and places the pet in the selected warehouse slot");
        check(player.BuyPet(23, 1, 11).StartsWith("error=") && player.BuyPet(31, 3, 17).StartsWith("error=") && player.Gp == gold - 1,
            "duplicate species and occupied slots are rejected before charging");
        check(player.RenamePet(id, "A \"quoted\" name", 1) == "error=nil" &&
            Text(Table(Table(Parse(player.BuildPetWarehouse(1))["pets"])[1])["name"]) == "A \"quoted\" name",
            "rename quotes the player's text and returns it in the warehouse record");
        for (var i = 0; i < 5; i++) check(player.FeedPet(id) == "error=nil", "pet consumes one meal per feed");
        var grown = Table(Table(Parse(player.BuildPetWarehouse(1))["pets"])[1]);
        check(Number(grown["grade"]) == 5 && Text(grown["icon"]) == "dragon0605" &&
            Number(Table(grown["food"])["quantity"]) == 40 && player.FeedPet(id) != "error=nil",
            "feeding levels the pet once and stops at maximum grade");
        check(player.UpgradePetSkill(id, 1) == "error=nil" &&
            Number(Table(Parse(player.BuildPetSkill(id, tooltip: false))["skill"])["level"]) == 2,
            "skill upgrade changes its reported level independently of grade");
        check(player.UpdatePetShortcut(id, 4, 30, -1, false) == "error=nil" &&
            player.UpdatePetShortcut(id, 2, 50, 12, true) == "error=nil" &&
            Table(Parse(player.BuildPetShortcuts(id))["playerPetCustomSkills"]).Count == 5,
            "pet shortcut data supports client unbinding and all action slots");
        check(Number(Parse(player.ExpandPetWarehouse(1))["expandedSlot"]) == 10, "expansion unlocks a second warehouse page");
        var secondId = Text(Parse(player.BuyPet(31, 6, 17))["id"]);
        player.SetPetEquipped(secondId, true);
        player.SetPetEquipped(id, true);
        var snapshot = JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!;
        var restored = PlayerStore.PlayerState.FromSnapshot(snapshot);
        var equipped = restored.GetEquippedPet()!;
        var restoredPage = Parse(restored.BuildPetWarehouse(2));
        check(equipped.Id == id && equipped.SkillLevel == 2 && equipped.Grade == 5 && equipped.Name == "A \"quoted\" name" &&
            restored.Gp == gold - 2 - 1000 - 500 - 5000 && Number(restoredPage["unlockedSlot"]) == 10 &&
            Table(restoredPage["pets"]).Count == 2,
            "JSON round trip preserves the pet, progress, unlocks, charges and single equipped selection");
        using var writer = new PacketWriter();
        PracticeRoomChannelProtocol.WriteGamePetBlock(writer, equipped, PetCatalogue.Find(equipped.Sid)!);
        var bytes = writer.ToBuffer();
        var reader = new PacketReader(bytes);
        check(reader.ReadString() == "{UI_datalist_timo}" && reader.ReadString() == "dragon06" && reader.ReadInt() == 5 &&
            bytes.AsSpan(bytes.Length - 10).SequenceEqual(Convert.FromHexString("01000000320C00000000")),
            "battle appearance uses the equipped model, grade and active shortcut list");
        check(restored.ReleasePet(id) == "error=nil" && restored.GetEquippedPet() is null,
            "selling or releasing the active pet clears the equipped selection");
    }

    private static LTable Parse(string payload) => (LTable)LToken.Parse("{" + payload.Replace('\n', ',') + "}");
    private static LTable Table(LToken token) => (LTable)token;
    private static long Number(LToken token) => Convert.ToInt64(((LValue)token).Value);
    private static string Text(LToken token) => (string)((LValue)token).Value!;
}
