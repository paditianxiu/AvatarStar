using System.Text.Json;

namespace AvatarStar.Server.Game.Config;

internal static class VentureMapCatalog
{
    internal sealed record Map(string MapInfoKey, int Level, int MinCount, int MaxCount, int VenturePower, int FitnessConsumer);

    private static readonly Lazy<Dictionary<string, Map>> Maps = new(() =>
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Config", "expedition_maps.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return document.RootElement.EnumerateObject()
            .Where(entry => entry.Value.ValueKind == JsonValueKind.Object)
            .ToDictionary(entry => entry.Name, entry => entry.Value.Deserialize<Map>(options)!);
    });

    internal static bool TryGet(long id, out Map map) => Maps.Value.TryGetValue(
        id.ToString(System.Globalization.CultureInfo.InvariantCulture), out map!);
}
