using System.Globalization;
using AvatarStar.Server.Game.Resources;
using CardState = AvatarStar.Server.Game.PlayerStore.PlayerState;

namespace AvatarStar.Server.Game;

internal partial class GameClient
{
    private string HandleCardInheritanceRpc(string rpcName, IReadOnlyDictionary<string, string> args)
    {
        var player = GetActivePlayerStateOrDefault();
        var targetPid = args.GetValueOrDefault("tid", "");
        static string Error(string key) => "error=" + LuaEscape(key);
        if (player.FindGemSocketCard(targetPid) is not { } target) return Error(CardState.InvalidCardInheritance);
        if (rpcName == "player_card_max")
        {
            var caps = Enumerable.Range(1, 10).Select(level =>
                $"{{level={level},[1]=" + LuaSerializer.Serialize(CardState.CardInheritanceProperties.Select(property =>
                    new { property, value = level / 100m }).ToArray()) + "}");
            return "MaxProperty={" + string.Join(',', caps) + "}";
        }

        if (rpcName == "player_card_inherit")
        {
            var cloneType = GetIntArg(args, "cloneType", args.ContainsKey("cloneType") ? -1 : 0);
            var error = player.InheritAvatarCard(targetPid, args.GetValueOrDefault("sid", ""), cloneType,
                args.GetValueOrDefault("useConvert") is "1" or "true" or "Y", out var updated);
            return updated is null ? Error(error ?? CardState.InvalidCardInheritance) :
                CardInheritancePropertyFields(updated) + "\nlevel=" + CardInheritanceLevel(updated) +
                "\nitemId=" + LuaEscape(updated.Pid);
        }

        var sourcePid = args.GetValueOrDefault("mid", "");
        var source = sourcePid.Length == 0 ? null : player.FindGemSocketCard(sourcePid);
        if (sourcePid.Length > 0 && (source is null || source.Pid == target.Pid || !player.CanUseInheritanceSource(source)))
            return Error(CardState.InvalidCardInheritance);

        var materials = CardState.CardInheritanceMaterials.Select((material, i) =>
        {
            ShopItemDatabase.TryGetShopItemByResource(material.Resource, out var item);
            return new
            {
                itemId = (item?.Sid ?? 0).ToString(CultureInfo.InvariantCulture),
                displayName = item?.Display ?? " ", resource = material.Resource, grade = item?.Grade ?? 2,
                category = material.Category, ownNum = player.CountCardMaterial(material.Resource),
                needNum = source is not null ? material.Count : i == 0 ? 1 : 0
            };
        }).ToArray();
        var cloneResource = source is null ? "wim_composite" : CardState.CardConverterResource;
        ShopItemDatabase.TryGetShopItemByResource(cloneResource, out var clone);
        var cloneCounts = CardState.CardCloneMaterialCounts;
        var propertyClone = new
        {
            id = (clone?.Sid ?? 0).ToString(CultureInfo.InvariantCulture), resource = cloneResource,
            grade = clone?.Grade ?? 2, category = source is null ? 110 : 6,
            ownPropertyCloneNum = player.CountCardMaterial(cloneResource),
            needPropertyCloneNum = source is null ? 1 : cloneCounts[0],
            needJewelCloneNum = source is null ? 1 : cloneCounts[1],
            needSkillCloneNum = source is null ? 0 : cloneCounts[2]
        };
        var properties = CardState.GetCardInheritanceProperties(source);
        var skill = CardState.ResolveCardHeroSkill(source);
        var skillId = skill is null ? "nil" : LuaEscape(skill.Value.Id > 0
            ? skill.Value.Id.ToString(CultureInfo.InvariantCulture) : skill.Value.Resource);
        var sourceSlots = source is null ? [] : CardState.BuildCardGemSlots(source)
            .Where((_, pos) => source.SocketedGems?.ContainsKey(pos) == true || (source.OpenGemSlotMask & (1 << pos)) != 0)
            .ToArray();
        return "materials=" + LuaSerializer.SerializeSequential(materials) +
            "\npropertyClone=" + LuaSerializer.Serialize(propertyClone) +
            $"\npropertyInheritPrice={CardState.CardInheritPrice}\npropertyClonePrice={(source is null ? 3000 : CardState.CardInheritPrice)}" +
            $"\njewelClonePrice={(source is null ? 3000 : CardState.CardInheritPrice)}\nskillClonePrice={(source is null ? 0 : CardState.CardInheritPrice)}" +
            "\nmaProperty={properties=" + (properties.Count == 0 ? "nil" : LuaSerializer.Serialize(properties)) +
            ",slot=" + LuaSerializer.SerializeSequential(sourceSlots) + ",skillId=" + skillId + "}" +
            "\nskillCloneAvailable=" + (skill is not null && CardState.ResolveCardHeroSkill(target) is null ? "true" : "false");
    }

    private static int CardInheritanceLevel(InventoryItem item) => Math.Max(1,
        ShopItemDatabase.GetShopItem(item.Sid)?.AvatarLevel ?? 1);

    private static string CardInheritancePropertyFields(InventoryItem? card)
    {
        var properties = CardState.GetCardInheritanceProperties(card);
        return string.Join('\n', CardState.CardInheritanceProperties.Select(key =>
            $"{key}={properties.GetValueOrDefault(key).ToString(CultureInfo.InvariantCulture)}"));
    }
}
