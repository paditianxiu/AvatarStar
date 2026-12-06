using System.Globalization;
using AvatarStar.Server.Game.Resources;
using Luaon;
using Luaon.Linq;

namespace AvatarStar.Server.Game;

internal static class AvatarWorkshopAppearance
{
    // Lua tuple layouts from avatar.lua and sys/comFuc.lua. The channel count precedes nine RGB values.
    private static readonly int[] ChannelIndices = [3, 12, 7, 7, 30, 3, 3, 3, 3, 3, 3, 3, 3, 19, 18, 3, 3, 3];

    internal static bool TryRead(IReadOnlyDictionary<string, string> args, string avatarId, out Dictionary<string, object?> appearance)
    {
        appearance = new(StringComparer.Ordinal) { ["avatarId"] = avatarId };
        var hasPart = false;
        for (var i = 0; i < AvatarWorkshopCatalog.PartNames.Length; i++)
        {
            var name = AvatarWorkshopCatalog.PartNames[i];
            var raw = args.GetValueOrDefault(name);
            if (string.IsNullOrWhiteSpace(raw))
            {
                appearance[name] = "{}";
                continue;
            }

            // The client sends either one flat tuple or a table of flat tuples. Parse literals only.
            if (raw.Length > 8192 || raw.Count(c => c == '{') > 9) return false;
            try
            {
                if (ReadLiteral(LToken.Parse(raw)) is not object?[] values) return false;
                if (i < 8)
                {
                    if (values.Length > 0 && !IsPartTuple(values, i)) return false;
                }
                else if (values.Length > 8 || values.Any(value => value is not object?[] tuple || !IsPartTuple(tuple, i)))
                {
                    return false;
                }

                // Battle spawn packets also consume these parts as Lua table strings.
                appearance[name] = LuaSerializer.Serialize(values);
                hasPart |= values.Length > 0;
            }
            catch (Exception ex) when (ex is LuaTableReaderException or FormatException or ArgumentException or InvalidOperationException or OverflowException)
            {
                return false;
            }
        }

        return hasPart;
    }

    internal static string EditPayload(InventoryItem card)
    {
        var avatar = LuaSerializer.NormalizeJsonElement(card.Avatar);
        // Starter avatars can also be anonymous objects. Use the same wire representation as inventory.
        var parts = LToken.Parse(LuaSerializer.Serialize(avatar ?? new Dictionary<string, object?>())) as LTable;
        var ids = new Dictionary<string, object?>();
        var lines = new List<string> { "ok = 1" };
        for (var i = 0; i < AvatarWorkshopCatalog.PartNames.Length; i++)
        {
            var name = AvatarWorkshopCatalog.PartNames[i];
            var stored = parts?[name];
            try
            {
                // Old saves may contain a string with the Lua tuple instead of a table.
                var parsed = stored is LValue { Value: string raw } ? LToken.Parse(raw) : stored;
                if (parsed is not LTable table || ReadLiteral(table) is not object?[] array) continue;
                if (i < 8)
                {
                    if (!TryMakeEditTuple(array, i, out var id, out var tuple)) continue;
                    ids[name] = new[] { id };
                    lines.Add(name + " = " + LuaSerializer.Serialize(tuple));
                }
                else
                {
                    var layerIds = new List<int>();
                    var layers = new List<object?[]>();
                    // The decal editor addresses layers by row order. Keep that row even when a legacy icon is missing.
                    foreach (var value in array.Take(8))
                    {
                        if (value is not object?[] layer || !IsPartTuple(layer, i)) continue;
                        var found = TryMakeEditTuple(layer, i, out var id, out var tuple);
                        if (!found && i != 13) continue;
                        layerIds.Add(id);
                        layers.Add(tuple);
                    }
                    if (layers.Count == 0) continue;
                    ids[i == 16 ? "immobile_up" : i == 17 ? "immobile_down" : name] = layerIds;
                    lines.Add(name + " = " + LuaSerializer.Serialize(layers));
                }
            }
            catch (Exception ex) when (ex is LuaTableReaderException or FormatException or ArgumentException or InvalidOperationException or OverflowException)
            {
                // A malformed pre-existing part does not prevent editing the rest of the card.
            }
        }

        lines.Add("ids = " + LuaSerializer.Serialize(ids));
        return string.Join('\n', lines);
    }

    private static object? ReadLiteral(LToken token) => token switch
    {
        LTable table when table.FieldNames().Select((key, i) => Equals(key.Value, i + 1) ||
            Equals(key.Value, (long)i + 1) || Equals(key.Value, (double)i + 1)).All(valid => valid)
            => table.FieldValues().Select(ReadLiteral).ToArray(),
        LValue { Value: string or bool or long or int or double or decimal } scalar => scalar.Value,
        _ => throw new FormatException("Expected an avatar tuple")
    };

    private static bool IsPartTuple(object?[] tuple, int index)
    {
        var channelIndex = ChannelIndices[index];
        if (tuple.Length != channelIndex + 10 || tuple[0] is not string resource || resource.Length is 0 or > 120 ||
            !resource.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') || Number(tuple[1]) != index + 1)
            return false;

        if (index >= 8 && index != 13 && Number(tuple[2]) is not (0 or 1 or 2 or 3 or 4 or 5 or 6 or 7)) return false;
        var channels = Number(tuple[channelIndex]);
        return channels is 0 or 1 or 2 or 3 && tuple.Skip(channelIndex + 1).All(value => Number(value) is >= 0 and <= 255);
    }

    private static bool TryMakeEditTuple(object?[] source, int index, out int id, out object?[] tuple)
    {
        id = 0;
        tuple = [];
        if (!IsPartTuple(source, index)) return false;

        tuple = (object?[])source.Clone();
        var start = ChannelIndices[index] + 1;
        for (var i = start; i < tuple.Length; i++) tuple[i] = Number(tuple[i]) / 255d;
        id = AvatarWorkshopCatalog.FindPartId(index + 1, (string)source[0]!);
        return id > 0;
    }

    private static double Number(object? value) => value is int or long or double or decimal
        ? Convert.ToDouble(value, CultureInfo.InvariantCulture)
        : double.NaN;
}
