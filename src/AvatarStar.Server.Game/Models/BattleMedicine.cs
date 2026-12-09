namespace AvatarStar.Server.Game;

internal sealed record BattleMedicine(byte Marker, byte BuffId, int CooldownSeconds, int Heal = 0, int TickSeconds = 0,
    int DurationSeconds = 0, bool ClearsPoison = false, bool ResistsPoison = false)
{
    private static readonly Dictionary<string, BattleMedicine> Items = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bengdai"] = new(1, 20, 10, 60, 2, 10),
        ["bandage_02"] = new(1, 20, 10, 100, 2, 10),
        ["leechdom_cardiac"] = new(2, 22, 120, 800),
        ["leechdom_first_aid_kit"] = new(2, 24, 120, 300, ClearsPoison: true),
        ["leechdom_blood_serum"] = new(2, 23, 120, DurationSeconds: 180, ResistsPoison: true),
        ["food_cookies"] = new(7, 21, 120, 200, 5, 60),
        ["food_ham"] = new(7, 21, 120, 300, 5, 60),
        ["food_lobster"] = new(7, 21, 120, 400, 5, 60),
        ["gift_mooncake"] = new(7, 21, 120, 240, 3, 60),
        ["gift_sweet"] = new(7, 21, 120, 240, 3, 60),
        ["gift_zongzi"] = new(7, 21, 120, 240, 3, 60)
    };

    internal bool IsFood => Marker == 7;

    internal static BattleMedicine? Find(string resource) => Items.GetValueOrDefault(resource);
}
