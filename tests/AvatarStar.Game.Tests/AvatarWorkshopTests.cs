using System.Text.Json;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;
using Luaon.Linq;

internal static class AvatarWorkshopTests
{
    internal static void Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        static LTable Parse(string payload) => (LTable)LToken.Parse("{" + payload.Replace('\n', ',') + "}");
        static long Number(LToken token) => Convert.ToInt64(((LValue)token).Value);
        static LTable Table(LToken token) => (LTable)token;

        for (var part = 1; part <= 18; part++)
        {
            var result = Parse(AvatarWorkshopCatalog.PartPayload(part, 1, 100, 0));
            var list = Table(result["list"]);
            var tuple = Table(Table(list[1])["value"]);
            check(list.Count == 15 && tuple[1] is LValue { Value: string }, $"workshop part {part} shows the first 15 icons");
            check(tuple.Count == (part == 5 ? 12 : 11), $"workshop part {part} has correct color tuple shape");
        }

        var secondPage = Parse(AvatarWorkshopCatalog.PartPayload(1, 2, 15, 0));
        var selected = Number(Table(Table(secondPage["list"])[3])["id"]);
        var seek = Parse(AvatarWorkshopCatalog.PartPayload(1, 1, 15, (int)selected));
        check(Number(seek["page"]) == 2 && Number(seek["position"]) == 3 && Number(seek["sysAvatarPartId"]) == selected,
            "editing focuses the selected part on its actual page");
        var unknown = Parse(AvatarWorkshopCatalog.PartPayload(19, 200, 0, 50));
        check(Table(unknown["list"]).Count == 0 && Number(unknown["page"]) == 1,
            "unknown part categories have a valid empty page");

        var poses = Table(Parse(AvatarWorkshopCatalog.PosePayload())["list"]);
        check(poses.Count == 9 && Number(Table(poses[1])["position"]) == 0 &&
            AvatarWorkshopCatalog.TryGetPosePosition(8, out var pose) && pose == 8 && Number(Table(poses[8])["position"]) == pose,
            "pose IDs map to capture positions, including the position 7 gap");

        var entries = new Dictionary<string, string>
        {
            ["skin"] = "{'bee_skin',1,-1,1,200,110,91,0,0,0,0,0,0}",
            ["eye"] = "{'altair_eye',2,0,0,0,1,1,0,0,0,1,1,2,20,21,22,200,220,240,0,0,0}",
            ["outerwear"] = "{{'airforce_outerwear',10,2,3,220,200,180,23,45,67,90,80,70},}",
            ["immobileUp"] = "{{'airforce_trinket_lod0',17,0,1,220,200,180,0,0,0,0,0,0},}"
        };
        check(AvatarWorkshopAppearance.TryRead(entries, "11", out var appearance), "client-shaped Lua tuples accept trailing commas and RGB changes");
        check(!AvatarWorkshopAppearance.TryRead(new Dictionary<string, string> { ["skin"] = "{invalid()}" }, "11", out _),
            "malformed avatar tuples are rejected");

        var player = new PlayerStore().CreateCharacter(1234, "Workshop test", 1, config);
        var oldCount = player.Storages[6].Count;
        var oldTickets = player.Tb;
        check(!player.TrySaveAvatarCard("unknown", appearance, "Test", "Designer", null, 8, out _, currency: 4) &&
            player.Storages[6].Count == oldCount && player.Tb == oldTickets, "unknown edit PID does not create or charge for a card");
        player.Tb = 0;
        check(!player.TrySaveAvatarCard("-1", appearance, "Test", "Designer", null, 8, out _, currency: 4) &&
            player.Storages[6].Count == oldCount, "an unaffordable design does not create a card");
        player.Tb = oldTickets;
        check(player.TrySaveAvatarCard("-1", appearance, "Test", "Designer", null, 8, out _, currency: 4) &&
            player.Tb == oldTickets - AvatarWorkshopCatalog.CurrencyPrice, "confirmed save creates one card and charges the advertised price");
        var roomCard = player.Storages[6].Values.Single(card => card.Display == "Test");
        check(player.Storages[5][roomCard.Slot].Position == 8 && player.GetEquippedAvatarItem()?.Slot == roomCard.Slot,
            "new workshop cards are equipped from the matching bag slot with the selected pose");

        check(appearance["skin"] is string skin && LToken.Parse(skin) is LTable,
            "battle spawns receive the established Lua table string for each saved part");
        var restored = PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(
            JsonSerializer.Serialize(player.ToSnapshot()))!);
        var edit = Parse(AvatarWorkshopAppearance.EditPayload(restored.Storages[6][roomCard.Slot]));
        check(Number(Table(Table(edit["ids"])["skin"])[1]) == AvatarWorkshopCatalog.FindPartId(1, "bee_skin") &&
            Math.Abs(Convert.ToDouble(((LValue)Table(edit["skin"])[5]).Value) - 200d / 255) < 0.00001,
            "saved color and selected IDs survive reload in the numeric format used by the editor");
        check(Number(Table(Table(edit["outerwear"])[1])[3]) == 2 && Table(edit["ids"])["immobile_up"] is LTable,
            "reopening keeps the clothing layer index and the accessory IDs that Lua reads");
        check(restored.TrySaveAvatarCard(roomCard.Pid, appearance, "Edited", "Designer", null, 0, out _) &&
            restored.Storages[6][roomCard.Slot].Display == "Edited" && restored.Storages[5][roomCard.Slot].Display == "Edited",
            "editing updates matching cards in the workshop and backpack");
        check(!restored.TryRemoveWorkshopAvatarCard(restored.Storages[6][1].Pid, out _), "removing the default card is rejected");
        check(restored.TryRemoveWorkshopAvatarCard(roomCard.Pid, out _) && !restored.Storages[5].ContainsKey(roomCard.Slot) &&
            !restored.Storages[6].ContainsKey(roomCard.Slot) && restored.GetEquippedAvatarItem()?.Slot == 1,
            "deleting the equipped workshop card removes both copies and equips the starter");
    }
}
