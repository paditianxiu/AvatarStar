using AvatarStar.Server.Game.Resources;

namespace AvatarStar.Server.Game;

internal static class WeaponQuality
{
    internal static bool IsWeapon(int type, int subtype) =>
        type == (int)ShopItemDatabase.ItemType.Equipment && subtype is >= 1 and <= 16;

    internal static int Resolve(int type, int subtype, int grade, int sid, string resource) =>
        IsWeapon(type, subtype) ? ShopItemDatabase.MatchWeapon(sid, resource, subtype)?.Grade ?? grade : grade;
}
