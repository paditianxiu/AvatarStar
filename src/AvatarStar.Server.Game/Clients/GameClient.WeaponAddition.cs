using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private string HandleWeaponAdditionRpc(string rpc, IReadOnlyDictionary<string, string> args)
    {
        var player = GetActivePlayerStateOrDefault();
        var pid = args.GetValueOrDefault("pid") ?? args.GetValueOrDefault("itemId");
        if (rpc == "weapon_add_property")
        {
            var error = player.TryModifyWeapon(pid, args.GetValueOrDefault("usedPropertyLock") == "1", out var rolled, out var maximum);
            if (error is not null) return "properties = nil\nerror = " + LuaEscape(error);
            return "properties = " + LuaSerializer.SerializeSequential(new[] { new { displayName = rolled.Name, value = rolled.Value } }) +
                "\npropertyMaxValueMap = " + LuaSerializer.SerializeSequential(new[] { new { value = maximum } });
        }

        if (player.FindInventoryItemByPid(pid) is not { } item || !WeaponQuality.IsWeapon(item.Type, item.Subtype))
            return "error = " + LuaEscape("msgbox_common_num_1306");
        var tip = WeaponUpgrades.GetTip(item);
        var properties = WeaponUpgrades.GetProperties(item.Subtype, tip);
        if (properties.Length == 0) return "error = " + LuaEscape("msgbox_common_num_1306");
        var active = WeaponUpgrades.ResolveAddition(item.AdditionMap, properties);
        var ordered = properties.OrderByDescending(property => property.Name == active?.Name).ToArray();
        WeaponUpgrades.TryBase(tip?.GetValueOrDefault("fireSpeed"), out var fireSpeed);
        WeaponUpgrades.TryBase(tip?.GetValueOrDefault("shootSpread"), out var shootSpread);
        var materials = new[]
        {
            Material(PlayerStore.PlayerState.WeaponAdditionSteel, "109", "id_datalist_Alloy_Steel"),
            Material(PlayerStore.PlayerState.WeaponAdditionComposite, "111", "id_datalist_Composites")
        };
        var lockResource = PlayerStore.PlayerState.WeaponAdditionLock;
        return $"costGP = {PlayerStore.PlayerState.WeaponAdditionGold}\n" +
            $"ownPropertyLockNum = {player.GetStorageResourceCount(3, lockResource)}\n" +
            "propertyLock = " + LuaSerializer.Serialize(new { resource = lockResource, num = 1, id = "20627", grade = 3 }) +
            "\nmaterials = " + LuaSerializer.SerializeSequential(materials) +
            "\nadditionMap = " + LuaSerializer.SerializeSequential(active is { } value ? new[] { new { name = value.Name, value = value.Value } } : []) +
            "\nproperties = " + LuaSerializer.SerializeSequential(ordered.Select(p => new { displayName = p.Name, value = 0 }).ToArray()) +
            "\npropertyMaxValueMap = " + LuaSerializer.SerializeSequential(ordered.Select(p => new { value = p.Maximum }).ToArray()) +
            $"\nxFireSpeed = {FormatRefitNumber(fireSpeed)}\nxShootSpread = {FormatRefitNumber(shootSpread)}";

        object Material(string resource, string fallback, string displayName)
        {
            var itemId = ShopItemDatabase.TryGetShopItemByResource(resource, out var definition)
                ? definition.Sid.ToString(System.Globalization.CultureInfo.InvariantCulture) : fallback;
            return new { resource, ownNum = player.GetStorageResourceCount(3, resource), needNum = 1, displayName, itemId, grade = 2 };
        }
    }
}
