namespace AvatarStar.Server.Game;

internal sealed record CharacterInfo(int Id, string Name, int Level, int Occupation, string BattleForce, object EquipAvatar, int MaxHealth)
{
    public long ShopDiscountUntil { get; init; }

    public const int DefaultMaxHealth = 2300;

    /// <summary>
    /// Level every character reports to the client. The retail server caps characters at 30,
    /// and several lobby gates (the "adventure expedition" entry needs level &gt;= 10) expect it.
    /// </summary>
    public const int DefaultLevel = 30;

    public static int ResolveDefaultMaxHealth(int occupation)
    {
        return occupation switch
        {
            4 => 1900,
            _ => DefaultMaxHealth
        };
    }

    public static CharacterInfo Create(int id, string name, int occupation)
    {
        // Provide the avatar table shape expected by ComFuc.DealAvatarEquip().
        // Client scripts treat these as strings (e.g. "{'onecolor_skin',...}" or "{}").
        var equipAvatar = new
        {
            avatarId = "0",
            skin = "{}",
            eye = "{}",
            mouth = "{}",
            nose = "{}",
            ear = "{}",
            beard = "{}",
            hair = "{}",
            helmet = "{}",
            underwear = "{}",
            outerwear = "{}",
            trousers = "{}",
            glove = "{}",
            shoes = "{}",
            decal = "{}",
            movable = "{}",
            immobile = "{}",
            immobileUp = "{}",
            immobileDown = "{}"
        };

        return new CharacterInfo(
            Id: id,
            Name: name,
            Level: DefaultLevel,
            Occupation: occupation,
            BattleForce: "0",
            EquipAvatar: occupation == 4 ? SamuraiAppearance.Create(false) : equipAvatar,
            MaxHealth: ResolveDefaultMaxHealth(occupation));
    }
}
