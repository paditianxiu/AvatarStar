using System.Globalization;
using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private string HandleAvatarGemRpc(string rpcName, IReadOnlyDictionary<string, string> args)
    {
        var player = GetActivePlayerStateOrDefault();
        var pid = (args.GetValueOrDefault("aid") ?? args.GetValueOrDefault("pid") ?? string.Empty).Trim();
        var pos = GetIntArg(args, "pos", -1);
        const string invalid = "msgbox_common_num_1306";
        static string Result(string? error) => error is null ? "error=nil" : "error=" + LuaEscape(error);

        switch (rpcName)
        {
            case "get_item_synthesis_info":
                var recipeInput = ShopItemDatabase.GetShopItem(GetIntArg(args, "sid", 0));
                if (!SocketGemCatalog.CanSynthesize(recipeInput)) return Result("msgbox_common_num_1342");
                return $"count={SocketGemCatalog.SynthesisMaterialCount} price={SocketGemCatalog.SynthesisGoldPrice} rate=1.0";

            case "item_synthesize":
                var rawCount = args.GetValueOrDefault("count", "1");
                var count = int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount) ? parsedCount : 0;
                var error = player.SynthesizeGem(GetIntArg(args, "sid", 0), count, out var result);
                if (error is not null || result is null)
                    return "ok=0\nsuccessFlag=\"false\"\n" + Result(error ?? invalid);
                return $"ok=1\nsuccessFlag=\"true\"\nsid={result.Sid}\ngrade={result.Grade}\ncount={count}\n" +
                       $"resource={LuaEscape(result.Resource)}\nitemId={LuaEscape(result.Pid)}\npid={LuaEscape(result.Pid)}";

            case "get_avatar_slot_list":
                if (player.FindGemSocketCard(pid) is not { } card) return Result(invalid);
                return $"price=0\nopenPrice={PlayerStore.PlayerState.GemSlotOpenPrice}\ninsertCost=0\n" +
                       "slots=" + LuaSerializer.SerializeSequential(PlayerStore.PlayerState.BuildCardGemSlots(card));

            case "avatar_slot_create":
                return player.TryOpenGemSlot(pid, GetIntArg(args, "slotNum", -1)) ? "isSuccess=\"Y\"" : "isSuccess=\"N\"";

            case "medal_enchase":
                var input = args.GetValueOrDefault("pos") ?? args.GetValueOrDefault("posn");
                return TryParseGemPlacements(input, out var placements)
                    ? Result(player.EnchaseGems(pid, placements)) : Result(invalid);

            case "medal_extirpate_info":
                if (player.FindGemSocketCard(pid)?.SocketedGems?.GetValueOrDefault(pos) is not { } stone)
                    return Result(invalid);
                return $"extirpate_need_gp={PlayerStore.PlayerState.GemRemovalGoldPrice}\n" +
                       $"extirpate_need_mb={PlayerStore.PlayerState.GemRemovalDiamondPrice}\n" +
                       "extirpate_icon=\"\"\nextirpate_level=0\nextirpate_need_num=0\nextirpate_own_num=0\n" +
                       "returnOwnedItemId=" + LuaEscape(stone.Pid);

            case "medal_extirpate":
                return Result(player.RemoveSocketGem(pid, pos, GetIntArg(args, "currency", 1)));

            default:
                return Result(invalid);
        }
    }

    internal static bool TryParseGemPlacements(string? input, out Dictionary<int, string> placements)
    {
        placements = new();
        if (string.IsNullOrWhiteSpace(input) || input.Length > 160) return false;
        foreach (var pair in input.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = pair.Split(',', StringSplitOptions.TrimEntries);
            if (fields.Length != 2 || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pos) ||
                pos > 4 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                pid <= 0 || !placements.TryAdd(pos, pid.ToString(CultureInfo.InvariantCulture))) return false;
        }
        return placements.Count != 0;
    }
}
