using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;

internal static class WeaponUpgradeTests
{
    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var manager = new PracticeRoomManager();
        var player = store.CreateCharacter(79, "Weapon upgrade", 0, config);
        var target = store.CreateCharacter(80, "Upgrade target", 0, config);
        using var lobby = await InventoryActionsTests.LobbySocket.Connect(store, manager, player.Character.Id, 79);
        var item = Grant(2, 1, 20001, "smg_01");
        check(player.TrySetHotKeySlot(1, item.Pid) && player.TryApplyRefitProgress(item.Pid, 1000, 10),
            "a reinforced rifle enters the loadout by instance ID");
        var tooltip = await lobby.Rpc("tip_player_item", ("pid", item.Pid));
        check(OutputMatches(tooltip, 180, 18, 0), "the rifle tip shows 180 base and +18 reinforcement damage in slot two");
        check(PracticeRoomChannelProtocol.ResolveGameWeaponDamage(Equipped()) == 198,
            "the battle rifle resolves the same +10 enhancement as its tooltip");

        var panel = await Modify("weapon_addition_material");
        check(panel.Contains("costGP = 1000") && panel.Contains("intensify_lock") && panel.Contains("wim_steel") &&
              panel.Contains(WeaponUpgrades.CriticalRate) && !panel.Contains(WeaponUpgrades.BlastRadius),
            "the native rifle modification panel can load the right materials and property pool");
        var bag = player.Storages[2];
        var slot = bag.Single(entry => entry.Value.Pid == item.Pid).Key;
        Grant(3, 301, 458, "intensify_lock"); // Old lock SID with the same resource.
        player.Gp = 10000;
        Grant(3, 300, 109, "wim_steel", 2);
        Grant(3, 300, 111, "wim_composite", 2);
        var steel = player.GetStorageResourceCount(3, "wim_steel");
        var composite = player.GetStorageResourceCount(3, "wim_composite");
        var lockedWithoutProperty = await Modify("weapon_add_property", "1");
        check(lockedWithoutProperty.Contains("error =") && player.Gp == 10000 &&
            player.GetStorageResourceCount(3, "intensify_lock") == 1, "locking requires an existing property and does not spend materials when invalid");
        var unlocked = await Modify("weapon_add_property");
        check(unlocked.Contains("propertyMaxValueMap") && bag[slot].AdditionMap?.Count == 1 && player.Gp == 9000 &&
            player.GetStorageResourceCount(3, "wim_steel") == steel - 1 &&
            player.GetStorageResourceCount(3, "wim_composite") == composite - 1 &&
            player.GetStorageResourceCount(3, "intensify_lock") == 1,
            "unlocked changes roll one property and use one of each material and 1000 gold");
        SetAddition(WeaponUpgrades.Output, 9);
        var locked = await Modify("weapon_add_property", "1");
        var bonus = (int)bag[slot].AdditionMap![WeaponUpgrades.Output];
        check(locked.Contains(WeaponUpgrades.Output) && bonus is > 9 and <= 18 && player.Gp == 8000 &&
            player.GetStorageResourceCount(3, "intensify_lock") == 0,
            "locked changes improve the current property and accept the old lock SID");
        var failed = await Modify("weapon_add_property", "1");
        check(failed.Contains("error =") && player.Gp == 8000 && (int)bag[slot].AdditionMap![WeaponUpgrades.Output] == bonus &&
            player.GetStorageResourceCount(3, "wim_steel") == steel - 2,
            "missing lock leaves the wallet, materials and previous roll intact");
        var lockOffer = await lobby.Rpc("shop_item_list", ("t", "3"), ("st", "301"), ("category", "7"),
            ("p", "1"), ("pageSize", "1"), ("currency", "1,2,4"));
        var lockPrice = ShopItemDatabase.GetShopItem(20627)!.Prices!
            .First(price => price.Currency == ShopItemDatabase.CurrencyType.Diamond);
        check(lockOffer.Contains("sid=20627,") && lockOffer.Contains("display=\"属性锁\"") &&
              lockOffer.Contains("resource=\"intensify_lock\"") && lockOffer.Contains($"priceId={lockPrice.PriceId},"),
            "weapon modification quick-buy quotes the attribute lock and its price");
        player.Mb = 1000;
        var lockPurchase = await lobby.Rpc("shop_buy", ("buy", $"3,301,20627,{lockPrice.PriceId};"));
        var purchasedLocks = player.GetStorageResourceCount(3, "intensify_lock");
        var refreshedPanel = await Modify("weapon_addition_material");
        check(lockPurchase.StartsWith("ok = 1") && purchasedLocks > 0 &&
              refreshedPanel.Contains($"ownPropertyLockNum = {purchasedLocks}\n") &&
              player.GetStorageResourceCount(3, "intensify_unchain") == 0,
            "buying the quoted lock grants the material and refreshes the modification panel count");
        SetAddition(WeaponUpgrades.Output, 18);
        var capped = await Modify("weapon_add_property", "1");
        check(capped.Contains("error =") && player.Gp == 8000 && player.GetStorageResourceCount(3, "intensify_lock") == purchasedLocks,
            "a locked, capped property spends nothing");

        SetAddition(WeaponUpgrades.Output, bonus);
        tooltip = await lobby.Rpc("tip_player_item", ("pid", item.Pid));
        var shopTip = await lobby.Rpc("tip_sys_item", ("sid", "20001"));
        check(OutputMatches(tooltip, 180, 18, bonus) && OutputMatches(shopTip, 180, 0, 0),
            $"green and orange output numbers are separate and only on the owned rifle ({OutputLine(tooltip)})");
        var reloaded = PlayerStore.PlayerState.FromSnapshot(JsonSerializer.Deserialize<PlayerStateSnapshot>(JsonSerializer.Serialize(player.ToSnapshot()))!);
        check(PracticeRoomChannelProtocol.ResolveGameWeaponDamage(reloaded.GetGameLoadoutItems().Single(weapon => weapon.Slot == 1)) == 198 + bonus,
            "the saved loadout restores both weapon upgrades");

        var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "weapon upgrades", "LEVEL01", false,
            "", 1, 1, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
        room.RoomState = 2;
        room.TryUpsertMember(new(target.Character.Id, target.Character.Name, 30, 0, 0, 0, 0), out var targetMember);
        targetMember.SlotIndex = 9;
        var (source, uid) = Join(player, 0);
        var (enemy, enemyUid) = Join(target, 1);
        try
        {
            var weapon = Equipped();
            var damage = PracticeRoomChannelProtocol.ResolveGameWeaponDamage(weapon);
            using var shot = new PacketWriter();
            shot.WriteByte(0);
            for (var i = 0; i < 5; i++) shot.WriteShort(0);
            shot.WriteByte(1);
            shot.WriteFloat(1);
            shot.WriteFloat(0);
            shot.WriteFloat(0);
            shot.WriteByte(enemyUid);
            await (Task)typeof(PracticeRoomChannelProtocol).GetMethod("HandlePacket106GameActionPoseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(source, [new PacketReader(shot.ToBuffer())])!;
            var armor = target.GetCombatAttributes().Armor;
            var penetration = player.GetCombatAttributes().ArmorPenetration;
            check(manager.TryGetGamePlayerHealth(room.RoomId, enemyUid, out var health, out var max) &&
                (max - health == PlayerStore.ApplyArmorToDamage(damage, armor, penetration) ||
                 max - health == PlayerStore.ApplyArmorToDamage(2 * damage, armor, penetration)),
                "an actual shot uses the reinforced and modified rifle damage, with ordinary critical and armor processing");
        }
        finally
        {
            manager.UnregisterGameChannel(room.RoomId, source, out _);
            manager.UnregisterGameChannel(room.RoomId, enemy, out _);
        }

        var baseWeapon = Equipped() with { AdditionMap = null };
        var baseline = PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(baseWeapon);
        check(Stats(WeaponUpgrades.Ammo, 2).AmmoOneClip == baseline.AmmoOneClip + 2 &&
            Stats(WeaponUpgrades.FireSpeed, .02).FireTime < baseline.FireTime &&
            Stats(WeaponUpgrades.Spread, .04).ShotSpread < baseline.ShotSpread &&
            Stats(WeaponUpgrades.Cooldown, .2).CoolDown < baseline.CoolDown &&
            Stats(WeaponUpgrades.Range, 120).Range > baseline.Range &&
            PracticeRoomChannelProtocol.ResolveGameWeaponHitRule(With(WeaponUpgrades.CriticalRate, .006)).CriticalRate >
                PracticeRoomChannelProtocol.ResolveGameWeaponHitRule(baseWeapon).CriticalRate,
            "clip, fire interval, spread, cooldown, range and critical rate reach their battle properties");
        var launcher = baseWeapon with { Subtype = 14, Resource = "grenadelauncher_01", Sid = 20352,
            AdditionMap = new Dictionary<string, double> { [WeaponUpgrades.BlastRadius] = .45 } };
        check(Math.Abs(PracticeRoomChannelProtocol.ResolveExplosionRadius(launcher, BlastKind.Launcher) - 4.95f) < .001 &&
            PracticeRoomChannelProtocol.ResolveGameWeaponDamage(launcher) == 355,
            "grenade launcher explosions read the modified 3D radius and receive enhancement damage");

        Task<string> Modify(string rpc, string useLock = "0") => lobby.Rpc(rpc, ("pid", item.Pid), ("usedPropertyLock", useLock));
        void SetAddition(string name, double value) => bag[slot] = bag[slot] with { AdditionMap = new Dictionary<string, double> { [name] = value } };
        InventoryItem Grant(int type, int subtype, int sid, string resource, int quantity = 1)
        {
            if (!player.TryGrantInventoryItem(type, subtype, 5, sid, resource, quantity, 1, quantity)) throw new InvalidOperationException(resource);
            return player.Storages[type].Values.First(value => value.Resource == resource && value.Sid == sid);
        }
        PlayerStore.PlayerState.GameLoadoutItem Equipped() => player.GetGameLoadoutItems().Single(value => value.Slot == 1);
        PlayerStore.PlayerState.GameLoadoutItem With(string name, double value) => baseWeapon with { AdditionMap = new Dictionary<string, double> { [name] = value } };
        PracticeRoomChannelProtocol.GameWeaponRuntimeStats Stats(string name, double value) => PracticeRoomChannelProtocol.ResolveGameWeaponRuntimeStats(With(name, value));
        (PracticeRoomChannelProtocol, byte) Join(PlayerStore.PlayerState state, byte team)
        {
            var channel = new PracticeRoomChannelProtocol(manager, store, _ => Task.CompletedTask, IPAddress.Loopback, "upgrade-test");
            var local = manager.RegisterGameChannel(room.RoomId, channel, state.Character.Id, state.Character.Name);
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(PracticeRoomChannelProtocol).GetField("_currentGameRoom", flags)!.SetValue(channel, room);
            typeof(PracticeRoomChannelProtocol).GetField("_currentCharacterId", flags)!.SetValue(channel, (long)state.Character.Id);
            typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", flags)!.SetValue(channel, local);
            manager.ConfigureBattlePlayer(room.RoomId, local, team, state);
            return (channel, local);
        }
        static string OutputLine(string value) => value.Split('\n').FirstOrDefault(line => line.StartsWith("output =")) ?? "";
        static bool OutputMatches(string payload, int basis, int green, int orange)
        {
            var line = OutputLine(payload);
            var values = Regex.Matches(line, @"\bnil\b|\d+(?:\.\d+)?").Select(match =>
                match.Value == "nil" ? 0d : double.Parse(match.Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            return values.Length > 0 && values[0] == basis && values.ElementAtOrDefault(1) == green && values.ElementAtOrDefault(2) == orange;
        }
    }
}
