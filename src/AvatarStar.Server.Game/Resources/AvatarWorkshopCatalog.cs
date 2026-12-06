using System.Text.Json;
using Serilog;

namespace AvatarStar.Server.Game.Resources;

internal static class AvatarWorkshopCatalog
{
    internal static readonly string[] PartNames =
    [
        "skin", "eye", "mouth", "nose", "ear", "beard", "hair", "helmet", "underwear", "outerwear",
        "trousers", "glove", "shoes", "decal", "movable", "immobile", "immobileUp", "immobileDown"
    ];

    // Client list indices, avatar animation positions, and asset names are separate fields.
    private static readonly int[] PosePositions = [0, 1, 2, 3, 4, 5, 6, 8, 9];
    internal const int CurrencyPrice = 149;
    private const int PageSize = 15;
    private static readonly Lazy<Dictionary<int, Part[]>> Parts = new(LoadParts);

    internal static string PosePayload() =>
        "price = {{currency=4,num=" + CurrencyPrice + "},{currency=2,num=" + CurrencyPrice + "}}\nlist = " +
        LuaSerializer.SerializeSequential(PosePositions.Select((position, index) => new
        {
            poseId = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            resource = $"Custom_{position:00}",
            position
        }));

    internal static bool TryGetPosePosition(int poseId, out int position)
    {
        position = 0;
        if (poseId < 1 || poseId > PosePositions.Length) return false;
        position = PosePositions[poseId - 1];
        return true;
    }

    internal static int FindPartId(int partId, string resource) =>
        Parts.Value.GetValueOrDefault(partId)?.FirstOrDefault(entry => entry.Resource == resource)?.Id ?? 0;

    internal static string PartPayload(int partId, int requestedPage, int requestedSize, int selectedId)
    {
        var size = requestedSize <= 0 ? PageSize : Math.Min(requestedSize, PageSize);
        var entries = Parts.Value.GetValueOrDefault(partId) ?? [];
        var selectedIndex = selectedId <= 0 ? -1 : Array.FindIndex(entries, entry => entry.Id == selectedId);
        var pages = Math.Max(1, (entries.Length + size - 1) / size);
        var page = selectedIndex >= 0 ? selectedIndex / size + 1 : Math.Clamp(requestedPage, 1, pages);
        var position = selectedIndex >= 0 ? selectedIndex % size + 1 : 0;
        var (channels, colors) = Defaults(partId);
        var list = LuaSerializer.SerializeSequential(entries.Skip((page - 1) * size).Take(size).Select(entry => new
        {
            id = entry.Id,
            value = partId == 5
                ? new object[] { entry.Resource, 1, channels }.Concat(colors.Cast<object>()).ToArray()
                : new object[] { entry.Resource, channels }.Concat(colors.Cast<object>()).ToArray()
        }));

        return $"page = {page}\npages = {pages}\npartId = {partId}\nsize = {size}\ntotal = {entries.Length}\n" +
            $"position = {position}\nsysAvatarPartId = {(selectedIndex >= 0 ? selectedId : 0)}\nlist = {list}";
    }

    // The ear has an extra engine argument before the channel count. Other parts use {asset, channels, RGB...}.
    private static (int Channels, int[] Colors) Defaults(int partId) => partId switch
    {
        1 => (1, [214, 176, 152, 0, 0, 0, 0, 0, 0]),
        2 => (3, [40, 25, 25, 60, 96, 150, 224, 232, 236]),
        3 => (2, [124, 62, 56, 194, 96, 90, 0, 0, 0]),
        4 => (1, [212, 174, 150, 0, 0, 0, 0, 0, 0]),
        5 => (3, [210, 172, 148, 196, 158, 138, 176, 138, 120]),
        6 => (1, [62, 50, 44, 0, 0, 0, 0, 0, 0]),
        7 => (3, [62, 46, 36, 156, 114, 82, 202, 172, 142]),
        8 => (3, [112, 118, 128, 206, 208, 212, 92, 98, 108]),
        14 => (1, [206, 206, 206, 0, 0, 0, 0, 0, 0]),
        16 => (2, [138, 140, 148, 200, 200, 206, 0, 0, 0]),
        15 or 17 or 18 => (3, [142, 144, 152, 204, 204, 210, 112, 112, 122]),
        _ => (3, [188, 190, 196, 232, 234, 238, 150, 152, 162])
    };

    private static Dictionary<int, Part[]> LoadParts()
    {
        // IDs preserve the reference catalog's indices. Missing icons are omitted without renumbering.
        var path = Path.Combine(AppContext.BaseDirectory, "Resources", "avatar_parts.json");
        try
        {
            var groups = JsonSerializer.Deserialize<Dictionary<int, Dictionary<int, string>>>(File.ReadAllText(path));
            return groups?.ToDictionary(group => group.Key, group => group.Value.OrderBy(entry => entry.Key)
                .Select(entry => new Part(entry.Key, entry.Value)).ToArray()) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning(ex, "Could not load the avatar workshop catalog from {Path}", path);
            return [];
        }
    }

    private sealed record Part(int Id, string Resource);
}
