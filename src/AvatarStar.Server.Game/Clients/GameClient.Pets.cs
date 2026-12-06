using AvatarStar.Server.Utilities;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private static bool IsPetRpc(string rpc) => rpc is
        "sys_pet_list" or "player_pet_open" or "player_pet_list" or "tip_sys_pet" or "tip_player_pet" or
        "player_pet_skill" or "tip_player_pet_skill" or "player_pet_custom_skill_list" || IsPetMutation(rpc);

    private static bool IsPetMutation(string rpc) => rpc is
        "player_pet_buy" or "player_pet_del" or "player_pet_rename" or "player_pet_placate" or "player_pet_feed" or
        "player_pet_fight" or "player_pet_skill_upgrade" or "player_pet_expand_slot" or "player_pet_custom_skill_update";

    private async Task HandlePetRpcAsync(string rpc, Dictionary<string, string> args, PacketWriter writer)
    {
        const string failure = "error=\"msgbox_common_conditionkey_010\"";
        if (!_accountDataLoaded || !_playerStore.OwnsCharacter(_accountId, _activeRoleId))
        {
            writer.WriteString(failure);
            await SendAsync(writer);
            return;
        }

        var player = GetActivePlayerStateOrDefault();
        var before = GetWallet(player);
        var id = args.GetValueOrDefault("pid");
        var page = GetIntArg(args, "p", 1);
        var currency = GetIntArg(args, "c", 1);
        var sid = GetIntArg(args, "sid");
        var equip = args.GetValueOrDefault("isEquipped")?.ToLowerInvariant();
        var payload = rpc switch
        {
            "sys_pet_list" => player.BuildPetCatalogue(page),
            "player_pet_open" or "player_pet_list" => player.BuildPetWarehouse(page),
            "tip_sys_pet" => player.BuildPetTip(sid, null),
            "tip_player_pet" => player.BuildPetTip(0, id),
            "player_pet_skill" or "tip_player_pet_skill" => player.BuildPetSkill(id, rpc == "tip_player_pet_skill"),
            "player_pet_custom_skill_list" => player.BuildPetShortcuts(id),
            "player_pet_buy" => player.BuyPet(sid, GetIntArg(args, "seq"), GetIntArg(args, "priceId")),
            "player_pet_del" => player.ReleasePet(id),
            "player_pet_rename" => player.RenamePet(id, args.GetValueOrDefault("name"), currency),
            "player_pet_placate" => player.PlacatePet(id, currency),
            "player_pet_feed" => player.FeedPet(id),
            "player_pet_fight" when equip is "1" or "true" or "y" => player.SetPetEquipped(id, true),
            "player_pet_fight" when equip is "0" or "false" or "n" => player.SetPetEquipped(id, false),
            "player_pet_skill_upgrade" => player.UpgradePetSkill(id, currency),
            "player_pet_expand_slot" => player.ExpandPetWarehouse(currency),
            "player_pet_custom_skill_update" => player.UpdatePetShortcut(id, GetIntArg(args, "slot"),
                GetIntArg(args, "skillId"), GetIntArg(args, "packSlot", -2), GetIntArg(args, "isActive") == 1),
            _ => failure
        };

        if (IsPetMutation(rpc) && (payload == "error=nil" || !payload.StartsWith("error=", StringComparison.Ordinal)))
            await SaveActiveAccountAsync();

        writer.WriteString(payload);
        await SendAsync(writer);
        if (before != GetWallet(player)) await SendPlayerWalletUpdateAsync(player);
    }
}
