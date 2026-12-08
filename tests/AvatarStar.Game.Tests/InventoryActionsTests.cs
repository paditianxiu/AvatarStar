using System.Net;
using System.Net.Sockets;
using System.Reflection;
using AvatarStar.Server;
using AvatarStar.Server.Game;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Game.Resources;
using AvatarStar.Server.Utilities;
using Luaon.Linq;

internal static class InventoryActionsTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static async Task Run(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        await CheckCharacterSelectionStatsAsync(config, check);
        await CheckCardInheritanceAsync(config, check);

        var manager = new PracticeRoomManager();
        var store = new PlayerStore();
        var player = store.CreateCharacter(1, "测试角色", 0, config);
        var observer = store.CreateCharacter(2, "Observer", 0, config);
        player.Gp = player.Mb = player.Tb = 100_000; // Fixture funds for purchase, socketing and refit.
        foreach (var sid in new[] { 109, 111 })
        {
            var material = ShopItemDatabase.GetShopItem(sid)!;
            player.TryGrantInventoryItem(3, material.Subtype, material.Grade, sid, material.Resource, 1, 1, 1,
                category: sid == 109 ? 108 : 110);
        }
        using var sending = await LobbySocket.Connect(store, manager, player.Character.Id, 1);
        using var receiving = await LobbySocket.Connect(store, manager, observer.Character.Id, 2);

        typeof(GameClient).GetField("_accountDataLoaded", Private)!.SetValue(sending.Client, true);
        var pets = await sending.Rpc("sys_pet_list", ("p", "1"), ("pageSize", "5"));
        var warehouse = await sending.Rpc("player_pet_open");
        typeof(GameClient).GetField("_accountDataLoaded", Private)!.SetValue(sending.Client, false);
        check(pets == player.BuildPetCatalogue(1) && warehouse == player.BuildPetWarehouse(1),
            "lobby RPC routes the pet catalogue and warehouse to their actual payload builders");

        foreach (var storageType in new[] { 5, 6 })
        {
            var avatarCard = player.Storages[storageType][1];
            var tip = await sending.Rpc("tip_player_avatar", ("t", storageType.ToString()), ("pid", avatarCard.Pid));
            check(tip.Contains($"id = \"{avatarCard.Pid}\"") && tip.Contains("type = 5\n") &&
                  tip.Contains("avatar = {") && tip.Contains("slots = {") && !tip.Contains("error ="),
                $"hovering a card in avatar storage {storageType} returns its tooltip");
        }
        var checkinTip = await sending.Rpc("tip_sys_checkin_reward", ("rewardId", "1"));
        check(checkinTip.StartsWith("ok = 1\n") && checkinTip.Contains("leechdom_cardiac"),
            "previewing a check-in reward returns its item details");

        await CheckGesturesAsync();

        var originalLevel = player.Character.Level;
        player.Character = player.Character with { Level = 30 };
        var socketCard = player.GetEquippedAvatarItem()!;
        var startingForce = player.GetTotalBattleForce();
        var startingArmor = player.GetCombatAttributes().Armor;
        var startingGold = player.Gp;
        var gem = ShopItemDatabase.GetShopItem(58)!;
        var jewel = ShopItemDatabase.GetShopItem(70312)!;
        var gemAndJewelList = await sending.Rpc("shop_item_list", ("t", "3"), ("st", "302,303"), ("pageSize", "100"));
        check(gemAndJewelList.Contains("gem_yellow02") && gemAndJewelList.Contains("gem2_11"), "shop lists gems and jewelry");
        var boughtStones = await sending.Rpc("shop_buy", ("buy", $"3,302,{gem.Sid},{gem.Prices!.Single().PriceId},2;3,303,{jewel.Sid},{jewel.Prices!.Single().PriceId},1"));
        check(boughtStones.StartsWith("ok = 1"), "published gem and jewelry SKUs are purchasable");
        var gemStack = player.Storages[3].Values.Single(x => x.Sid == 58);
        var jewelStack = player.Storages[3].Values.Single(x => x.Sid == 70312);
        var storeTip = await sending.Rpc("tip_sys_item", ("sid", "70312"));
        var ownedTip = await sending.Rpc("tip_player_item", ("pid", jewelStack.Pid));
        check(new[] { storeTip, ownedTip }.All(x => x.Contains("+65护甲") && x.Contains("battleForce = 42") && x.Contains("plusMap = {")),
            "store and owned jewelry tooltips show the same tier");
        var stonesPanel = await sending.Rpc("storage_item_filter", ("t", "3"), ("subType", "301,1;302,;303,;"), ("s", "100"));
        check(stonesPanel.Contains("gem_yellow02") && stonesPanel.Contains("gem2_11"), "client's exact socket bag filter sees both purchases");
        var notOwned = await sending.Rpc("medal_enchase", ("aid", "9000999"), ("pos", $"0,{gemStack.Pid};"));
        var locked = await sending.Rpc("medal_enchase", ("aid", socketCard.Pid), ("pos", $"0,{gemStack.Pid};1,{jewelStack.Pid};"));
        check(notOwned != "error=nil" && locked != "error=nil" && player.FindInventoryItemByPid(gemStack.Pid)?.Quantity == 2,
            "foreign cards and batched requests with a locked socket do not consume items");
        var enchased = await sending.Rpc("medal_enchase", ("aid", socketCard.Pid), ("pos", $"0,{gemStack.Pid};2,{jewelStack.Pid};"));
        check(enchased == "error=nil" && player.FindInventoryItemByPid(gemStack.Pid)?.Quantity == 1 &&
            player.FindInventoryItemByPid(jewelStack.Pid) is null && player.GetCombatAttributes().Armor == startingArmor + 85 &&
            player.GetTotalBattleForce() == startingForce + 54, "equipped socket bonuses consume one item each and give armor and battle force");
        var slotsPayload = await sending.Rpc("get_avatar_slot_list", ("aid", socketCard.Pid));
        var slottedTip = await sending.Rpc("tip_player_avatar", ("pid", socketCard.Pid));
        var equippedDetail = await sending.Rpc("player_detail");
        check(slotsPayload.Contains("gem2_11") && slotsPayload.Contains("gem_yellow02") &&
              slottedTip.Contains("armorGem = 85") && slottedTip.Contains("recoveryGem = 14") &&
              equippedDetail.Contains($"armor_p = {startingArmor + 85}"), "slot payload, card tooltip and character panel agree");
        var serialized = System.Text.Json.JsonSerializer.Serialize(player.ToSnapshot());
        var socketRestored = PlayerStore.PlayerState.FromSnapshot(System.Text.Json.JsonSerializer.Deserialize<PlayerStateSnapshot>(serialized)!);
        check(socketRestored.GetCombatAttributes().Armor == startingArmor + 85 && socketRestored.GetTotalBattleForce() == startingForce + 54,
            "socketed stones survive JSON save and reload");
        var differentCard = socketRestored.Storages[6].Values.First(x => x.Pid != socketCard.Pid);
        check(socketRestored.EquipAvatarCard(differentCard.Pid) && socketRestored.GetCombatAttributes().Armor == startingArmor,
            "switching cards removes the previous card's gem bonuses");
        var removalQuote = await sending.Rpc("medal_extirpate_info", ("aid", socketCard.Pid), ("pos", "2"));
        var priceBeforeRemoval = player.Gp;
        var removed = await sending.Rpc("medal_extirpate", ("aid", socketCard.Pid), ("pos", "2"), ("currency", "1"));
        var removedAgain = await sending.Rpc("medal_extirpate", ("aid", socketCard.Pid), ("pos", "2"), ("currency", "1"));
        check(removalQuote.Contains("extirpate_need_gp=1000") && removalQuote.Contains("extirpate_own_num=0") && removed == "error=nil" &&
            removedAgain != "error=nil" && player.Gp == priceBeforeRemoval - 1000 &&
            player.Storages[3].Values.Count(x => x.Sid == 70312) == 1 && player.GetCombatAttributes().Armor == startingArmor + 20,
            "extracting a jewel charges once, restores the item and removes its stats");
        var drillDefinition = ShopItemDatabase.GetShopItem(20629)!;
        var quickBuyDrill = await sending.Rpc("shop_item_list", ("t", "3"), ("st", "301"), ("category", "1"),
            ("p", "1"), ("pageSize", "1"), ("currency", "1,2,4"));
        var legacyDrill = await sending.Rpc("shop_item_list", ("category", "301"), ("pageSize", "1"), ("currency", "1,2,4"));
        check(quickBuyDrill.Contains("intensify_notch") && legacyDrill.Contains("intensify_notch") &&
              quickBuyDrill.Contains("t = 3\n"), "the native quick-buy selectors return the drill offer");
        var drillPurchase = await sending.Rpc("shop_buy", ("buy", $"3,301,{drillDefinition.Sid},{drillDefinition.Prices![0].PriceId};"));
        var drillCount = await sending.Rpc("player_item_count", ("t", "3"), ("st", "301"), ("category", "1"));
        check(drillPurchase.StartsWith("ok = 1") && drillCount.Contains("count = 1\n"),
            "the quick-buy drill completes a shop purchase and refreshes the opening panel count");
        var drillGold = player.Gp;
        var drillReply = await sending.Rpc("avatar_slot_create", ("aid", socketCard.Pid), ("slotNum", "1"));
        check(drillReply == "isSuccess=\"Y\"" && player.Gp == drillGold - 5000 &&
              player.CountStorageItems(3, 0, 301, 1) == 0 && player.FindGemSocketCard(socketCard.Pid)?.OpenGemSlotMask == 2,
            "opening a locked socket consumes the drill and enables the chosen position");
        _ = player.RemoveSocketGem(socketCard.Pid, 0, 1);
        player.Gp = startingGold;
        player.Character = player.Character with { Level = originalLevel };

        var wing = Grant(2, 102, "wing23_indie", 20060, display: "翅膀 23", grade: 1);
        var wingTip = await sending.Rpc("tip_player_item", ("pid", wing.Pid));
        var shopWingTip = await sending.Rpc("tip_sys_item", ("sid", "20060"));
        check(new[] { wingTip, shopWingTip }.All(tip => tip.Contains("超耐热聚能推进器") &&
              tip.Contains("原地起飞") && tip.Contains("battleForce = 220") &&
              tip.Contains("ventureForce = 110") && tip.Contains("level = 10") &&
              tip.Contains("grade = 5") && tip.Contains("'wing23_indie','wing23','wing23'")),
            "legacy equipped wing and shop use the reference device identity and equipment stats");

        var ring = Grant(2, 103, "ring54_indie", 1607, display: "恶魔南瓜头戒指II", grade: 4);
        foreach (var ringTip in new[]
        {
            await sending.Rpc("tip_sys_item", ("sid", "1607")),
            await sending.Rpc("tip_player_item", ("pid", ring.Pid))
        })
        {
            check(ringTip.Contains("battleForce = 40\n") && ringTip.Contains("ventureForce = 20\n") &&
                  ringTip.Contains("plusMap = {") && ringTip.Contains("armor"),
                "shop and owned ring tips send the reference variant's attributes and battle force");
        }
        var originalForce = player.GetBattleForceTotals();
        check(player.EquipInventoryItem(ring.Pid, 2), "ring equips for lobby RPCs");
        var characterDetails = await sending.Rpc("player_detail");
        var force = await sending.Rpc("player_battle_force_get");
        check(characterDetails.Contains("armor_p = 35,") && characterDetails.Contains("arp_p = 16,") &&
              characterDetails.Contains("recoveryCapacity_v = 17,") &&
              force.Contains($"wf = {originalForce.EquipmentBattle + 40}\n") &&
              force.Contains($"bwf = {originalForce.WeaponBattle}\n") &&
              force.Contains($"pv = {originalForce.EquipmentVenture + 20}\n"),
            "equipped ring affects character details and equipment battle force immediately");
        player.UnequipInventoryItem(2);

        var flight = typeof(PracticeRoomChannelProtocol).GetMethod("ResolveCharacterFlyMotionProfile",
            BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null,
            [new PlayerStore.PlayerState.GameIndependentTrinketItem[] { new(1, wing.Resource, wing) }])!;
        var flightType = flight.GetType();
        check((string)flightType.GetProperty("Name")!.GetValue(flight)! == "device" &&
              (float)flightType.GetProperty("RiseInitialVelocityY")!.GetValue(flight)! == 3.3f &&
              (float)flightType.GetProperty("TotalTime")!.GetValue(flight)! == 8f,
            "wing23 uses the reference thruster rise and flight profile");

        var starter = player.Storages[2].Values.First(player.IsStarterWeapon);
        check(player.IsStarterWeapon(starter with { IsStarterWeapon = false }), "legacy original weapon protected");
        // Use a catalog grade-5 purchase to exercise both material grants and rollback.
        var spare = Grant(2, 1, "smg_21", 20019);
        var equipped = Grant(2, starter.Subtype, starter.Resource, starter.Sid);
        player.EquipInventoryItem(equipped.Pid, 2);
        var oddsAndEnds = Grant(3, 100, "loudspeaker_disabled", 20599);
        var speaker = Grant(3, 100, "loudspeaker_gold", 20600, 2);
        var secondStack = Grant(3, 100, "loudspeaker_blue", 20598);
        long Material(string resource) => player.Storages[3].Values.Single(item => item.Resource == resource).Quantity;
        long MaterialTotal() => Material("wim_steel") + Material("wim_composite");
        var materials = MaterialTotal();

        var reply = await sending.Rpc("weapon_decomposition", ("itemId", starter.Pid), ("itemType", "2"));
        check(reply.Contains("conditionkey_182") && player.FindInventoryItemByPid(starter.Pid) is not null,
            "single decomposition rejects the original weapon without removing it");
        reply = await sending.Rpc("weapon_decomposition", ("itemIds", $"{spare.Pid};{spare.Pid};{equipped.Pid};{speaker.Pid};999999;"), ("itemType", "2"));
        check(reply.Contains("done=1\n") && reply.Contains("skipped=3\n") && reply.Contains("list={{") &&
              (reply.Contains("wim_steel") ^ reply.Contains("wim_composite")) && reply.Contains("prizeId"),
            "batch decomposition reports successes and skips and returns one material per piece");
        check(player.FindInventoryItemByPid(spare.Pid) is null && player.FindInventoryItemByPid(equipped.Pid) is not null &&
              MaterialTotal() == materials + 5, "duplicate PIDs yield five materials and equipped or unrelated items are preserved");

        var weapon = Grant(2, 1, "smg_21", 20019);
        var gear = Grant(2, 103, "ring54_indie", 1607);
        var salvageStacks = player.Storages[3].Values.Where(item => item.Resource is "wim_steel" or "wim_composite").ToArray();
        foreach (var stack in salvageStacks)
            player.Storages[3][stack.Slot] = stack with { Quantity = long.MaxValue, Unit = long.MaxValue };
        reply = await sending.Rpc("weapon_decomposition", ("itemId", weapon.Pid), ("itemType", "2"));
        check(reply.Contains("conditionkey_183") && player.FindInventoryItemByPid(weapon.Pid) is not null &&
              salvageStacks.All(stack => Material(stack.Resource) == long.MaxValue), "failed material grant preserves the source and its reward stacks");
        foreach (var stack in salvageStacks) player.Storages[3][stack.Slot] = stack;
        reply = await sending.Rpc("weapon_decomposition", ("itemIds", $"{{'{weapon.Pid}','{gear.Pid}'}}"), ("itemType", "2"));
        check(reply.Contains("done=2\n") && player.FindInventoryItemByPid(weapon.Pid) is null &&
              player.FindInventoryItemByPid(gear.Pid) is null && MaterialTotal() == materials + 10 + gear.Grade,
            "the same equipment batch can decompose weapons and rings and preserve each material quantity");

        var salvageGem = Grant(3, 302, "gem_red03", ShopItemDatabase.GetAllShopItems().Values.Single(x => x.Resource == "gem_red03").Sid, 3);
        var rawStone = Grant(3, 302, "gem01", 999908, grade: 1);
        var gift = Grant(3, 109, "libao02", 443, 2);
        reply = await sending.Rpc("weapon_decomposition", ("itemIds", $"{salvageGem.Pid};{gift.Pid};{rawStone.Pid};{speaker.Pid};"), ("itemType", "3"));
        check(reply.Contains("done=2\nskipped=2\n") && reply.Contains("wim_abrasive") && reply.Contains("avatar_design01") &&
              player.FindInventoryItemByPid(salvageGem.Pid)?.Quantity == 2 && player.FindInventoryItemByPid(gift.Pid)?.Quantity == 1 &&
              player.FindInventoryItemByPid(rawStone.Pid) is not null && player.FindInventoryItemByPid(speaker.Pid)?.Quantity == 2 &&
              player.GetStorageResourceCount(3, "wim_abrasive") == 20,
            "a props batch consumes one eligible unit per selection and grants the reference gem and gift rewards");
        var rewardTip = await sending.Rpc("tip_sys_decomposition_prize", ("prizeId", "624011"));
        check(rewardTip.Contains("wim_abrasive"), "the result window can resolve the returned essence tooltip");

        var defaultCard = player.Storages[5][1];
        var salvageCard = Grant(5, 1, "humancard", 999801, display: "Batch card");
        var otherCard = Grant(5, 1, "herocard", 999802, display: "Discarded card");
        salvageCard = salvageCard with { SocketedGems = new Dictionary<int, InventoryItem> { [1] = salvageGem with { Quantity = 1, Unit = 1, IsBind = "Y" } } };
        player.Storages[5][salvageCard.Slot] = salvageCard;
        reply = await sending.Rpc("weapon_decomposition", ("itemIds", $"{salvageCard.Pid};{defaultCard.Pid};"), ("itemType", "5"));
        check(reply.Contains("done=1\nskipped=1\n") && reply.Contains("gem_red03") &&
              player.FindInventoryItemByPid(salvageCard.Pid) is null && player.FindInventoryItemByPid(defaultCard.Pid) is not null &&
              player.Storages[3].Values.Any(x => x.Resource == salvageGem.Resource && x.IsBind == "Y" && x.Quantity == 1),
            "card decomposition returns sockets to the props warehouse and protects the default card");
        reply = await sending.Rpc("storage_remove", ("pids", $"{otherCard.Pid};{defaultCard.Pid};{speaker.Pid};"), ("t", "5"));
        check(reply.Contains("done=1\nskipped=2\n") && reply.Contains("error=nil") &&
              player.FindInventoryItemByPid(otherCard.Pid) is null && player.FindInventoryItemByPid(speaker.Pid) is not null,
            "card trash skips the default and a PID in another warehouse");
        reply = await sending.Rpc("storage_remove", ("pid", "999999"), ("t", "3"), ("slot", salvageGem.Slot.ToString()));
        check(reply.StartsWith("error=") && player.FindInventoryItemByPid(salvageGem.Pid)?.Quantity == 2,
            "stale trash requests do not remove the replacement in the same slot");
        reply = await sending.Rpc("storage_remove", ("pids", $"{salvageGem.Pid};{rawStone.Pid};"), ("t", "3"));
        check(reply.Contains("done=2\nskipped=0\n") && player.FindInventoryItemByPid(salvageGem.Pid) is null &&
              player.FindInventoryItemByPid(rawStone.Pid) is null && player.GetStorageResourceCount(3, "wim_abrasive") == 20,
            "props trash removes the whole selected stacks without awarding decomposition materials");
        var freeWeapon = Grant(2, 1, "smg_21", 20019);
        reply = await sending.Rpc("storage_remove", ("pids", $"{freeWeapon.Pid};{equipped.Pid};{starter.Pid};"), ("t", "2"));
        check(reply.Contains("done=1\nskipped=2\n") && player.FindInventoryItemByPid(freeWeapon.Pid) is null &&
              player.FindInventoryItemByPid(equipped.Pid) is not null && player.FindInventoryItemByPid(starter.Pid) is not null,
            "equipment trash preserves equipped and original weapons");

        reply = await sending.Rpc("storage_storage_list", ("t", "3"), ("p", "1"), ("s", "24"));
        check(reply.Contains("loudspeaker_gold") && reply.Contains("category=101"), "legacy speaker stack offers the Use context menu");
        foreach (var (pid, text) in new[] { (speaker.Pid, "   "), (speaker.Pid, "line\nbreak"),
                     (speaker.Pid, new string('字', 61)), (oddsAndEnds.Pid, "disabled"), (starter.Pid, "not an item") })
        {
            reply = await sending.Rpc("use_loudspeaker", ("pid", pid), ("msg", text));
            check(reply.StartsWith("error=") && sending.Pending == 0 && receiving.Pending == 0 &&
                  player.FindInventoryItemByPid(speaker.Pid)?.Quantity == 2, "invalid speaker request never charges or broadcasts");
        }

        reply = await sending.Rpc("use_loudspeaker", ("pid", speaker.Pid), ("msg", "中文 \"原话\" \\可见"), ("sender", "Fake"));
        var ownPush = await sending.Read();
        var peerPush = await receiving.Read();
        check(reply == "ok=1" && ownPush.ReadByte() == 0x20 && peerPush.ReadByte() == 0x20, "sender and peer receive a real lobby push");
        var announcement = ownPush.ReadString();
        check(announcement == peerPush.ReadString() && announcement ==
              "cmd=\"loudspeaker\"\nsender=\"测试角色\"\nmessage=\"中文 \\\"原话\\\" \\\\可见\"", "chat uses verified role and preserves escaped Chinese text");
        var remainingSpeaker = player.FindInventoryItemByPid(speaker.Pid);
        check(remainingSpeaker is { Quantity: 1, Unit: 1 } && player.FindInventoryItemByPid(secondStack.Pid)?.Quantity == 1,
            "only the selected stack loses one unit");
        reply = await sending.Rpc("use_loudspeaker", ("pid", speaker.Pid), ("msg", "最后一个"));
        _ = await sending.Read();
        _ = await receiving.Read();
        check(reply == "ok=1" && player.FindInventoryItemByPid(speaker.Pid) is null, "last use removes only the exhausted stack");
        reply = await sending.Rpc("use_loudspeaker", ("pid", speaker.Pid), ("msg", "重发"));
        check(reply.StartsWith("error=") && sending.Pending == 0 && receiving.Pending == 0, "exhausted PID cannot publish again");
        var restored = PlayerStore.PlayerState.FromSnapshot(player.ToSnapshot());
        check(restored.FindInventoryItemByPid(speaker.Pid) is null && restored.FindInventoryItemByPid(weapon.Pid) is null &&
              restored.GetStorageResourceCount(3, "wim_steel") + restored.GetStorageResourceCount(3, "wim_composite") == materials + 10 + gear.Grade,
            "inventory changes survive a persisted snapshot");

        var cardPrice = ShopItemDatabase.GetShopItem(624023)!.Prices!.Single();
        var previousGold = player.Gp;
        player.Gp = 1000;
        reply = await sending.Rpc("shop_buy", ("buy", $"3,106,624023,{cardPrice.PriceId}"));
        check(reply.Contains("ok") && player.Gp == 700, "discount card can be purchased at full price");
        var card = player.Storages[3].Values.Single(item => item.Sid == 624023);
        reply = await sending.Rpc("player_item_count", ("t", "3"), ("sid", "624023"));
        check(reply.StartsWith("count = 1"), "item count uses actual storage and SID");
        var discountBeforePreview = player.Character.ShopDiscountUntil;
        _ = await sending.Rpc("tip_player_avatar", ("pid", card.Pid));
        check(player.FindInventoryItemByPid(card.Pid) is not null && player.Character.ShopDiscountUntil == discountBeforePreview,
            "a tooltip request cannot consume a discount card or activate its buff");
        reply = await sending.RpcInMemory("use_card", ("itemId", card.Pid));
        check(reply.StartsWith("ok = 1") && reply.Contains("lobby/card_month_discount") &&
              player.FindInventoryItemByPid(card.Pid) is null, "card consumption activates a real lobby buff");
        var expires = player.Character.ShopDiscountUntil;
        reply = await sending.Rpc("use_card", ("itemId", card.Pid));
        check(reply.Contains("msgbox_common_conditionkey_001") && player.Character.ShopDiscountUntil == expires,
            "using an exhausted discount card returns a generic operation failure");
        check(PlayerStore.PlayerState.FromSnapshot(player.ToSnapshot()).Character.ShopDiscountUntil == expires,
            "the month-card expiration is stored with the character");
        reply = await sending.Rpc("shop_buy", ("buy", $"3,106,624023,{cardPrice.PriceId}"));
        check(reply.Contains("ok") && player.Gp == 430, "eligible shop purchases debit the advertised 10 percent discount");

        player.Gp = previousGold;

        var refitTarget = Grant(2, 1, "smg_21", 20019, display: "id_weapon_name_weapon_01");
        var refitMaterial = Grant(2, 2, "sniperrifle_21", 20329);
        reply = await sending.Rpc("refit_finish", ("playerItemId", refitTarget.Pid), ("materialItemId", refitMaterial.Pid));
        await CheckRefitAnnouncement(reply, "恭喜 测试角色 将「翔龙之辉」强化至 +12！");
        check(player.FindInventoryItemByPid(refitTarget.Pid)?.RefitLevel == 12 &&
              player.FindInventoryItemByPid(secondStack.Pid)?.Quantity == 1,
            "refit announcement reflects committed weapon level and doesn't consume a loudspeaker");

        reply = await sending.Rpc("refit_finish", ("playerItemId", refitTarget.Pid), ("materialItemId", refitMaterial.Pid));
        check(reply == "result=1" && sending.Pending == 0 && receiving.Pending == 0,
            "rejected refit doesn't announce a success");

        player.TryApplyRefitProgress(refitTarget.Pid, 95000, 18);
        refitMaterial = Grant(2, 2, "sniperrifle_21", 20329);
        reply = await sending.Rpc("refit_finish", ("playerItemId", refitTarget.Pid), ("materialItemId", refitMaterial.Pid));
        await CheckRefitAnnouncement(reply, "测试角色 成功强化了「翔龙之辉」，获得 12000 点强化经验（当前 +18）。");
        check(player.FindInventoryItemByPid(refitTarget.Pid)?.RefitTotalExp == 107000,
            "successful refit without a level change announces its actual experience gain");

        async Task CheckGesturesAsync()
        {
            var salute = Grant(4, 1, "gesture_salute", 41001);
            var beck = Grant(4, 1, "gesture_beck", 41002);
            var weapon = player.Storages[2].Values.First();
            async Task<string> Equip(string pid, string slot) => await sending.Rpc("player_gesture_equip", ("itemId", pid), ("toSlot", slot));

            check(await Equip(weapon.Pid, "2") != "ok = 1" && await Equip(salute.Pid, "7") != "ok = 1",
                "gesture slots reject other item types and indices outside the six-slot range");
            check(await Equip(salute.Pid, "1") == "ok = 1" && await Equip(salute.Pid, "2") == "ok = 1" &&
                  await Equip(beck.Pid, "6") == "ok = 1", "lobby RPC equips and moves owned gestures");
            string[] equipped = ["", "gesture_salute", "", "", "", "gesture_beck"];
            var list = await sending.Rpc("player_gesture_list");
            var expectedList = LuaSerializer.SerializeSequential(equipped.Select((resource, index) => new { slot = index + 1, resource }));
            check(list == "ok = 1\nitems = " + expectedList && player.GetGestureResources().SequenceEqual(equipped),
                "the lobby displays all six gesture slots in order without duplicating the moved item");
            check(PlayerStore.PlayerState.FromSnapshot(player.ToSnapshot()).GetGestureResources().SequenceEqual(equipped),
                "the slot assignments survive a character snapshot and restore");

            var room = manager.CreateOrReplaceRoom(new(player.Character.Id, player.Character.Name, "gesture test", "LEVEL01",
                false, "", 1, 4, 16, 3, true, false, 0, false, 0, 30, 0, 0, 0, 0));
            if (!manager.TryEnterRoom(room.RoomId, "", new(observer.Character.Id, observer.Character.Name, 30, 0, 0, 0, 0), out _, out _))
                throw new InvalidOperationException("Could not add observer for the gesture packet test.");
            foreach (var member in room.Members) member.InGame = true;
            var (source, uid, sourceFrames) = ConnectGame(player);
            var (peer, _, peerFrames) = ConnectGame(observer);
            var sendCharacters = typeof(PracticeRoomChannelProtocol).GetMethod("SendPacket103GameCharacterCreateListAsync", Private)!;
            await (Task)sendCharacters.Invoke(source, [room])!;
            await (Task)sendCharacters.Invoke(peer, [room])!;
            using var gestureBlock = new PacketWriter();
            foreach (var resource in equipped) gestureBlock.WriteString(resource);
            for (var i = 0; i < 4; i++) gestureBlock.WriteInt(0);
            var expectedBlock = gestureBlock.ToBuffer().ToArray();
            check(sourceFrames.Concat(peerFrames).Count(frame => BitConverter.ToInt16(frame) == 103 && frame[2] == uid &&
                      frame.AsSpan().IndexOf(expectedBlock) >= 0) == 2,
                "local and peer SC103 character creation carry the equipped resources with empty slots preserved");
            manager.UnregisterGameChannel(room.RoomId, source, out _);
            manager.UnregisterGameChannel(room.RoomId, peer, out _);

            check(await sending.Rpc("player_gesture_unequip", ("fromSlot", "2")) == "ok = 1" &&
                  player.GetGestureResources()[1] == "" && player.FindInventoryItemByPid(salute.Pid) is not null,
                "unequip clears the requested slot without consuming the gesture");

            (PracticeRoomChannelProtocol Channel, byte Uid, List<byte[]> Frames) ConnectGame(PlayerStore.PlayerState state)
            {
                var frames = new List<byte[]>();
                uint decoder = 0;
                var channel = new PracticeRoomChannelProtocol(manager, store, packet =>
                {
                    var frame = packet.ToArray();
                    XorNetworkCodec.DecodeInPlace(frame, ref decoder);
                    frames.Add(frame);
                    return Task.CompletedTask;
                }, IPAddress.Loopback, "gesture-test");
                var actorUid = manager.RegisterGameChannel(room.RoomId, channel, state.Character.Id, state.Character.Name);
                typeof(PracticeRoomChannelProtocol).GetField("_localGameUid", Private)!.SetValue(channel, actorUid);
                return (channel, actorUid, frames);
            }
        }

        async Task CheckRefitAnnouncement(string rpcReply, string message)
        {
            var senderPush = await sending.Read();
            var observerPush = await receiving.Read();
            check(rpcReply == "result=0" && senderPush.ReadByte() == 0x20 && observerPush.ReadByte() == 0x20,
                "successful refit delivers a public push to the player and a second connection");
            var payload = senderPush.ReadString();
            check(payload == observerPush.ReadString() &&
                  payload == $"cmd=\"loudspeaker\"\nsender=\"系统公告\"\nmessage=\"{message}\"\nsystemAnnouncement=true",
                "both connections get the same system message with the localized weapon name and authoritative result");
        }

        InventoryItem Grant(int type, int subtype, string resource, int sid, int count = 1, string display = "Purchased", int grade = 5)
        {
            if (!player.TryGrantInventoryItem(type, subtype, grade, sid, resource, count, 1, count, display: display))
                throw new InvalidOperationException("Failed to prepare test inventory");
            return player.Storages[type].Values.Single(item => item.Resource == resource && item.Pid == (player.NextPid - 1).ToString());
        }
    }

    private static async Task CheckCardInheritanceAsync(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        var player = store.CreateCharacter(1, "Inheritance", 0, config);
        using var lobby = await LobbySocket.Connect(store, new PracticeRoomManager(), player.Character.Id, 1);
        player.Gp = 40_000;
        var target = player.Storages[5][1];
        var source = target with
        {
            Pid = "888801", Slot = 11, Sid = 100173, IsEquip = "N", Grade = 5, Subtype = 2, SubType = 2,
            Attributes = new Dictionary<string, double> { ["stamina"] = 0.01 }, OpenGemSlotMask = 2
        };
        player.Storages[5][11] = source;
        check(player.EquipAvatarCard(target.Pid), "inheritance test equips the target card");

        void Grant(string resource, int count)
        {
            if (!ShopItemDatabase.TryGetShopItemByResource(resource, out var item) ||
                !player.TryGrantInventoryItem(3, item.Subtype, item.Grade, item.Sid, item.Resource, count, 1, count))
                throw new InvalidOperationException($"Unable to grant {resource} for inheritance.");
        }

        var list = await lobby.Rpc("storage_storage_list_no_empty", ("t", "5"), ("s", "5"), ("p", "1"), ("f", "1"));
        var caps = await lobby.Rpc("player_card_max", ("tid", target.Pid));
        check(list.Contains(source.Pid) && caps.Contains("MaxProperty={{level=1,[1]={") && caps.Contains("recovery"),
            "the inheritance picker packs sparse cards and reads the target's property limits");
        var quote = await lobby.Rpc("player_card_inherit_material", ("tid", target.Pid), ("mid", source.Pid));
        check(quote.Contains("wim_abrasive") && quote.Contains("intensify_translation") && quote.Contains("skillId=\"76\"") &&
              quote.Contains("jewelClonePrice=5000") && quote.Contains("skillCloneAvailable=true"),
            "inheritance quote describes the actual source card and material recipe");
        var converter = await lobby.Rpc("shop_item_list", ("t", "3"), ("sid", "20631"), ("pageSize", "1"), ("currency", "1,2,4"));
        check(converter.Contains("intensify_translation") && !converter.Contains("intensify_notch"),
            "the inheritance quick-buy request selects precisely the quoted item");

        Grant("wim_steel", 5);
        Grant("wim_composite", 5);
        Task<string> Inherit(int mode) => lobby.Rpc("player_card_inherit", ("tid", target.Pid), ("sid", source.Pid),
            ("cloneType", mode.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        check((await Inherit(0)).StartsWith("error=") && player.Gp == 40_000 &&
              player.CountCardMaterial("wim_steel") == 5 && player.CountCardMaterial("wim_composite") == 5 &&
              player.FindGemSocketCard(source.Pid) is not null, "a missing third material preserves earlier materials and both cards");
        Grant("wim_abrasive", 2);
        Grant("intensify_translation", 13);
        check((await Inherit(7)).StartsWith("error=") && player.Gp == 40_000 &&
              player.CountCardMaterial("intensify_translation") == 13,
            "the full overwrite fails without the total quoted converter count");
        Grant("intensify_translation", 1);
        var reply = await Inherit(7);
        var tip = await lobby.Rpc("tip_player_avatar", ("t", "5"), ("pid", target.Pid));
        check(reply.Contains("stamina=0.01") && tip.Contains("skillId = 76") && tip.Contains("stamina=0.01") &&
              player.FindGemSocketCard(target.Pid) is { OpenGemSlotMask: 2, HeroSkillResource: "feud", Subtype: 2, Grade: 5 } &&
              player.EquippedAvatarPid == target.Pid && player.FindGemSocketCard(source.Pid) is null &&
              player.CountCardMaterial("wim_steel") == 0 && player.CountCardMaterial("intensify_translation") == 0 && player.Gp == 25_000,
            "combined inheritance transfers properties, sockets and skill, keeps the target equipped and charges the quoted price");
        check((await Inherit(7)).StartsWith("error=") && player.Gp == 25_000,
            "retrying the same inheritance cannot consume the source card twice");
    }

    private static async Task CheckCharacterSelectionStatsAsync(SysAvatarPayloadConfig config, Action<bool, string> check)
    {
        var store = new PlayerStore();
        const long accountId = 441;
        var roles = Enumerable.Range(0, 5)
            .Select(occupation => store.CreateCharacter(accountId, $"Selection {occupation}", occupation, config))
            .ToArray();
        var equippedRole = roles[1];
        var card = equippedRole.GetEquippedAvatarItem()!;
        var bonuses = new Dictionary<string, double>
        {
            ["stamina"] = 12.5, ["cureQuantity"] = 8, ["recoveryCapacity"] = 7,
            ["armor"] = 65, ["arp"] = 21
        };
        foreach (var storageType in new[] { 5, 6 })
        {
            equippedRole.Storages[storageType][card.Slot] = card with { Attributes = bonuses };
        }
        store.RememberCharacterSelection(accountId, equippedRole.Character.Id);
        using var lobby = await LobbySocket.Connect(store, new PracticeRoomManager(), 0, accountId);
        var response = await lobby.Rpc("player_list");
        var payload = (LTable)LToken.Parse("{" + response.Replace('\n', ',') + "}");
        var rows = (LTable)payload["characters"];
        check(rows.Count == roles.Length && Number(payload["lastPid"]) == equippedRole.Character.Id,
            "selector returns five roles and preserves the remembered character");

        for (var i = 0; i < roles.Length; i++)
        {
            var role = roles[i];
            var row = (LTable)rows[i + 1];
            var baseForceKey = i == 4 ? "selectionPlayerForce" : "playerForce";
            check(Number(row["id"]) == role.Character.Id && Number(row["occupation"]) == i &&
                  Number(row[baseForceKey]) > 0 &&
                  Number(row[baseForceKey]) + Number(row["weaponForce"]) == role.GetTotalBattleForce(),
                $"selector returns numeric battle force for occupation {i}");
            var equippedAttributes = role.GetEquippedAttributeTotals();
            check(Number(row["life"]) == role.Character.MaxHealth &&
                  bonuses.Keys.All(key => Number(row[key]) == 0 &&
                      Number(row[key + "_p"]) == equippedAttributes.GetValueOrDefault(key)),
                $"selector returns base health and the equipped bonuses for occupation {i}");
        }

        var equippedRow = (LTable)rows[2];
        check(bonuses.All(bonus => Number(equippedRow[bonus.Key + "_p"]) >= bonus.Value),
            "selector sends nonzero stamina, cure, recovery, armor and penetration from the equipped card");
        check(((LTable)rows[5])["playerForce"] is null,
            "Samurai leaves the legacy character selection conversion disabled");

        static double Number(LToken token) => token is LValue { Value: long or int or double or float } value
            ? Convert.ToDouble(value.Value)
            : throw new InvalidOperationException("Expected a numeric selector field");
    }

    internal sealed class LobbySocket(Socket sender, Socket receiver, GameClient client) : IDisposable
    {
        private readonly NetworkStream _stream = new(receiver, ownsSocket: false);
        private uint _decode = 0x57495442;
        internal int Pending => receiver.Available;
        internal GameClient Client => client;

        internal static async Task<LobbySocket> Connect(PlayerStore store, PracticeRoomManager manager, int role, long account)
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var receiver = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await receiver.ConnectAsync(listener.LocalEndPoint!);
            var sender = await listener.AcceptAsync();
            var client = new GameClient(null!, sender, null!, null!, null!, store, manager);
            typeof(GameClient).GetField("_activeRoleId", Private)!.SetValue(client, (long)role);
            typeof(GameClient).GetField("_accountId", Private)!.SetValue(client, account);
            manager.RegisterGameClient(role, client);
            return new(sender, receiver, client);
        }

        internal async Task<string> RpcInMemory(string name, params (string Key, string Value)[] args)
        {
            var accountField = typeof(GameClient).GetField("_accountId", Private)!;
            var account = accountField.GetValue(client);
            accountField.SetValue(client, 0L);
            try { return await Rpc(name, args); }
            finally { accountField.SetValue(client, account); }
        }

        internal async Task<string> Rpc(string name, params (string Key, string Value)[] args)
        {
            using var writer = new PacketWriter();
            writer.WriteInt(42);
            writer.WriteString(name);
            foreach (var (key, value) in args)
            {
                writer.WriteString(key);
                writer.WriteString(value);
            }
            var packet = new PacketReader(writer.ToBuffer().ToArray());
            await (Task)typeof(GameClient).GetMethod("HandleRpcCall", Private)!.Invoke(client, [packet, 0u])!;
            while (true)
            {
                var reply = await Read();
                var opcode = reply.ReadByte();
                if (opcode == 0x20 && reply.ReadString().StartsWith("cmd = \"updatePlayer\"", StringComparison.Ordinal))
                    continue;
                if (opcode != 0 || reply.ReadInt() != 42) throw new InvalidOperationException("Invalid RPC reply");
                return reply.ReadString();
            }
        }

        internal async Task<PacketReader> Read()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var header = new byte[3];
            for (var i = 0; i < header.Length; i++)
            {
                await _stream.ReadExactlyAsync(header.AsMemory(i, 1), timeout.Token);
                if ((header[i] & 0x80) != 0) continue;
                var payload = new byte[VLE.Decode(header, out _)];
                await _stream.ReadExactlyAsync(payload, timeout.Token);
                XorNetworkCodec.DecodeInPlace(payload, ref _decode);
                return new(payload);
            }
            throw new InvalidOperationException("Invalid lobby frame");
        }

        public void Dispose()
        {
            _stream.Dispose();
            sender.Dispose();
            receiver.Dispose();
        }
    }
}
