namespace AvatarStar.Server.Game;

internal sealed class PlayerStoreSnapshot
{
    public List<PlayerStateSnapshot> Players { get; set; } = new();
    public int NextCharacterId { get; set; } = 1;
    public int LastSelectedCharacterId { get; set; }
}

internal sealed class PlayerStateSnapshot
{
    public CharacterInfo Character { get; set; } = CharacterInfo.Create(1, "Player1", 0);
    public int Gp { get; set; }
    public int Mb { get; set; }
    public int Tb { get; set; }
    public long TotalExp { get; set; }
    public int VentureFitness { get; set; } = PlayerStore.PlayerState.VentureFitnessMax;
    public string ParkDay { get; set; } = string.Empty;
    public long ParkTicks { get; set; }
    public bool ParkClaimed { get; set; }
    public Dictionary<string, int> LobbyQuests { get; set; } = new();
    public bool StarterEconomyUpdated { get; set; }
    public OnlinePrizeProgress? OnlinePrize { get; set; }
    public int NextPid { get; set; }
    public string? EquippedAvatarPid { get; set; }
    public Dictionary<int, int> BoxPoints { get; set; } = new();
    public Dictionary<int, Dictionary<int, int>> BoxPointClaimCounts { get; set; } = new();
    public string CheckinMonthKey { get; set; } = string.Empty;
    public HashSet<int> CheckinDays { get; set; } = new();
    public HashSet<int> CheckinClaimedRewardIds { get; set; } = new();

    // 一次性发放标记（例如初始强化材料），避免重复发放。
    public HashSet<string> RewardFlags { get; set; } = new();
    public Dictionary<string, int> ShopPurchasedCounts { get; set; } = new();
    public Dictionary<int, Dictionary<int, InventoryItem>> Storages { get; set; } = new();
    public Dictionary<int, string> EquippedItemsByType { get; set; } = new();
    public Dictionary<int, int> SkillLevels { get; set; } = new();
    public Dictionary<int, HotKeySlotSnapshot> HotKeySlots { get; set; } = new();
    public Dictionary<int, string> GestureSlots { get; set; } = new();
    public int ActiveBossSkillId { get; set; }
    public Dictionary<int, BossMastery> BossMastery { get; set; } = new();
    public int DepotPageCount { get; set; } = PlayerStore.PlayerState.InitialDepotPages;
    public int PetUnlockedSlots { get; set; } = PlayerStore.PlayerState.PetPageSize;
    public List<PetSnapshot> Pets { get; set; } = new();
}

internal sealed record HotKeySlotSnapshot(
    int Slot,
    int Type,
    string ItemId,
    string Resource,
    int Grade,
    long Quantity,
    int UnitType,
    long Unit,
    int Subtype,
    int Sid,
    int SkillId = 0,
    int RefitLevel = 0,
    int PlusLevel = 0,
    int RefitTotalExp = 0);

internal sealed record PetSnapshot(string Id, int Sid, int Seq, string Name,
    int Grade = 4, int Exp = 0, int SkillLevel = 1, bool Equipped = false,
    int StarterFood = 45, bool NeedPlacate = false, PetShortcut[]? Shortcuts = null);

internal sealed record PetShortcut(int Slot, int Condition, int PackSlot, bool Active);
