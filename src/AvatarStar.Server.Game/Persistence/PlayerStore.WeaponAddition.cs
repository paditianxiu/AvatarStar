using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal sealed partial class PlayerStore
{
    public sealed partial class PlayerState
    {
        internal const int WeaponAdditionGold = 1000;
        internal const string WeaponAdditionSteel = "wim_steel";
        internal const string WeaponAdditionComposite = "wim_composite";
        internal const string WeaponAdditionLock = "intensify_lock";

        internal string? TryModifyWeapon(string? pid, bool useLock, out WeaponUpgrades.Addition addition, out double maximum)
        {
            addition = default;
            maximum = 0;
            lock (_stateLock)
            {
                if (!TryLocateInventoryItem(pid, out var storage, out var slot, out var item) || item is null ||
                    !WeaponQuality.IsWeapon(item.Type, item.Subtype) || !Storages.TryGetValue(3, out var materials))
                    return "msgbox_common_num_1306";

                var properties = WeaponUpgrades.GetProperties(item.Subtype, WeaponUpgrades.GetTip(item));
                var active = WeaponUpgrades.ResolveAddition(item.AdditionMap, properties);
                var pool = properties.Where(property => (!useLock || active?.Name == property.Name) &&
                    WeaponUpgrades.Value(active, property.Name) < property.Maximum).ToArray();
                if (pool.Length == 0) return "msgbox_common_num_1306";
                if (Gp < WeaponAdditionGold) return "msgbox_common_backpack_02";

                var costs = useLock ? new[] { WeaponAdditionSteel, WeaponAdditionComposite, WeaponAdditionLock }
                    : new[] { WeaponAdditionSteel, WeaponAdditionComposite };
                var stacks = costs.Select(resource => materials.FirstOrDefault(pair =>
                    string.Equals(pair.Value.Resource, resource, StringComparison.OrdinalIgnoreCase) &&
                    GetItemCountForConsume(pair.Value) > 0)).ToArray();
                if (stacks.Any(stack => stack.Value is null)) return "msgbox_common_backpack_02";

                var pick = pool[Random.Shared.Next(pool.Length)];
                var previous = WeaponUpgrades.Value(active, pick.Name);
                // Captures give the cap. Use the reference server's 5–20% gain interval below the cap.
                var increase = pick.Name == WeaponUpgrades.Ammo ? 1 : pick.Maximum * (.05 + .15 * Random.Shared.NextDouble());
                if (pick.Name == WeaponUpgrades.Output) increase = Math.Max(1, Math.Round(increase));
                addition = new WeaponUpgrades.Addition(pick.Name, Math.Min(pick.Maximum, previous + increase));
                maximum = pick.Maximum;
                foreach (var stack in stacks) ConsumeGemStack(materials, stack.Key, stack.Value, 1);
                Gp -= WeaponAdditionGold;
                Storages[storage][slot] = item with { AdditionMap = new Dictionary<string, double> { [addition.Name] = addition.Value } };
                return null;
            }
        }
    }
}
