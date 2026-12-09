using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace AvatarStar.Server.Game.Resources;

/// <summary>
/// 商城物品服务 - 按客户端Lua协议组装字段、过滤与分页
/// </summary>
public static class ShopItemProvider
{
    private const int DefaultPageSize = 12;
    private const int MaxPageSize = 100;
    private const string CustomAvatarCardTab = "9001";
    private const string MedicineTab = "9002";
    // Existing shop.lua sends this subtype set for the All Weapons tab.
    private static readonly HashSet<int> AllWeaponsTab = new() { 1, 2, 3, 4, 5, 6, 10, 11, 12, 13, 14, 15, 16 };

    public sealed record ShopListQuery(
        int? Type,
        string? St,
        int? SellState,
        int? Occupation,
        string? Currency,
        int Page,
        int PageSize,
        string? Keyword = null,
        int? Sid = null,
        int MaterialCategory = 0);

    public static List<Dictionary<string, object>> GetShopItemList(int itemType, int page = 1, int pageSize = DefaultPageSize)
    {
        var (items, _, _) = GetShopItemListWithPaging(itemType, page, pageSize);
        return items;
    }

    public static (List<Dictionary<string, object>> items, int totalPages, int currentPage) GetShopItemListWithPaging(
        int itemType,
        int page = 1,
        int pageSize = DefaultPageSize)
    {
        return GetShopItemListWithPaging(new ShopListQuery(
            Type: itemType,
            St: null,
            SellState: null,
            Occupation: null,
            Currency: null,
            Page: page,
            PageSize: pageSize));
    }

    public static (List<Dictionary<string, object>> items, int totalPages, int currentPage) GetShopItemListWithPaging(
        ShopListQuery query,
        Func<int, int, int>? getPlayerPurchasedCount = null)
    {
        var (items, totalPages, currentPage, _) = GetShopPage(query, getPlayerPurchasedCount);
        return (items, totalPages, currentPage);
    }

    internal static (List<Dictionary<string, object>> items, int totalPages, int currentPage, int total) GetShopPage(
        ShopListQuery query, Func<int, int, int>? getPlayerPurchasedCount)
    {
        var (ordered, pageSize, page, currencySet) = SelectShopItems(query);

        var totalCount = ordered.Count;
        var totalPages = totalCount == 0 ? 1 : (totalCount + pageSize - 1) / pageSize;
        if (page > totalPages) page = totalPages;

        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var pageItems = ordered
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(x => ConvertToRpcFormat(x, nowMs, currencySet, getPlayerPurchasedCount))
            .Where(x => x is not null)
            .Cast<Dictionary<string, object>>()
            .ToList();

        return (pageItems, totalPages, page, totalCount);
    }

    /// <summary>
    /// 商城筛选/排序的公共部分（普通商品列表与造型卡列表共用）。
    /// </summary>
    private static (List<ShopItemDatabase.ShopItem> ordered, int pageSize, int page, HashSet<int>? currencySet) SelectShopItems(
        ShopListQuery query, bool customAvatarCards = false)
    {
        var pageSize = query.PageSize;
        if (pageSize <= 0 || pageSize > MaxPageSize) pageSize = DefaultPageSize;
        var page = query.Page;
        if (page < 1) page = 1;

        var stSet = ParseIntSet(query.St);
        var currencySet = ParseIntSet(query.Currency);

        IEnumerable<ShopItemDatabase.ShopItem> items = ShopItemDatabase.GetAllShopItems().Values
            .Where(x => (x.Category == ShopItemDatabase.CustomAvatarCardCategory) == customAvatarCards && IsOffered(x));

        if (query.Type is { } t && t > 0)
        {
            items = items.Where(x => (int)x.Type == t);
        }
        else
        {
            // Recommend/mixed listing: exclude non-sellable types.
            items = items.Where(x => x.Type != ShopItemDatabase.ItemType.Skill);
        }

        // The medicine tab is a shop selector. Keep the real subtype for tooltips and purchases.
        if (query.Type == (int)ShopItemDatabase.ItemType.Item && query.St == MedicineTab)
        {
            items = items.Where(x => BattleMedicine.Find(x.Resource) is not null);
        }
        else if (query.Type == (int)ShopItemDatabase.ItemType.Equipment &&
                 (stSet is null || stSet.Count == 0 || AllWeaponsTab.IsSubsetOf(stSet)))
        {
            items = items.Where(x => WeaponQuality.IsWeapon((int)x.Type, x.Subtype));
        }
        else if (stSet is { Count: > 0 })
        {
            items = items.Where(x => stSet.Contains(x.Subtype));
        }

        if (query.Sid is { } selectedSid) items = items.Where(x => x.Sid == selectedSid);
        var material = (query.St, query.MaterialCategory) switch
        {
            ("301", 1) => SocketGemCatalog.DrillResource,
            ("301", 3) => "intensify_luck",
            ("301", 6) => PlayerStore.PlayerState.CardConverterResource,
            ("301", 7) => PlayerStore.PlayerState.WeaponAdditionLock,
            ("300", 108) => "wim_steel",
            ("300", 110) => "wim_composite",
            ("300", 111) => "wim_abrasive",
            _ => null
        };
        if (query.Type == (int)ShopItemDatabase.ItemType.Item && material is not null)
            items = items.Where(x => string.Equals(x.Resource, material, StringComparison.OrdinalIgnoreCase));

        // The UI sends a zero-based profession index. Catalog occupation is a bit mask.
        if (query.Type == (int)ShopItemDatabase.ItemType.Equipment && query.Occupation is >= 0 and <= 4)
        {
            var mask = 1 << query.Occupation.Value;
            items = items.Where(x => WeaponQuality.IsWeapon((int)x.Type, x.Subtype) &&
                                     x.Occupation > 0 && (x.Occupation & mask) != 0);
        }

        if (query.SellState is { } sellState && sellState > 0)
        {
            items = items.Where(x => (x.Prices ?? Array.Empty<ShopItemDatabase.ShopPrice>()).Any(p => p.SellState == sellState));
        }

        if (currencySet is { Count: > 0 })
        {
            items = items.Where(x => (x.Prices ?? Array.Empty<ShopItemDatabase.ShopPrice>()).Any(p => currencySet.Contains((int)p.Currency)));
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Normalize(System.Text.NormalizationForm.FormKC);
            if (int.TryParse(keyword, out var sid)) items = items.Where(item => item.Sid == sid);
            else
            {
                var available = items.ToList();
                var nameKeyword = RemoveSearchWhitespace(keyword);
                var nameMatches = available.Where(item =>
                    Matches(RemoveSearchWhitespace(GameTextDatabase.Translate(item.Display)), nameKeyword)).ToList();
                items = nameMatches.Count > 0 ? nameMatches : available.Where(item => Matches(item.Resource, keyword));
            }
        }
        return (items.OrderBy(x => x.Sid).ToList(), pageSize, page, currencySet);

        static string RemoveSearchWhitespace(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));

        static bool Matches(string? text, string keyword) => text?.Normalize(System.Text.NormalizationForm.FormKC)
            .Contains(keyword, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>
    /// 造型卡商城列表 (shop_avatar_list, client t=5)。
    /// 字段与官方抓包 (log-2026-10-15.txt id=78) 对齐：sid 是字符串、price 内 priceId 是字符串且
    /// 带 canDiscount，没有 now/quantity/category/isLimited（这些字段官方在本接口不下发）。
    /// </summary>
    public static (List<Dictionary<string, object>> items, int totalPages, int currentPage) GetAvatarCardListWithPaging(
        int page,
        int pageSize,
        string? st,
        int? occupation,
        string? currency,
        string? keyword = null)
    {
        // The custom tab has its own selector, while its cards retain the normal subtype.
        var customAvatarCards = st == CustomAvatarCardTab;
        var query = new ShopListQuery(
            Type: (int)ShopItemDatabase.ItemType.AvatarCard,
            St: customAvatarCards ? null : st,
            SellState: null,
            Occupation: occupation,
            Currency: currency,
            Page: page,
            PageSize: pageSize,
            Keyword: keyword);

        var (ordered, size, currentPage, currencySet) = SelectShopItems(query, customAvatarCards);

        var totalCount = ordered.Count;
        var totalPages = totalCount == 0 ? 1 : (totalCount + size - 1) / size;
        if (currentPage > totalPages) currentPage = totalPages;

        var pageItems = ordered
            .Skip((currentPage - 1) * size)
            .Take(size)
            .Select(x => ConvertAvatarCardToRpcFormat(x, currencySet))
            .ToList();

        return (pageItems, totalPages, currentPage);
    }

    private static Dictionary<string, object> ConvertAvatarCardToRpcFormat(
        ShopItemDatabase.ShopItem item,
        HashSet<int>? currencySet)
    {
        var prices = (item.Prices ?? Array.Empty<ShopItemDatabase.ShopPrice>())
            .Where(p => currencySet is null || currencySet.Count == 0 || currencySet.Contains((int)p.Currency))
            .OrderBy(p => p.PriceId)
            .Select(p => new Dictionary<string, object>
            {
                { "priceId", p.PriceId.ToString(CultureInfo.InvariantCulture) },
                { "currency", (int)p.Currency },
                { "unitType", p.UnitType },
                { "unit", p.Unit },
                { "price", p.Price },
                { "rebatePrice", p.RebatePrice },
                { "isGive", p.IsGive },
                { "isRenew", p.IsRenew },
                { "isCardPrice", p.IsCardPrice },
                { "canDiscount", p.CanDiscount }
            })
            .ToList();

        if (prices.Count == 0)
        {
            // 官方造型卡一定带价格；价格被 currency 过滤掉时补一个占位，避免客户端 price[1] 取 nil。
            prices.Add(new Dictionary<string, object>
            {
                { "priceId", "1" },
                { "currency", (int)ShopItemDatabase.CurrencyType.Gold },
                { "unitType", 1 },
                { "unit", 1 },
                { "price", 0 },
                { "rebatePrice", 0 },
                { "isGive", false },
                { "isRenew", false },
                { "isCardPrice", false },
                { "canDiscount", false }
            });
        }

        return new Dictionary<string, object>
        {
            { "sid", item.Sid.ToString(CultureInfo.InvariantCulture) },
            { "type", (int)item.Type },
            { "subtype", item.Subtype },
            { "display", item.Display },
            { "resource", ShopItemDatabase.GetClientResource(item) },
            { "description", item.Description },
            { "canEquip", "Y" },
            { "canUse", "N" },
            { "grade", item.Grade },
            { "avatarLevel", item.AvatarLevel ?? 0 },
            { "price", prices },
            { "avatar", item.Avatar ?? string.Empty }
        };
    }

    public static List<Dictionary<string, object>> GetShopItemsByCategory(string category)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var items = ShopItemDatabase.GetShopItemsByCategory(category);
        return items
            .Select(item => ConvertToRpcFormat(item, nowMs, currencySet: null, getPlayerPurchasedCount: null))
            .Where(x => x is not null)
            .Cast<Dictionary<string, object>>()
            .ToList();
    }

    public static (List<Dictionary<string, object>> items, int totalPages, int currentPage) GetFreshmanItemListWithPaging(
        int page = 1,
        int pageSize = 8,
        Func<int, int, int>? getPlayerPurchasedCount = null)
    {
        // 客户端“新手装备”走 get_freshman_item_list；这里优先返回装备(2)。
        return GetShopItemListWithPaging(new ShopListQuery(
            Type: (int)ShopItemDatabase.ItemType.Equipment,
            St: null,
            SellState: null,
            Occupation: null,
            Currency: null,
            Page: page,
            PageSize: pageSize), getPlayerPurchasedCount);
    }

    public static Dictionary<string, object>? GetShopItem(int sid, Func<int, int, int>? getPlayerPurchasedCount = null)
    {
        var item = ShopItemDatabase.GetShopItem(sid);
        if (!IsOffered(item)) return null;
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return ConvertToRpcFormat(item, nowMs, currencySet: null, getPlayerPurchasedCount);
    }

    public static bool CanPurchaseItem(int sid)
    {
        var item = ShopItemDatabase.GetShopItem(sid);
        // Client Lua doesn't use a dedicated "isLimited" flag to block purchasing;
        // availability is controlled by price window/limit fields (start/end/accomplishCount).
        // Treat IsLimited as a server-side tag only (GM/config), not a hard block.
        return IsOffered(item);
    }

    private static bool IsOffered([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] ShopItemDatabase.ShopItem? item)
    {
        if (item?.Prices is not { Length: > 0 }) return false;
        // They remain item definitions for drops, storage and crafting, but are not shop offers.
        return item.Type != ShopItemDatabase.ItemType.Item ||
               (item.Category is not ("Item_blueprint" or "Item_piece") && item.Subtype is not (112 or 304) &&
                !item.Resource.StartsWith("blueprint", StringComparison.OrdinalIgnoreCase) &&
                !item.Resource.StartsWith("piece_", StringComparison.OrdinalIgnoreCase));
    }

    public static (bool found, ShopItemDatabase.ShopPrice price) TryGetPriceById(int sid, int priceId)
    {
        var item = ShopItemDatabase.GetShopItem(sid);
        if (!IsOffered(item)) return (false, null!);
        var price = (item.Prices ?? Array.Empty<ShopItemDatabase.ShopPrice>()).FirstOrDefault(p => p.PriceId == priceId);
        return price is null ? (false, null!) : (true, price);
    }

    // Legacy: by index (0-based), kept for older tooling.
    public static (bool found, ShopItemDatabase.CurrencyType currency, int price) GetPurchasePrice(int sid, int priceIndex = 0)
    {
        var item = ShopItemDatabase.GetShopItem(sid);
        if (!IsOffered(item) || priceIndex >= item.Prices.Length || priceIndex < 0)
        {
            return (false, 0, 0);
        }

        var price = item.Prices[priceIndex];
        var p = price.RebatePrice > 0 ? price.RebatePrice : price.Price;
        return (true, price.Currency, p);
    }

    public static (bool found, ShopItemDatabase.CurrencyType currency, int price) GetPurchasePriceById(int sid, int priceId)
    {
        var (found, price) = TryGetPriceById(sid, priceId);
        if (!found) return (false, 0, 0);
        var p = price.RebatePrice > 0 ? price.RebatePrice : price.Price;
        return (true, price.Currency, p);
    }

    public static (bool success, int totalPrice) CalculateTotalPrice(int sid, int quantity, int priceIndex = 0)
    {
        var (found, _, unitPrice) = GetPurchasePrice(sid, priceIndex);
        if (!found) return (false, 0);
        return (true, unitPrice * Math.Max(1, quantity));
    }

    private static Dictionary<string, object>? ConvertToRpcFormat(
        ShopItemDatabase.ShopItem item,
        long nowMs,
        HashSet<int>? currencySet,
        Func<int, int, int>? getPlayerPurchasedCount)
    {
        if (!IsOffered(item)) return null;
        var src = item.Prices;
        IEnumerable<ShopItemDatabase.ShopPrice> prices = src;
        if (currencySet is { Count: > 0 })
        {
            prices = prices.Where(p => currencySet.Contains((int)p.Currency));
        }

        var priceArr = prices
            .OrderBy(p => p.PriceId)
            .Select(p =>
            {
                var purchased = getPlayerPurchasedCount?.Invoke(item.Sid, p.PriceId) ?? 0;
                var remaining = p.AccomplishCount <= 0 ? 0 : Math.Max(0, p.AccomplishCount - purchased);

                return new Dictionary<string, object>
                {
                    { "priceId", p.PriceId },
                    { "currency", (int)p.Currency },
                    { "price", p.Price },
                    { "rebatePrice", p.RebatePrice },
                    { "canDiscount", p.RebatePrice <= 0 && p.Price > 1 },
                    { "sellState", p.SellState },
                    { "unitType", p.UnitType },
                    { "unit", p.Unit },
                    { "repeatDuration", p.RepeatDuration },
                    { "accomplishCount", p.AccomplishCount },
                    { "playerAccomplishCount", remaining },
                    { "isRenew", p.IsRenew },
                    { "isCardPrice", p.IsCardPrice },
                    { "isGive", p.IsGive },
                    { "vipLevel", p.VipLevel },
                    { "startDateTime", p.StartDateTime },
                    { "endDateTime", p.EndDateTime }
                };
            })
            .ToList();

        if (priceArr.Count == 0)
        {
            return null;
        }

        return new Dictionary<string, object>
        {
            { "sid", item.Sid },
            { "display", item.Display },
            { "resource", ShopItemDatabase.GetClientResource(item) },
            { "grade", item.Grade },
            { "type", (int)item.Type },
            { "subtype", item.Subtype },
            { "description", item.Description },
            { "level", item.Level },
            { "occupation", item.Occupation },
            { "avatar", item.Avatar ?? string.Empty },
            { "avatarLevel", item.AvatarLevel ?? 0 },
            { "now", nowMs },
            { "price", priceArr },
            { "quantity", item.Quantity },
            { "category", item.Category },
            { "isLimited", item.IsLimited ? 1 : 0 }
        };
    }

    private static HashSet<int>? ParseIntSet(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var set = new HashSet<int>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            {
                set.Add(v);
            }
        }
        return set;
    }
}
