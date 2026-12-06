using System.Globalization;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private async Task HandleLeaderboardAsync(
        string rpcName, IReadOnlyDictionary<string, string> args, PacketWriter writer)
    {
        var type = rpcName == "guild_power_rank" ? PlayerLeaderboard.Guild : GetIntArg(args, "t");
        var page = GetIntArg(args, "page", 1);
        var pageSize = GetIntArg(args, "pageSize", PlayerLeaderboard.PageSize);
        var nearby = rpcName == "player_nearby_list";
        var currentId = (int)_activeRoleId;
        // Friend relationships are not persisted yet. The filtered view may show the current character.
        int? onlyCharacterId = !nearby && GetIntArg(args, "onlyf") != 0 ? currentId : null;
        var characters = type == PlayerLeaderboard.Guild
            ? Array.Empty<LeaderboardCharacter>()
            : await _gameDataRepository.ListLeaderboardCharactersAsync(
                type, onlyCharacterId);

        writer.WriteString(PlayerLeaderboard.BuildPayload(characters, type, page, pageSize, nearby ? currentId : null));
        await SendAsync(writer);
    }

    private Task<PlayerStore.PlayerState?> FindPublicPlayerAsync(int characterId)
    {
        if (characterId == 0 || characterId == _activeRoleId)
            return Task.FromResult<PlayerStore.PlayerState?>(GetActivePlayerStateOrDefault());

        // Load an isolated copy. Looking at a ranked character must not populate the live store.
        return _gameDataRepository.LoadPublicPlayerAsync(characterId);
    }

    private async Task HandlePublicPlayerItemsAsync(IReadOnlyDictionary<string, string> args, PacketWriter writer)
    {
        var player = await FindPublicPlayerAsync(GetIntArg(args, "playerId"));
        if (player is null)
        {
            writer.WriteString("error = \"msgbox_common_num_1013\"");
            await SendAsync(writer);
            return;
        }

        const int skillType = (int)Resources.ShopItemDatabase.ItemType.Skill;
        const int equipmentType = (int)Resources.ShopItemDatabase.ItemType.Equipment;
        var loadout = player.GetGameLoadoutItems();
        var skills = loadout.Where(item => item.ItemType == skillType).Take(16).Select(item => new
        {
            itemid = item.ItemId.ToString(CultureInfo.InvariantCulture),
            resource = item.Resource,
            level = item.SkillLevel
        });
        var weapons = loadout.Where(item => item.ItemType == equipmentType && item.Slot is >= 1 and <= 3)
            .Select(item => new
            {
                itemid = item.ItemId.ToString(CultureInfo.InvariantCulture),
                resource = item.Resource,
                grade = item.Grade,
                subType = item.Subtype,
                refitLevel = item.RefitLevel
            });

        // LookInfo's tooltips address the groups by index. Keep both groups even when empty.
        var skillEntries = string.Concat(skills.Select(skill => "," + LuaSerializer.Serialize(skill)));
        var weaponEntries = string.Concat(weapons.Select(weapon => "," + LuaSerializer.Serialize(weapon)));
        var equips = LuaSerializer.Serialize(player.GetEquippedItems());
        writer.WriteString($"slots = {{{{type = {skillType}{skillEntries}}},{{type = {equipmentType}{weaponEntries}}}}}\nequips = {equips}");
        await SendAsync(writer);
    }

    private async Task HandlePublicPlayerForceAsync(IReadOnlyDictionary<string, string> args, PacketWriter writer)
    {
        var player = await FindPublicPlayerAsync(GetIntArg(args, "ccid"));
        if (player is null)
        {
            writer.WriteString("error = \"msgbox_common_num_1013\"");
            await SendAsync(writer);
            return;
        }

        var equipmentForce = player.GetEquippedBattleForce();
        var totalForce = int.TryParse(player.Character.BattleForce, NumberStyles.Integer, CultureInfo.InvariantCulture,
            out var savedForce) && savedForce > 0 ? savedForce : equipmentForce;
        var displayedEquipmentForce = Math.Min(equipmentForce, totalForce);
        var ventureForce = player.GetVentureForce();
        writer.WriteString($"pf = {totalForce - displayedEquipmentForce}\nwf = {displayedEquipmentForce}\n" +
                           $"bwf = {displayedEquipmentForce}\nvf = {ventureForce}\nev = {ventureForce}\ncv = 0\npv = 0");
        await SendAsync(writer);
    }
}
