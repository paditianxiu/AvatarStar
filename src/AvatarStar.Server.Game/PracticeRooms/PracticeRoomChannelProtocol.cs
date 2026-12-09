using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AvatarStar.Server.Game.Resources;
using AvatarStar.Server.Game.Config;
using AvatarStar.Server.Utilities;
using Serilog;

namespace AvatarStar.Server.Game;

internal sealed partial class PracticeRoomChannelProtocol
{
    private const byte DefaultServerSeed = 0x5A;
    private const uint XorInInitial = 0x54425749;
    private const uint XorOutInitial = 0x57495442;
    private const byte LocalGameUid = 1;
    private const int DefaultSpawnHealth = 1000;
    private const int FallbackBattleMapId = 17;
    private const int EquipmentBlockMaxEntries = 36;
    private const int GameLoadoutGroupCount = 3;
    private const int GameLoadoutGroupSize = 12;
    private static readonly bool UseLegacyMinimalPacket106PlayerList = false;
    private static readonly bool MirrorLoadoutAcrossGameGroups = false;
    private static readonly bool UseLegacyHotbarBootstrapSequence = false;
    private static readonly bool UseLegacyMinimalPacket103CharacterCreate = false;
    private static readonly bool UseLegacyMinimalPacket111Spawn = false;
    private const byte GameTeamRed = 0;
    private const byte GameTeamBlue = 1;
    private const byte GameTeamSpectator = 2;
    private const byte InitialGamePlayerActive = 1;
    private const byte InitialGamePlayerNotEntering = 0;
    private const byte InitialGamePlayerTransformReady = 1;
    private const byte GameSkillEquipmentUsableFlag = 1;
    // In-game equipment/skill activation.
    // The retail client tells the server which quick slot it just activated with packet 136
    // (`0x88 <slot>`); the retail server answers with packet 160 (`0x40 <slot> 01 01`) so the
    // client can start the ability. Slots 1..N follow the packet103 character equipment block,
    // where profession skills are the type-1 entries.
    private const short GameSkillActivateRequestPacketId = 136;
    private const short GameSkillActivateStatePacketId = 160;
    private const byte GameSkillActivateStateFlag = 1;
    // In-game ability release. Packet 136 (above) only starts the quick-slot ability; the client
    // follows up with packet 152 (`0x98 ...`) carrying the resolved cast payload, and the retail
    // server relays it to the room as packet 185 so the ability plays for every client, the caster
    // included. The relay frame is `<caster uid> <kind> <packet152 payload> <param u32> <00 00 00>`
    // and the kind / param pair belongs to the placed ability (see CapturedSkillCastFrames): the
    // Assault Trap ships `<uid> 01 <payload> 00 00 00 00 00 00 00`, the Guardian Healing Beacon
    // ships `<uid> 02 <payload> B8 0B 00 00 00 00 00` (kind 2, param 3000 = the mode-1 total heal).
    // Relaying the Trap frame for every placement made the client spawn the beacon as a mine.
    private const short GameSkillCastRequestPacketId = 152;
    private const short GameSkillCastBroadcastPacketId = 185;
    private const int GameSkillCastBroadcastTrailingBytes = 7;
    // In-game ability state. Packet 155 (`0x9B 00 <uid> 00 00 00 <abilityId> 00`) carries only the
    // ability ("buff") id, and it is the state CLOSE, not the state open. The retail capture pairs
    // every packet162 ability frame with exactly one packet155 for the same ability id later on: the
    // three abilities opened by packet162 at 23:00:21 (17 and 25 from quick slot 13, 16 from quick
    // slot 14) are closed by the three packet155 sent when the player leaves the match at 23:00:32,
    // while the abilities opened at 23:00:24 / 23:00:26 (15 stealth, 6 spurt) are closed as soon as
    // the player activates the next quick slot (23:00:26 / 23:00:28). Packet162 carries the ability
    // parameters (stealth ships duration 20s and detection 6m) whereas packet155 carries the bare
    // id, which is the wrong way round for an "open": the parameters are needed to open an ability,
    // not to close it. Answering packet136 with packet155 right away therefore closes the ability
    // that the packet162 frame just opened, which is the "plays the animation but has no effect"
    // symptom on the self-buffs (Stealth/Sprint). Placed abilities such as Trap send no packet162
    // frame and have no ability state to close, which is why only they kept working.
    private const short GameSkillCastStatePacketId = 155;
    private const byte GameSkillCastStateTrailingByte = 0;

    // Guardian support skills. Packets 160/162 only make the client play the ability; the effect
    // itself has to be resolved by the server, because every client draws its health bar from the
    // health the server publishes (packet 158, see SendGameActorVitalsAsync). The shipped
    // client text (AvatarStar_cache/scripts/game_text.lua) is the only authority for the numbers:
    // tips_abilities_Battlefield_Heal_modeN = 600/700/800/900/1000 HP inside an 8m radius
    // ("immediately heals the caster and the teammates around them"), tips_abilities_Shockwave_modeN
    // = a 6m radius ("instantly releases the energy and pushes the nearby enemies back") and
    // tips_abilities_Healing_Beacon_modeN = 150/200/250/300/350 HP every 2 seconds inside a 5m
    // radius out of a 3000/4000/5000/6000/8000 HP total.
    private const int GuardianBattlefieldHealSkillId = 0;
    private const int GuardianShockwaveSkillId = 3;
    private const int GuardianHealingBeaconSkillId = 14;
    private const int GuardianArrowShowerSkillId = 9;
    private const float GuardianBattlefieldHealRadius = 8f;
    private const float GuardianShockwaveRadius = 6f;
    private const float GuardianShockwaveKnockbackDistance = 6f;
    private const float GuardianShockwaveKnockbackLift = 2.5f;
    // The reaction the pushed client plays: `AvatarStar_cache/buff/4.lua` =
    // `buff:AddBuffEffect("s_shock_receive")` is the receive effect of the shock ability, and it is
    // the ability id the guardian skill table publishes for Shockwave (SkillCatalog), so it is opened
    // on every pushed player and closed again once the reaction has played.
    private const byte GuardianShockwaveReactionAbilityId = 4;
    private static readonly TimeSpan GuardianShockwaveReactionCloseDelay = TimeSpan.FromSeconds(1.5f);
    private const float GuardianHealingBeaconRadius = 5f;
    private const int GuardianHealingBeaconMaxPulses = 32;
    private static readonly TimeSpan GuardianHealingBeaconPulseInterval = TimeSpan.FromSeconds(2);
    private static readonly int[] GuardianBattlefieldHealAmounts = [600, 700, 800, 900, 1000];
    private static readonly int[] GuardianHealingBeaconPulseAmounts = [150, 200, 250, 300, 350];
    // Kept in sync with CapturedSkillCastFrames[14]: the packet185 frame ships the same total.
    private static readonly int[] GuardianHealingBeaconTotals = [3000, 4000, 5000, 6000, 8000];

    // Byte offsets inside a captured packet162 effect frame. Packet162 belongs to the same "remote
    // object delta" family as packet113/184 (the knockback/damage frames this file already writes):
    // `A2 00 <delta flags u32> <actor uid> <target uid> <subtype> <ability id> ...`. The five frames
    // captured from the retail server carry 0x0101800B / 0x01008003 / 0x0100000B as their flags word,
    // whose low byte always has GameObjectDeltaActorUidFlag (0x01) and GameObjectDeltaTargetUidFlag
    // (0x02) set - that is what makes the two uid bytes follow - and the capture session ran with uid
    // 0x40, which is exactly the value both identity bytes hold. A self-buff ships actor == target, so
    // both bytes have to be rewritten with the local uid; everything else is replayed verbatim.
    private const int GameSkillEffectOpenLegacyCastTimeOffset = 3;
    private const int GameSkillEffectOpenCasterUidOffset = 6;
    private const int GameSkillEffectOpenTargetUidOffset = 7;
    private const int GameSkillEffectOpenSlotOffset = 8;
    private const float GameSkillAbilityOpenMaxCastSeconds = 5f;

    // How an activation (packet136) is answered with the packet155 ability state:
    //   cancel  (default) packet162 opens the ability and packet155 only closes the ability the
    //           previous quick slot opened, exactly like the retail capture
    //   cast    keeps sending packet155 once the packet162 cast time elapsed (patch 14 behaviour)
    //   instant sends packet155 right after packet160/162 (patch 12/13 behaviour)
    //   off     never answers packet136 with packet155
    // Override with AS_SKILL_ABILITY_MODE=cancel|cast|instant|off to compare without a rebuild.
    private const string SkillAbilityModeEnvironmentVariable = "AS_SKILL_ABILITY_MODE";
    private const GameSkillAbilityMode DefaultSkillAbilityMode = GameSkillAbilityMode.Cancel;
    private static readonly GameSkillAbilityMode SkillAbilityMode = ResolveSkillAbilityMode();

    private enum GameSkillAbilityMode
    {
        Cancel,
        CastTime,
        Instant,
        Off,
    }

    private static GameSkillAbilityMode ResolveSkillAbilityMode()
    {
        var raw = Environment.GetEnvironmentVariable(SkillAbilityModeEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultSkillAbilityMode;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "cancel" or "close" => GameSkillAbilityMode.Cancel,
            "cast" or "casttime" => GameSkillAbilityMode.CastTime,
            "instant" or "immediate" => GameSkillAbilityMode.Instant,
            "off" or "none" => GameSkillAbilityMode.Off,
            _ => DefaultSkillAbilityMode,
        };
    }

    // Which packet162 identity bytes are rewritten with the local player uid. The retail capture
    // carried uid 0x40 in both of them, and the client discards an effect frame whose caster is not
    // one of the players in the match, which shows up as "the quick slot animates but nothing is
    // applied", so both are rewritten by default.
    // Override with AS_SKILL_UID_MODE=both|actor|target|none to compare without a rebuild.
    private const string SkillEffectUidModeEnvironmentVariable = "AS_SKILL_UID_MODE";
    private const SkillEffectUidMode DefaultSkillEffectUidMode = SkillEffectUidMode.Both;
    private static readonly SkillEffectUidMode SkillEffectUid = ResolveSkillEffectUidMode();

    private enum SkillEffectUidMode
    {
        Both,
        Actor,
        Target,
        None,
    }

    private static SkillEffectUidMode ResolveSkillEffectUidMode()
    {
        var raw = Environment.GetEnvironmentVariable(SkillEffectUidModeEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultSkillEffectUidMode;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "both" or "all" => SkillEffectUidMode.Both,
            "actor" or "head" or "first" => SkillEffectUidMode.Actor,
            "target" or "tail" or "last" => SkillEffectUidMode.Target,
            "none" or "off" or "verbatim" => SkillEffectUidMode.None,
            _ => DefaultSkillEffectUidMode,
        };
    }

    private const short InitialGamePlayerActionStateFlags = 0x0002;
    // Every captured packet111 (the Assault and the Guardian session alike) is 35 bytes long: the
    // field list this file writes (opcode + uid + health + state + five floats) is 29 bytes, and the
    // retail frame carries six more zero bytes after the yaw. The local state frame is written with
    // the same field count so the client parses the health the server publishes.
    private const int GameLocalStateTrailingBytes = 6;
    private const byte GamePlayerListTerminator = 0;
    private const int PlayerEnteringClearRetryCount = 3;
    private const int GameActionAlternateWeaponCode = 0x0F;
    private const int GameActionPreviousWeaponCode = 0x10;
    private const int GameActionNextWeaponCode = 0x11;
    private const int GameActionFirstDirectWeaponSlotCode = 0x23;
    private const int GameActionLastDirectWeaponSlotCode = 0x2E;
    private const byte GameActionStateInactive = 0;
    private const short GameRemoteWeaponSlotPacketId = 128;
    private const byte ClientWeaponSlotCount = 12;
    private const byte ClientWeaponSlotNotifyMax = 18;
    private const byte ClientScrollableWeaponSlotCount = 7;
    private const int SilentLoadoutHudRefreshRetryCount = 0;
    private const int DeferredGameEnterStartDelayMilliseconds = 1000;
    private const int DeferredGameEnterPacket100DelayMilliseconds = 0;
    private const int DeferredGameEnterRpcQuietMilliseconds = 500;
    private const int DeferredGameEnterMaxDelayMilliseconds = 3000;
    private const int GameInitSpawnFallbackDelayMilliseconds = 500;
    private const int BossGameInitFallbackDelayMilliseconds = 8000;
    private const byte GameLoadoutHudReadyState = 1;
    private const string GameLoadoutHudRefreshPropertyName = "ammo_in_clip";
    private const string GameLoadoutAmmoOneClipPropertyName = "ammo_one_clip";
    private const double SpecialWeaponRearmMinSeconds = 0.25;
    private const double SpecialWeaponRearmMaxSeconds = 2.5;
    private static readonly bool EnableKnifeAutoRearmLoop = false;
    private const double KnifeAutoRearmInitialDelaySeconds = 0.15;
    private const int GameMatchTimerIntervalMilliseconds = 1000;
    // boss 状态流每帧都日志会刷屏，每 25 帧（5 秒）记一条 Verbose。
    private const int BossStateVerboseLogIntervalFrames = 100;
    // 倒计时结束后再等客户端「地图加载完成」的上限与轮询间隔。
    private const int BossSpawnLoadingWaitCapMilliseconds = 15000;
    private const int BossSpawnLoadingPollMilliseconds = 250;
    private const int DefaultAccuracyDivisor = 1;
    private const byte GameCharacterTrailingReservedFlag = 0;
    private const byte GameCharacterModelReadyFlag = 1;
    private const string DefaultModelReadyResource = "bird";
    private const int DefaultModelReadyLevel = 2;
    private const bool EnableMovementCoordinateChangeLog = false;
    private const int MovementDebugSampleLogLimit = 96;
    private const string TeleportCommandName = "/tp";
    private const string SetCommandName = "/set";
    private const float MovementRawCoordinateScale = ActionPoseRawCoordinateScale;
    private const float ActionPoseRawCoordinateScale = 256f;
    private const short GameRemoteShootPacketId = 113;
    private const short GameRemoteBuffOpenPacketId = 162;
    private const short GameRemoteDamageHitPacketId = 184;
    private const int GameObjectDeltaActorUidFlag = 0x00000001;
    private const int GameObjectDeltaTargetUidFlag = 0x00000002;
    private const int GameObjectDeltaWeaponSlotFlag = 0x00000004;
    private const int GameObjectDeltaActionFlag = 0x00000008;
    private const int GameObjectDeltaSkipTargetFlag = 0x00000020;
    private const int GameObjectDeltaIntValueFlag = 0x00004000;
    private const int GameObjectDeltaWeaponVictimHealthFlag = 0x00100000;
    private const int GameObjectDeltaSubtypeFlag = 0x01000000;
    private const int GameObjectDeltaOriginFlag = 0x00200000;
    private const int GameObjectDeltaVectorFlag = 0x00400000;
    private const int GameObjectDeltaFacingFlag = 0x00800000;
    private const int GameRemoteShootObjectDeltaFlags =
        GameObjectDeltaActorUidFlag |
        GameObjectDeltaWeaponSlotFlag |
        GameObjectDeltaActionFlag |
        GameObjectDeltaSkipTargetFlag |
        GameObjectDeltaOriginFlag |
        GameObjectDeltaVectorFlag |
        GameObjectDeltaFacingFlag;
    private const int GameRemoteDamageHitObjectDeltaFlags =
        GameObjectDeltaActorUidFlag |
        GameObjectDeltaTargetUidFlag |
        GameObjectDeltaIntValueFlag;
    private const int GameRemoteKnockbackObjectDeltaFlags =
        GameObjectDeltaActorUidFlag |
        GameObjectDeltaTargetUidFlag |
        GameObjectDeltaSubtypeFlag |
        GameObjectDeltaOriginFlag;

    // The ability-open frames packet162 is replayed from (Battlefield Heal `A2 00 01 00 00 0B .. .. 04
    // 00 00`, Stealth `A2 00 01 01 80 0B ..`) all carry ActorUid + TargetUid + Action + Subtype, so
    // the two identity bytes follow the flags word in every one of them. An ability that is opened on
    // another player (the Shockwave reaction, see SendPacket162RemoteAbilityOpenAsync) needs the same
    // word, only with a different target uid.
    private const int GameRemoteAbilityOpenObjectDeltaFlags =
        GameObjectDeltaActorUidFlag |
        GameObjectDeltaTargetUidFlag |
        GameObjectDeltaActionFlag |
        GameObjectDeltaSubtypeFlag;
    private const byte GameRemoteShootActionByte = 1;
    private const byte GameRemoteShootSkipTargetMarker = 0xFE;
    private const int DefaultGameHurtDamage = 100;
    private const int MaxGameHurtDamage = 100000;
    private const float DefaultShootHitRadius = 1.6f;
    private const float ShotgunShootHitRadius = 3.0f;
    private const float MeleeShootHitRadius = 2.2f;
    private const float ShieldShootHitRadius = 2.6f;
    private const float HeavyProjectileHitRadius = 4.5f;
    private const float ArrowProjectileHitRadius = 1.8f;
    private const float DefaultShootMaxRange = 60f;
    private const float ShotgunShootMaxRange = 15f;
    private const float MeleeShootMaxRange = 2.8f;
    private const float ShieldShootMaxRange = 3.2f;
    private const float HeavyProjectileKnockbackDistance = 9.0f;
    private const float ArrowProjectileKnockbackDistance = 5.0f;
    private const float HeavyProjectileKnockbackLift = 5.0f;
    private const float ArrowProjectileKnockbackLift = 2.6f;
    private const float ShootFallbackVectorLength = 12f;
    private const float ShootVectorEpsilon = 0.001f;
    private const float FacingRawAngleScale = 8192f;
    private const int AngleRawMask = 0xFFFF;
    private const int ProjectileNotifyMinHitPayloadBytes = 6;
    private const double ProjectileNotifyDedupSeconds = 0.5;

    // Gameplay tuning knobs. Change these values and restart the server.
    // Weapon fire_time is resolved per weapon resource first, then scaled here.
    // fire_time 是「两发之间的间隔（秒）」，所以数值越大射速越慢。
    // 官方服务端直接下发配置里的 fireSpeed（AK74/smg_01 = 0.2、狙击 = 0.75、
    // 近战 knives_05 = 1.5），即 scale = 1.0 就是原始手感。
    // 这里分两套参数：普通武器（步枪/机枪/狙击/散弹等）整体调慢，
    // 手枪单独走一套更快的参数，保留「手枪点得快」的手感。
    // 想更慢：把 scale 调大（1.0 = 官方原值）；想更快：调小。
    private const float WeaponFireTimeScale = 0.6f;
    private const float WeaponFireTimeMinimum = 0.18f;
    private const float PistolFireTimeScale = 0.25f;
    private const float PistolFireTimeMinimum = 0.09f;
    private const byte PistolWeaponSubtype = 5;

    // Character movement tuning sent by packet103.
    // The first four fields are read right after maxHealth and copied into actor movement scalars.
    private const short GameCharacterInfoPacketId = 103;
    private const float CharacterWalkSpeed = 5f;
    private const float CharacterRollSlideScale = 8f;
    // Retail SC103 value for airborne horizontal movement. The client supplies the
    // normal jump's vertical trajectory in CS105 (about 1.09 m on flat ground).
    private const float CharacterJumpAirSpeed = 10f;
    private const float CharacterGravityScale = 1.1f;

    // MoveInfo order starts with unpacked_scripts/AvatarStar/scripts/move_info_d.lua.
    // Native wing/fly code also reads hidden entries after fly_total_time.
    // Index 15 is a fly animation variant selector: 0 plays fly.anim, >0 plays fly%02d.
    // Index 16 enables the hardcoded "takeoff" body animation; 0 falls back to stdjumpup.
    private const float CharacterJump2InitialVelocityX = 2f;
    private const float CharacterJump2InitialVelocityY = 10f;
    private const float CharacterJump2AccelerationX = 0f;
    private const float CharacterJump2AccelerationY = -16.9f;
    private const float CharacterJump2ExtraAccelerationX = 0f;
    private const float CharacterJump2ExtraAccelerationY = 0f;
    private const float CharacterJump2TotalTime = 0.8f;
    private const float CharacterMoveInfoNativeExtra = 1f;
    private const string CharacterWingFlightProfileConfigFileName = "wing_flight_profiles.json";

    private static readonly JsonSerializerOptions CharacterWingFlightProfileJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private sealed record GameLoadoutProperty(string Name, int Value, int MaxValue);

    private sealed record GamePacketPlayer(
        byte Uid,
        long CharacterId,
        string CharacterName,
        byte TeamId,
        byte Career,
        int Level,
        byte RankType,
        int RankLevel,
        int MaxHealth,
        PlayerStore.PlayerState? PlayerState,
        CharacterInfo? Character,
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> LoadoutItems,
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> EquipmentItems,
        IReadOnlyList<PlayerStore.PlayerState.GameIndependentTrinketItem> IndependentTrinketItems,
        PracticeRoomManager.GamePosition? LastPosition);

    private sealed record CharacterFlyMotionProfile(
        string Name,
        float RiseInitialVelocityX,
        float RiseInitialVelocityY,
        float RiseAccelerationX,
        float RiseAccelerationY,
        float RiseExtraAccelerationX,
        float RiseExtraAccelerationY,
        float RiseTotalTime,
        float InitialVelocityX,
        float InitialVelocityY,
        float AccelerationX,
        float AccelerationY,
        float ExtraAccelerationX,
        float ExtraAccelerationY,
        float TotalTime,
        float AnimationVariant,
        float TakeoffAnimationEnabled,
        float Cooldown,
        string? TimeAttribute = null,
        float TimeAttributeScale = 1f,
        float? MinimumTime = null,
        float? MaximumTime = null,
        string? CooldownAttribute = null,
        float CooldownAttributeScale = 1f,
        float? MinimumCooldown = null,
        float? MaximumCooldown = null);

    private sealed record CharacterWingFlightProfileRules(
        string Source,
        string DefaultMode,
        IReadOnlyDictionary<string, CharacterFlyMotionProfile> Profiles,
        IReadOnlyDictionary<string, string> WingModes)
    {
        public CharacterFlyMotionProfile Resolve(IReadOnlyList<string> tokens)
        {
            foreach (var token in tokens)
            {
                if (WingModes.TryGetValue(token, out var mode) &&
                    Profiles.TryGetValue(mode, out var profile))
                {
                    return profile;
                }
            }

            return Profiles.TryGetValue(DefaultMode, out var defaultProfile)
                ? defaultProfile
                : CharacterGlideFlyProfile;
        }
    }

    private sealed class CharacterWingFlightProfileConfig
    {
        public string? DefaultMode { get; set; }

        public Dictionary<string, CharacterWingFlightProfileEntry>? Profiles { get; set; }

        public Dictionary<string, string>? Wings { get; set; }
    }

    private sealed class CharacterWingFlightProfileEntry
    {
        public CharacterWingFlightVectorEntry? Rise { get; set; }

        public CharacterWingFlightVectorEntry? Fly { get; set; }

        public CharacterGlideToFlightEntry? GlideToFlight { get; set; }

        public string? FlyAnimation { get; set; }

        public float? FlyAnim { get; set; }

        public string? TakeoffAnimation { get; set; }

        public float? Takeoff { get; set; }

        public float? Cooldown { get; set; }

        public string? CooldownAttribute { get; set; }

        public float? CooldownScale { get; set; }

        public float? MinCooldown { get; set; }

        public float? MaxCooldown { get; set; }
    }

    private sealed class CharacterWingFlightVectorEntry
    {
        public float? Height { get; set; }

        public float? ForwardSpeed { get; set; }

        public float? Gravity { get; set; }

        public float[]? V0 { get; set; }

        public float[]? A0 { get; set; }

        public float[]? Aa { get; set; }

        public float? Time { get; set; }

        public string? TimeAttribute { get; set; }

        public float? TimeScale { get; set; }

        public float? MinTime { get; set; }

        public float? MaxTime { get; set; }
    }

    private sealed class CharacterGlideToFlightEntry
    {
        public float? GlideSpeed { get; set; }

        public float? FallSpeed { get; set; }

        public float? Duration { get; set; }

        public string? DurationAttribute { get; set; }

        public float? DurationScale { get; set; }

        public float? MinDuration { get; set; }

        public float? MaxDuration { get; set; }

        public float? FlightSpeed { get; set; }

        public float? FinalVerticalSpeed { get; set; }
    }

    private static readonly CharacterFlyMotionProfile CharacterTakeoffOnlyFlyProfile = new(
        "takeoff-only",
        RiseInitialVelocityX: CharacterJump2InitialVelocityX,
        RiseInitialVelocityY: CharacterJump2InitialVelocityY,
        RiseAccelerationX: CharacterJump2AccelerationX,
        RiseAccelerationY: CharacterJump2AccelerationY,
        RiseExtraAccelerationX: CharacterJump2ExtraAccelerationX,
        RiseExtraAccelerationY: CharacterJump2ExtraAccelerationY,
        RiseTotalTime: CharacterJump2TotalTime,
        InitialVelocityX: 0f,
        InitialVelocityY: 0f,
        AccelerationX: 0f,
        AccelerationY: 0f,
        ExtraAccelerationX: 0f,
        ExtraAccelerationY: 0f,
        TotalTime: 2f,
        AnimationVariant: 0f,
        TakeoffAnimationEnabled: 1f,
        Cooldown: 0f);

    private static readonly CharacterFlyMotionProfile CharacterGlideFlyProfile = new(
        "glide",
        RiseInitialVelocityX: CharacterJump2InitialVelocityX,
        RiseInitialVelocityY: CharacterJump2InitialVelocityY,
        RiseAccelerationX: CharacterJump2AccelerationX,
        RiseAccelerationY: CharacterJump2AccelerationY,
        RiseExtraAccelerationX: CharacterJump2ExtraAccelerationX,
        RiseExtraAccelerationY: CharacterJump2ExtraAccelerationY,
        RiseTotalTime: CharacterJump2TotalTime,
        InitialVelocityX: 1f,
        InitialVelocityY: -3f,
        AccelerationX: 0f,
        AccelerationY: 0f,
        ExtraAccelerationX: 1.2f,
        ExtraAccelerationY: 0.1f,
        TotalTime: 8f,
        AnimationVariant: 0f,
        TakeoffAnimationEnabled: 0f,
        Cooldown: 0f);

    private static readonly CharacterFlyMotionProfile CharacterHorizontalFlyProfile = new(
        "horizontal",
        RiseInitialVelocityX: CharacterJump2InitialVelocityX,
        RiseInitialVelocityY: CharacterJump2InitialVelocityY,
        RiseAccelerationX: CharacterJump2AccelerationX,
        RiseAccelerationY: CharacterJump2AccelerationY,
        RiseExtraAccelerationX: CharacterJump2ExtraAccelerationX,
        RiseExtraAccelerationY: CharacterJump2ExtraAccelerationY,
        RiseTotalTime: CharacterJump2TotalTime,
        InitialVelocityX: 8f,
        InitialVelocityY: 0f,
        AccelerationX: 0f,
        AccelerationY: 0f,
        ExtraAccelerationX: 2.4f,
        ExtraAccelerationY: 0f,
        TotalTime: 8f,
        AnimationVariant: 1f,
        TakeoffAnimationEnabled: 0f,
        Cooldown: 0f);

    private static readonly IReadOnlyDictionary<string, CharacterFlyMotionProfile> CharacterDefaultFlyProfiles =
        new Dictionary<string, CharacterFlyMotionProfile>(StringComparer.OrdinalIgnoreCase)
        {
            [CharacterTakeoffOnlyFlyProfile.Name] = CharacterTakeoffOnlyFlyProfile,
            [CharacterGlideFlyProfile.Name] = CharacterGlideFlyProfile,
            [CharacterHorizontalFlyProfile.Name] = CharacterHorizontalFlyProfile
        };

    private static readonly IReadOnlyDictionary<string, string> CharacterDefaultWingFlightModes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["wing10"] = CharacterTakeoffOnlyFlyProfile.Name,
            ["wing31"] = CharacterTakeoffOnlyFlyProfile.Name,
            ["wing18"] = CharacterHorizontalFlyProfile.Name,
            ["wing32"] = CharacterHorizontalFlyProfile.Name,
            ["wing34"] = CharacterHorizontalFlyProfile.Name,
            ["wing35"] = CharacterHorizontalFlyProfile.Name,
            ["wing36"] = CharacterHorizontalFlyProfile.Name,
            ["wing37"] = CharacterHorizontalFlyProfile.Name,
            ["wing38"] = CharacterHorizontalFlyProfile.Name,
            ["wing40"] = CharacterHorizontalFlyProfile.Name,
            ["wing41"] = CharacterHorizontalFlyProfile.Name,
            ["wing42"] = CharacterHorizontalFlyProfile.Name,
            ["wing43"] = CharacterHorizontalFlyProfile.Name,
            ["wing45"] = CharacterHorizontalFlyProfile.Name
        };

    private static readonly CharacterWingFlightProfileRules CharacterFallbackWingFlightRules = new(
        Source: "built-in",
        DefaultMode: CharacterGlideFlyProfile.Name,
        Profiles: CharacterDefaultFlyProfiles,
        WingModes: CharacterDefaultWingFlightModes);

    private static readonly Lazy<CharacterWingFlightProfileRules> CharacterWingFlightRules = new(
        LoadCharacterWingFlightProfileRules);

    private static CharacterWingFlightProfileRules LoadCharacterWingFlightProfileRules()
    {
        foreach (var configPath in GetCharacterWingFlightProfileConfigCandidates().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(configPath))
            {
                continue;
            }

            try
            {
                var json = File.ReadAllText(configPath, Encoding.UTF8);
                var config = JsonSerializer.Deserialize<CharacterWingFlightProfileConfig>(
                    json,
                    CharacterWingFlightProfileJsonOptions);
                var rules = BuildCharacterWingFlightProfileRules(config, configPath);
                Log.Information(
                    "Wing flight profile config loaded: path={Path} defaultMode={DefaultMode} profiles={ProfileCount} wings={WingCount}",
                    rules.Source,
                    rules.DefaultMode,
                    rules.Profiles.Count,
                    rules.WingModes.Count);
                return rules;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to load wing flight profile config from {Path}; using built-in defaults", configPath);
                return CharacterFallbackWingFlightRules;
            }
        }

        Log.Information("Wing flight profile config not found; using built-in defaults");
        return CharacterFallbackWingFlightRules;
    }

    private static CharacterWingFlightProfileRules BuildCharacterWingFlightProfileRules(
        CharacterWingFlightProfileConfig? config,
        string source)
    {
        if (config is null)
        {
            return CharacterFallbackWingFlightRules;
        }

        var profiles = new Dictionary<string, CharacterFlyMotionProfile>(
            CharacterDefaultFlyProfiles,
            StringComparer.OrdinalIgnoreCase);

        if (config.Profiles is not null)
        {
            foreach (var (mode, entry) in config.Profiles)
            {
                var normalizedMode = NormalizeWingFlightMode(mode);
                if (normalizedMode.Length == 0)
                {
                    continue;
                }

                profiles.TryGetValue(normalizedMode, out var baseProfile);
                profiles[normalizedMode] = CreateCharacterFlyMotionProfile(normalizedMode, entry, baseProfile);
            }
        }

        var defaultMode = NormalizeWingFlightMode(config.DefaultMode);
        if (defaultMode.Length == 0 || !profiles.ContainsKey(defaultMode))
        {
            defaultMode = CharacterGlideFlyProfile.Name;
        }

        var wingModes = config.Wings is null
            ? new Dictionary<string, string>(CharacterDefaultWingFlightModes, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (config.Wings is not null)
        {
            foreach (var (resource, mode) in config.Wings)
            {
                var normalizedMode = NormalizeWingFlightMode(mode);
                if (normalizedMode.Length == 0 || !profiles.ContainsKey(normalizedMode))
                {
                    Log.Warning(
                        "Wing flight profile config ignores resource={Resource} because mode={Mode} is not defined",
                        resource,
                        mode);
                    continue;
                }

                foreach (var token in EnumerateClientResourceTokens(resource))
                {
                    wingModes[token] = normalizedMode;
                }
            }
        }

        return new CharacterWingFlightProfileRules(source, defaultMode, profiles, wingModes);
    }

    private static CharacterFlyMotionProfile CreateCharacterFlyMotionProfile(
        string mode,
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        var rise = ResolveCharacterRiseMotion(entry?.Rise, baseProfile);
        var fly = ResolveCharacterFlyMotion(entry, baseProfile);
        var timeRule = ResolveCharacterFlyTimeRule(entry, baseProfile);
        var cooldownRule = ResolveCharacterFlyCooldownRule(entry, baseProfile);

        return new CharacterFlyMotionProfile(
            mode,
            RiseInitialVelocityX: rise.V0.X,
            RiseInitialVelocityY: rise.V0.Y,
            RiseAccelerationX: rise.A0.X,
            RiseAccelerationY: rise.A0.Y,
            RiseExtraAccelerationX: rise.Aa.X,
            RiseExtraAccelerationY: rise.Aa.Y,
            RiseTotalTime: rise.Time,
            InitialVelocityX: fly.V0.X,
            InitialVelocityY: fly.V0.Y,
            AccelerationX: fly.A0.X,
            AccelerationY: fly.A0.Y,
            ExtraAccelerationX: fly.Aa.X,
            ExtraAccelerationY: fly.Aa.Y,
            TotalTime: fly.Time,
            AnimationVariant: ResolveCharacterFlyAnimationVariant(entry, baseProfile),
            TakeoffAnimationEnabled: ResolveCharacterTakeoffAnimationEnabled(entry, baseProfile),
            Cooldown: entry?.Cooldown ?? baseProfile?.Cooldown ?? 0f,
            TimeAttribute: timeRule.Attribute,
            TimeAttributeScale: timeRule.Scale,
            MinimumTime: timeRule.Minimum,
            MaximumTime: timeRule.Maximum,
            CooldownAttribute: cooldownRule.Attribute,
            CooldownAttributeScale: cooldownRule.Scale,
            MinimumCooldown: cooldownRule.Minimum,
            MaximumCooldown: cooldownRule.Maximum);
    }

    private static (float X, float Y) GetDefaultRiseV0(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.RiseInitialVelocityX ?? CharacterJump2InitialVelocityX,
            baseProfile?.RiseInitialVelocityY ?? CharacterJump2InitialVelocityY);
    }

    private static (float X, float Y) GetDefaultRiseA0(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.RiseAccelerationX ?? CharacterJump2AccelerationX,
            baseProfile?.RiseAccelerationY ?? CharacterJump2AccelerationY);
    }

    private static (float X, float Y) GetDefaultRiseAa(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.RiseExtraAccelerationX ?? CharacterJump2ExtraAccelerationX,
            baseProfile?.RiseExtraAccelerationY ?? CharacterJump2ExtraAccelerationY);
    }

    private static (float X, float Y) GetDefaultFlyV0(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.InitialVelocityX ?? 0f, baseProfile?.InitialVelocityY ?? 0f);
    }

    private static (float X, float Y) GetDefaultFlyA0(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.AccelerationX ?? 0f, baseProfile?.AccelerationY ?? 0f);
    }

    private static (float X, float Y) GetDefaultFlyAa(CharacterFlyMotionProfile? baseProfile)
    {
        return (baseProfile?.ExtraAccelerationX ?? 0f, baseProfile?.ExtraAccelerationY ?? 0f);
    }

    private static ((float X, float Y) V0, (float X, float Y) A0, (float X, float Y) Aa, float Time) ResolveCharacterRiseMotion(
        CharacterWingFlightVectorEntry? rise,
        CharacterFlyMotionProfile? baseProfile)
    {
        var defaultV0 = GetDefaultRiseV0(baseProfile);
        var defaultA0 = GetDefaultRiseA0(baseProfile);
        var defaultAa = GetDefaultRiseAa(baseProfile);
        var v0 = ReadVector2(rise?.V0, defaultV0.X, defaultV0.Y);
        var a0 = ReadVector2(rise?.A0, defaultA0.X, defaultA0.Y);
        var aa = ReadVector2(rise?.Aa, defaultAa.X, defaultAa.Y);
        var time = rise?.Time ?? baseProfile?.RiseTotalTime ?? CharacterJump2TotalTime;

        if (rise?.ForwardSpeed is not null)
        {
            v0.X = rise.ForwardSpeed.Value;
        }

        if (rise?.Gravity is not null)
        {
            a0.Y = rise.Gravity.Value;
        }

        if (rise?.Height is not null && time > 0f)
        {
            v0.Y = (rise.Height.Value - (0.5f * a0.Y * time * time)) / time;
        }

        return (v0, a0, aa, time);
    }

    private static (string? Attribute, float Scale, float? Minimum, float? Maximum) ResolveCharacterFlyTimeRule(
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        if (!string.IsNullOrWhiteSpace(entry?.GlideToFlight?.DurationAttribute))
        {
            return (
                entry.GlideToFlight.DurationAttribute,
                entry.GlideToFlight.DurationScale ?? baseProfile?.TimeAttributeScale ?? 1f,
                entry.GlideToFlight.MinDuration ?? baseProfile?.MinimumTime,
                entry.GlideToFlight.MaxDuration ?? baseProfile?.MaximumTime);
        }

        if (!string.IsNullOrWhiteSpace(entry?.Fly?.TimeAttribute))
        {
            return (
                entry.Fly.TimeAttribute,
                entry.Fly.TimeScale ?? baseProfile?.TimeAttributeScale ?? 1f,
                entry.Fly.MinTime ?? baseProfile?.MinimumTime,
                entry.Fly.MaxTime ?? baseProfile?.MaximumTime);
        }

        return (
            baseProfile?.TimeAttribute,
            baseProfile?.TimeAttributeScale ?? 1f,
            baseProfile?.MinimumTime,
            baseProfile?.MaximumTime);
    }

    private static (string? Attribute, float Scale, float? Minimum, float? Maximum) ResolveCharacterFlyCooldownRule(
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        if (!string.IsNullOrWhiteSpace(entry?.CooldownAttribute))
        {
            return (
                entry.CooldownAttribute,
                entry.CooldownScale ?? baseProfile?.CooldownAttributeScale ?? 1f,
                entry.MinCooldown ?? baseProfile?.MinimumCooldown,
                entry.MaxCooldown ?? baseProfile?.MaximumCooldown);
        }

        return (
            baseProfile?.CooldownAttribute,
            baseProfile?.CooldownAttributeScale ?? 1f,
            baseProfile?.MinimumCooldown,
            baseProfile?.MaximumCooldown);
    }


    private static ((float X, float Y) V0, (float X, float Y) A0, (float X, float Y) Aa, float Time) ResolveCharacterFlyMotion(
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        var defaultV0 = GetDefaultFlyV0(baseProfile);
        var defaultA0 = GetDefaultFlyA0(baseProfile);
        var defaultAa = GetDefaultFlyAa(baseProfile);
        var v0 = ReadVector2(entry?.Fly?.V0, defaultV0.X, defaultV0.Y);
        var a0 = ReadVector2(entry?.Fly?.A0, defaultA0.X, defaultA0.Y);
        var aa = ReadVector2(entry?.Fly?.Aa, defaultAa.X, defaultAa.Y);
        var time = entry?.Fly?.Time ?? baseProfile?.TotalTime ?? 0f;

        if (entry?.GlideToFlight is null)
        {
            return (v0, a0, aa, time);
        }

        var transition = entry.GlideToFlight;
        var duration = transition.Duration ?? time;
        if (duration <= 0f)
        {
            duration = 0.1f;
        }

        var glideSpeed = transition.GlideSpeed ?? v0.X;
        var fallSpeed = Math.Abs(transition.FallSpeed ?? Math.Max(0f, -v0.Y));
        var initialVerticalSpeed = -fallSpeed;
        var flightSpeed = transition.FlightSpeed ?? (glideSpeed + (aa.X * duration));
        var finalVerticalSpeed = transition.FinalVerticalSpeed ?? 0f;

        v0 = (glideSpeed, initialVerticalSpeed);
        a0 = (0f, 0f);
        aa = ((flightSpeed - glideSpeed) / duration, (finalVerticalSpeed - initialVerticalSpeed) / duration);
        time = duration;

        return (v0, a0, aa, time);
    }

    private static float ResolveCharacterFlyAnimationVariant(
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        if (!string.IsNullOrWhiteSpace(entry?.FlyAnimation))
        {
            return ParseCharacterFlyAnimationVariant(entry.FlyAnimation, baseProfile?.AnimationVariant ?? 0f);
        }

        return entry?.FlyAnim ?? baseProfile?.AnimationVariant ?? 0f;
    }

    private static float ResolveCharacterTakeoffAnimationEnabled(
        CharacterWingFlightProfileEntry? entry,
        CharacterFlyMotionProfile? baseProfile)
    {
        if (!string.IsNullOrWhiteSpace(entry?.TakeoffAnimation))
        {
            return ParseCharacterTakeoffAnimationEnabled(entry.TakeoffAnimation, baseProfile?.TakeoffAnimationEnabled ?? 0f);
        }

        return entry?.Takeoff ?? baseProfile?.TakeoffAnimationEnabled ?? 0f;
    }

    private static float ParseCharacterFlyAnimationVariant(string animation, float fallback)
    {
        var normalized = animation.Trim();
        if (normalized.Equals("fly", StringComparison.OrdinalIgnoreCase))
        {
            return 0f;
        }

        if (normalized.StartsWith("fly", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(normalized[3..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var flyIndex))
        {
            return Math.Max(0, flyIndex);
        }

        return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0f, parsed)
            : fallback;
    }

    private static float ParseCharacterTakeoffAnimationEnabled(string animation, float fallback)
    {
        var normalized = animation.Trim();
        if (normalized.Equals("takeoff", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            return 1f;
        }

        if (normalized.Equals("stdjumpup", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("stdjump", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("jumpup", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("fallback", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return 0f;
        }

        return float.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;
    }

    private static (float X, float Y) ReadVector2(float[]? values, float defaultX, float defaultY)
    {
        return values is { Length: >= 2 }
            ? (values[0], values[1])
            : (defaultX, defaultY);
    }

    private static string NormalizeWingFlightMode(string? mode)
    {
        return (mode ?? string.Empty).Trim();
    }

    private static IEnumerable<string> GetCharacterWingFlightProfileConfigCandidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Config", CharacterWingFlightProfileConfigFileName);
        yield return Path.Combine(Directory.GetCurrentDirectory(), "Config", CharacterWingFlightProfileConfigFileName);
        yield return Path.Combine(Directory.GetCurrentDirectory(), "src", "AvatarStar.Server.Game", "Config", CharacterWingFlightProfileConfigFileName);
    }

    internal sealed record GameWeaponRuntimeStats(
        float CoolDown,
        float FireTime,
        float Range,
        int AmmoOneClip,
        float ShotSpread,
        int ShootBulletCount,
        bool HasExplosionRadius,
        float ExplodeTime,
        float ReadyTime,
        float ThrowOutTime,
        float Gravity,
        float OwnerType,
        float TrajectoryValue,
        float ExplodeParticleHasBuff,
        float ExtraProjectileValue0,
        float ExtraProjectileValue1,
        float ExtraProjectileValue2,
        float SightMouseSensitivity,
        float SightMoveSpeedOffset);

    private static readonly string[] AvatarBlobKeys =
    {
        "skin",
        "eye",
        "mouth",
        "nose",
        "ear",
        "beard",
        "hair",
        "helmet",
        "underwear",
        "outerwear",
        "trousers",
        "glove",
        "shoes",
        "decal",
        "movable",
        "immobile",
        "immobileUp",
        "immobileDown"
    };

    private readonly PracticeRoomManager _practiceRoomManager;
    private readonly PlayerStore _playerStore;
    private readonly Func<byte[], Task> _sendPayloadAsync;
    private readonly string _remoteLabel;
    private readonly IPAddress _remoteAddress;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ChannelState _state = ChannelState.AwaitClientSeed;
    private int _currentRoomId;
    private bool _returnedToRoomFromGame;
    // Set when the socket is gone, so deferred sends scheduled by a skill activation (the packet155
    // ability state reply, and the retries that follow the in-game init) are skipped instead of
    // throwing ObjectDisposedException on a dead socket.
    private volatile bool _clientDisconnected;
    private uint _xorInState;
    private uint _xorOutState;
    private int _playerEnteringClearRetriesRemaining;
    private int _silentLoadoutHudRefreshRetriesRemaining;
    private bool _localPlayerEnterPacketSent;
    private bool _localPlayerEnterBroadcastSent;
    private int _gameInitSpawnHandshakeStarted;
    private int _gameInitSpawnHandshakeGeneration;
    private int _activeClientGameInitRefreshSent;
    private long _candidateCharacterId;
    private long _currentCharacterId;
    private byte _localGameUid = LocalGameUid;
    private byte _currentWeaponSlot;
    private byte _previousWeaponSlot;
    private PracticeRoomManager.PracticeRoomSession? _currentGameRoom;
    private readonly HashSet<byte> _knownGamePlayerUids = new();
    // Ability ids the local player currently has open on the client (opened by the packet162
    // ability frame of a quick slot). Packet 155 closes them, so they are sent when another quick
    // slot is activated, the way the retail server does.
    private readonly HashSet<byte> _openSkillAbilityIds = new();

    // 「冒险远征」的 boss 实体包（packet104）一局只发一次：官方抓包里开局那三条
    // （BOSS 一阶/二阶/三阶）之后整局都不再出现。
    private int _bossStageEntitiesSent;

    /// <summary>本地出生前补发的 packet104 ×3 + packet212（一局一次，见 SendBossSpawnPreludeAsync）。</summary>
    private int _bossSpawnPreludeSent;

    // 冒险远征（boss 图）的状态流：packet198（阶段/朝向/血量）+ packet199（本阶段剩余时间），
    // 官方每 200ms 一条；本地在 151(10.0) 倒计时开始、对局结束停止。
    private CancellationTokenSource? _bossStateLoopCts;
    private double _bossStageSecondsRemaining;
    private int _bossStateStageIndex;
    private bool _bossPlayerSpawned;
    private volatile bool _bossClientLoadingComplete;

    // boss 动作轨道（packet198）的起点：本地出生（packet111）那一刻开始推进。
    private DateTimeOffset _bossStateTrackStartedAtUtc;
    private int _bossStateTrackStageIndex = -1;

    // Live Healing Beacon pulse loops (one per placed device). Each loop heals the teammates
    // around the device every two seconds until the level's total heal is used up.
    private readonly HashSet<CancellationTokenSource> _healingBeaconLoops = new();
    private readonly Dictionary<string, DateTimeOffset> _recentProjectileNotifyByKey = new();
    private CancellationTokenSource? _knifeAutoRearmCts;
    private CancellationTokenSource? _gameMatchTimerCts;
    private DateTimeOffset? _gameMatchStartedAt;
    private int _movementDebugSamplesRemaining = MovementDebugSampleLogLimit;
    private byte _lastGameMovementInputByte;
    private byte _lastGameMovementTick;
    private bool _hasLastGameMovementInputByte;
    private int? _setCurrentHealthOverride;
    private float? _setWalkSpeedOverride;
    private float? _setJumpAirSpeedOverride;
    private float? _setJump2EndHeightOverride;
    private readonly Dictionary<long, int> _setBulletAmmoOneClipOverridesByItemId = new();
    private readonly Dictionary<long, float> _setWeaponFireTimeOverridesByItemId = new();
    public PracticeRoomChannelProtocol(
        PracticeRoomManager practiceRoomManager,
        PlayerStore playerStore,
        Func<byte[], Task> sendPayloadAsync,
        IPAddress remoteAddress,
        string remoteLabel)
    {
        _practiceRoomManager = practiceRoomManager;
        _playerStore = playerStore;
        _sendPayloadAsync = sendPayloadAsync;
        _remoteAddress = remoteAddress;
        _remoteLabel = remoteLabel;
    }

    public async Task HandleAsync(PacketReader reader)
    {
        if (_state == ChannelState.AwaitClientSeed)
        {
            await HandleClientSeedAsync(reader);
            return;
        }

        XorNetworkCodec.DecodeInPlace(reader.Data, ref _xorInState);
        await HandleDecodedAsync(reader);
    }

    public void OnClientDisconnected()
    {
        _clientDisconnected = true;
        _ = CleanupAfterDisconnectAsync();
    }

    private async Task CleanupAfterDisconnectAsync()
    {
        try
        {
            await CleanupRoomStateAsync(sendLeaveAck: false, trigger: "disconnect");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Channel disconnect cleanup failed from {Remote}", _remoteLabel);
        }
    }

    private async Task HandleClientSeedAsync(PacketReader reader)
    {
        // The channel seed packet itself is still XORed with the fixed initial states.
        // Only after exchanging the one-byte seeds do both sides reset to CRC32_TABLE[seed].
        var initialInState = XorInInitial;
        XorNetworkCodec.DecodeInPlace(reader.Data, ref initialInState);

        if (!reader.TryReadByte(out var clientSeed))
        {
            Log.Warning("Channel handshake failed from {Remote}: missing client seed payload", _remoteLabel);
            return;
        }

        _xorInState = XorNetworkCodec.SeedState(clientSeed);

        var serverSeedPayload = new[] { DefaultServerSeed };
        var initialOutState = XorOutInitial;
        XorNetworkCodec.EncodeInPlace(serverSeedPayload.AsSpan(), ref initialOutState);
        await _sendPayloadAsync(serverSeedPayload);

        _xorOutState = XorNetworkCodec.SeedState(DefaultServerSeed);
        _state = ChannelState.AwaitClientHello;

        Log.Information(
            "Channel handshake accepted from {Remote}: clientSeed=0x{ClientSeed:X2} serverSeed=0x{ServerSeed:X2}",
            _remoteLabel,
            clientSeed,
            DefaultServerSeed);
    }

    private async Task HandleDecodedAsync(PacketReader reader)
    {
        if (!reader.TryReadShort(out var packetId))
        {
            Log.Warning("Channel packet parse failed from {Remote}: missing opcode", _remoteLabel);
            return;
        }

        if (_state == ChannelState.InGame && _currentGameRoom?.GameType == LobbyLevelCatalog.ParkGameType &&
            packetId == 4 && reader.Remaining == 0)
        {
            await CleanupRoomStateAsync(sendLeaveAck: true, trigger: "park-leave");
            return;
        }

        // Ended matches still accept ping and voluntary leave, but cannot replay
        // attacks, skills, spawn-ready or duplicate entry while the result is shown.
        if (_state == ChannelState.InGame && _currentGameRoom is { } activeRoom &&
            _practiceRoomManager.IsGameFinished(activeRoom.RoomId) && packetId is not (3 or 104 or 121)) return;

        switch (_state)
        {
            case ChannelState.AwaitClientHello when packetId == 0:
                await HandleClientHelloAsync(reader);
                break;
            case ChannelState.AwaitRoomEnter when packetId == 2:
                await HandlePacket2RoomEnterAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 3:
                await HandlePacket3LeaveRoomAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 6:
                await HandlePacket6RoomChangeOptionAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 8:
                await HandlePacket8RoomReadyAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 10:
                await HandlePacket10StartGameAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 12:
                await HandlePacket12ChangeSlotAsync(reader);
                break;
            case ChannelState.InRoom when packetId == 100:
                await HandlePacket100EnterGameAsync(reader);
                break;
            case ChannelState.InGame when packetId == 3:
                await HandlePacket3LeaveRoomAsync(reader);
                break;
            case ChannelState.InGame when packetId == 100:
                await HandlePacket100DuplicateEnterGameAsync(reader);
                break;
            case ChannelState.InGame when packetId == 102:
                await HandlePacket102InGameChatAsync(reader);
                break;
            case ChannelState.InGame when packetId == 103:
                await HandlePacket103GameCharacterRequestAsync(reader);
                break;
            case ChannelState.InGame when packetId == 104:
                await HandlePacket104GamePingAsync(reader);
                break;
            case ChannelState.InGame when packetId == 105:
                await HandlePacket105GameSyncAsync(reader);
                break;
            case ChannelState.InGame when packetId == 106:
                await HandlePacket106GameActionPoseAsync(reader);
                break;
            case ChannelState.InGame when packetId == 107:
                await HandleGrenadeLauncherDetonationAsync(reader);
                break;
            case ChannelState.InGame when packetId == 112:
                await HandlePacket112GameActionVectorAsync(reader);
                break;
            case ChannelState.InGame when packetId == 113:
                await HandlePacket113GameActionScalarAsync(reader);
                break;
            case ChannelState.InGame when packetId == 114:
                await HandlePacket114GameProjectileNotifyAsync(reader);
                break;
            case ChannelState.InGame when packetId == 117:
                await HandlePacket117GameReloadAsync(reader);
                break;
            case ChannelState.InGame when packetId == 118:
                await HandlePacket118GameDropWeaponAsync(reader);
                break;
            case ChannelState.InGame when packetId == 120:
                await HandlePacket120GameClientNotifyAsync(reader);
                break;
            case ChannelState.InGame when packetId == 125:
                HandlePacket125GamePickUpDropItem(reader);
                break;
            case ChannelState.InGame when packetId == 121:
                await HandlePacket121LeaveGameAsync(reader);
                break;
            case ChannelState.InGame when packetId == GameSkillActivateRequestPacketId:
                await HandlePacket136GameSkillActivateAsync(reader);
                break;
            case ChannelState.InGame when packetId == 151:
                HandlePlacedProfessionDeviceReport(reader.RemainingSpan);
                break;
            case ChannelState.InGame when packetId == GameSkillCastRequestPacketId:
                await HandlePacket152GameSkillCastAsync(reader);
                break;
            case ChannelState.InGame when packetId == 137:
                await HandlePacket137GameClientReadyAsync(reader);
                break;
            case ChannelState.InGame when packetId == 141:
                await HandlePacket141GameSpawnReadyAsync(reader);
                break;
            case ChannelState.InGame when packetId == 142:
                await HandlePacket142GameReloadReadyAsync(reader);
                break;
            case ChannelState.InGame when packetId == 143:
                await HandlePacket143GameActionStateAsync(reader);
                break;
            case ChannelState.InGame when packetId == 156:
                await HandlePacket156GameInfoOverlayRequestAsync(reader);
                break;
            case ChannelState.InGame when packetId == 162:
                await HandlePacket162ConfirmRefreshBornPointAsync(reader);
                break;
            case ChannelState.InGame when packetId == 157:
                await HandlePacket157GameClientNoPayloadAsync(reader);
                break;
            default:
                if (_state == ChannelState.InGame)
                {
                    var payload = reader.RemainingSpan.ToArray();
                    if (TryExtractSlashCommand(payload, out var command) &&
                        await TryHandleInGameCommandAsync(packetId, command))
                    {
                        break;
                    }

                    // Dump the raw payload so unmapped in-game packets (for example a skill the
                    // client activates through a code path we have not mapped yet) can be
                    // identified from the server log without re-running the client.
                    Log.Warning(
                        "Unhandled in-game channel packet packetId={PacketId} payloadBytes={PayloadBytes} payloadHex={PayloadHex} remote={Remote}",
                        packetId,
                        payload.Length,
                        Convert.ToHexString(payload),
                        _remoteLabel);
                    break;
                }

                Log.Warning(
                    "Unhandled channel packet state={State} packetId={PacketId} remaining={Remaining} remote={Remote}",
                    _state,
                    packetId,
                    reader.Remaining,
                    _remoteLabel);
                break;
        }
    }

    private async Task HandlePacket102InGameChatAsync(PacketReader reader)
    {
        var payload = reader.RemainingSpan.ToArray();
        if (_state != ChannelState.InGame || _currentGameRoom is not { } room)
            return;

        if (!reader.TryReadString(out var destination, PracticeRoomManager.BattleChatTargetBytes) ||
            !reader.TryReadString(out var message, PracticeRoomManager.BattleChatTextBytes) || reader.Remaining != 0)
        {
            // Keep the legacy command transport used by older clients.
            if (TryExtractSlashCommand(payload, out var legacyCommand))
                await TryHandleInGameCommandAsync(102, legacyCommand);
            return;
        }

        message = message.Trim();
        if (message.Equals("/chat", StringComparison.OrdinalIgnoreCase))
        {
            await _practiceRoomManager.OpenBattleChatPanelAsync(room.RoomId, this);
            return;
        }
        if (message.StartsWith('/') && await TryHandleInGameCommandAsync(102, message))
            return;

        var scope = destination.ToLowerInvariant() switch
        {
            "" or "/g" or "/all" => PracticeRoomManager.BattleChatScope.All,
            "/c" or "/t" or "/team" => PracticeRoomManager.BattleChatScope.Team,
            _ when !destination.StartsWith('/') => PracticeRoomManager.BattleChatScope.Whisper,
            _ => (PracticeRoomManager.BattleChatScope?)null
        };
        if (!scope.HasValue)
            return;

        var error = await _practiceRoomManager.SendBattleChatAsync(this, null, 0, scope.Value, destination.Trim(), message);
        if (error is not null)
            await SendBattleChatLineAsync("/info", "", error);
    }

    internal Task SendBattleChatLineAsync(string channel, string sender, string message)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(101);
        writer.WriteString(channel);
        writer.WriteString(sender);
        writer.WriteString(message);
        return SendPacketAsync(writer);
    }

    private async Task<bool> TryHandleInGameCommandAsync(short packetId, string command)
    {
        if (IsSetCommand(command))
        {
            return await TryHandleSetCommandAsync(packetId, command);
        }

        if (!IsTeleportCommand(command))
        {
            return false;
        }

        var args = command.Length <= TeleportCommandName.Length
            ? string.Empty
            : command[TeleportCommandName.Length..].Trim();
        if (args.Length == 0)
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=missing-target",
                _remoteLabel,
                packetId,
                command);
            return true;
        }

        if (_currentGameRoom is null)
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=no-active-room",
                _remoteLabel,
                packetId,
                command);
            return true;
        }

        var currentPosition = TryGetLocalGamePosition(out var localPosition)
            ? localPosition
            : (PracticeRoomManager.GamePosition?)null;
        if (TryParseTeleportCoordinates(args, currentPosition, out var coordinates, out var usesRelativeCoordinates))
        {
            await TeleportLocalPlayerToAsync(coordinates, packetId);
            return true;
        }

        if (usesRelativeCoordinates)
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-relative-coordinates currentPositionKnown={CurrentPositionKnown}",
                _remoteLabel,
                packetId,
                command,
                currentPosition.HasValue);
            return true;
        }

        if (!_practiceRoomManager.TryFindGamePlayerPositionByName(
                _currentGameRoom.RoomId,
                args,
                out var target))
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} target={Target} reason=target-not-found-or-no-position",
                _remoteLabel,
                packetId,
                command,
                args);
            return true;
        }

        await TeleportLocalPlayerToAsync(target, packetId);
        return true;
    }

    private bool TryGetLocalGamePosition(out PracticeRoomManager.GamePosition position)
    {
        position = default;

        if (_currentGameRoom is null ||
            !_practiceRoomManager.TryFindGamePlayerPositionByName(
                _currentGameRoom.RoomId,
                _localGameUid.ToString(CultureInfo.InvariantCulture),
                out var playerPosition))
        {
            return false;
        }

        position = playerPosition.Position;
        return true;
    }

    private async Task TeleportLocalPlayerToAsync(
        PracticeRoomManager.GamePlayerPosition target,
        short packetId)
    {
        if (_currentGameRoom is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var position = target.Position with { LastSeenAt = now };
        await SendPacket111GameTeleportAsync(
            RawToWorldCoordinate(position.XRaw),
            RawToWorldCoordinate(position.YRaw),
            RawToWorldCoordinate(position.ZRaw),
            0f,
            "nickname");
        var broadcastCount = await ApplyLocalTeleportAsync(position, now);

        Log.Information(
            "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} target={TargetName} targetUid={TargetUid} positionRaw=({X},{Y},{Z}) positionWorld=({WorldX},{WorldY},{WorldZ}) yawRaw={Yaw} facingRaw=({Facing0},{Facing1}) broadcastCount={BroadcastCount}",
            TeleportCommandName,
            _remoteLabel,
            packetId,
            _localGameUid,
            target.CharacterName,
            target.Uid,
            position.XRaw,
            position.YRaw,
            position.ZRaw,
            FormatProtocolFloat(RawToWorldCoordinate(position.XRaw)),
            FormatProtocolFloat(RawToWorldCoordinate(position.YRaw)),
            FormatProtocolFloat(RawToWorldCoordinate(position.ZRaw)),
            position.YawRaw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            position.Facing0Raw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            position.Facing1Raw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            broadcastCount);
    }

    private async Task TeleportLocalPlayerToAsync(
        TeleportCoordinates target,
        short packetId)
    {
        if (_currentGameRoom is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var position = target.Position with { LastSeenAt = now };
        var coordinateSource = target.Relative ? "relative-coordinates" : "coordinates";
        await SendPacket111GameTeleportAsync(target.X, target.Y, target.Z, 0f, coordinateSource);
        var broadcastCount = await ApplyLocalTeleportAsync(position, now);

        Log.Information(
            "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} source={Source} positionWorld=({WorldX},{WorldY},{WorldZ}) positionRaw=({X},{Y},{Z}) yawRaw={Yaw} facingRaw=({Facing0},{Facing1}) broadcastCount={BroadcastCount}",
            TeleportCommandName,
            _remoteLabel,
            packetId,
            _localGameUid,
            coordinateSource,
            FormatProtocolFloat(target.X),
            FormatProtocolFloat(target.Y),
            FormatProtocolFloat(target.Z),
            position.XRaw,
            position.YRaw,
            position.ZRaw,
            position.YawRaw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            position.Facing0Raw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            position.Facing1Raw?.ToString(CultureInfo.InvariantCulture) ?? "-",
            broadcastCount);
    }

    private async Task<int> ApplyLocalTeleportAsync(
        PracticeRoomManager.GamePosition position,
        DateTimeOffset now)
    {
        if (_currentGameRoom is null)
        {
            return 0;
        }

        var (flags, optionalPayload) = BuildTeleportMovementPayload(position);
        var movement = new PracticeRoomManager.GameMovementDelta(
            _localGameUid,
            NextGameMovementTick(),
            flags,
            optionalPayload,
            now);

        await SendPacket110GameMovementAsync(movement);
        _practiceRoomManager.UpdateGameMovement(_currentGameRoom.RoomId, movement);
        _practiceRoomManager.UpdateGamePosition(_currentGameRoom.RoomId, _localGameUid, position);

        return await _practiceRoomManager.BroadcastGameMovementAsync(
            _currentGameRoom.RoomId,
            this,
            movement);
    }

    internal async Task SendSamuraiMoveAsync(int roomId, PracticeRoomManager.GamePosition position)
    {
        if (_currentGameRoom?.RoomId != roomId || _clientDisconnected) return;
        await SendPacket111GameTeleportAsync(RawToWorldCoordinate(position.XRaw),
            RawToWorldCoordinate(position.YRaw), RawToWorldCoordinate(position.ZRaw),
            (position.Facing0Raw ?? position.YawRaw ?? 0) / 8192f, "samurai");
        await ApplyLocalTeleportAsync(position, position.LastSeenAt);
    }

    private byte NextGameMovementTick()
    {
        unchecked
        {
            _lastGameMovementTick = (byte)(_lastGameMovementTick + 1);
        }

        return _lastGameMovementTick;
    }

    private static bool IsTeleportCommand(string command)
    {
        if (!command.StartsWith(TeleportCommandName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return command.Length == TeleportCommandName.Length ||
            char.IsWhiteSpace(command[TeleportCommandName.Length]);
    }

    private static bool IsSetCommand(string command)
    {
        if (!command.StartsWith(SetCommandName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return command.Length == SetCommandName.Length ||
            char.IsWhiteSpace(command[SetCommandName.Length]);
    }

    private static bool TryParseTeleportCoordinates(
        string args,
        PracticeRoomManager.GamePosition? currentPosition,
        out TeleportCoordinates coordinates,
        out bool usesRelativeCoordinates)
    {
        coordinates = default;
        usesRelativeCoordinates = false;

        var parts = args.Split(
            [' ', ',', '\t'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3)
        {
            return false;
        }

        usesRelativeCoordinates = IsRelativeCoordinate(parts[0]) ||
            IsRelativeCoordinate(parts[1]) ||
            IsRelativeCoordinate(parts[2]);
        if (usesRelativeCoordinates && currentPosition is null)
        {
            return false;
        }

        var currentX = currentPosition.HasValue ? RawToWorldCoordinate(currentPosition.Value.XRaw) : 0f;
        var currentY = currentPosition.HasValue ? RawToWorldCoordinate(currentPosition.Value.YRaw) : 0f;
        var currentZ = currentPosition.HasValue ? RawToWorldCoordinate(currentPosition.Value.ZRaw) : 0f;
        if (!TryParseWorldCoordinateComponent(parts[0], currentX, out var x) ||
            !TryParseWorldCoordinateComponent(parts[1], currentY, out var y) ||
            !TryParseWorldCoordinateComponent(parts[2], currentZ, out var z))
        {
            return false;
        }

        var xRaw = WorldToRawCoordinate(x);
        var yRaw = WorldToRawCoordinate(y);
        var zRaw = WorldToRawCoordinate(z);
        var position = new PracticeRoomManager.GamePosition(
            xRaw,
            yRaw,
            zRaw,
            null,
            null,
            null,
            DateTimeOffset.UtcNow);
        coordinates = new TeleportCoordinates(
            RawToWorldCoordinate(xRaw),
            RawToWorldCoordinate(yRaw),
            RawToWorldCoordinate(zRaw),
            usesRelativeCoordinates,
            position);
        return true;
    }

    private static bool TryParseWorldCoordinateComponent(
        string value,
        float currentCoordinate,
        out float coordinate)
    {
        coordinate = 0f;

        if (IsRelativeCoordinate(value))
        {
            var offsetText = value[1..];
            if (offsetText.Length == 0)
            {
                coordinate = currentCoordinate;
                return true;
            }

            if (!TryParseWorldCoordinate(offsetText, out var offset))
            {
                return false;
            }

            coordinate = currentCoordinate + offset;
            return true;
        }

        return TryParseWorldCoordinate(value, out coordinate);
    }

    private static bool TryParseWorldCoordinate(string value, out float coordinate)
    {
        coordinate = 0f;

        if (!float.TryParse(
                value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var parsed) ||
            float.IsNaN(parsed) ||
            float.IsInfinity(parsed))
        {
            return false;
        }

        coordinate = parsed;
        return true;
    }

    private static bool IsRelativeCoordinate(string value)
    {
        return value.StartsWith("~", StringComparison.Ordinal);
    }

    private static short WorldToRawCoordinate(float coordinate)
    {
        var rounded = MathF.Round(coordinate * MovementRawCoordinateScale, MidpointRounding.AwayFromZero);
        var clamped = Math.Clamp(rounded, short.MinValue, short.MaxValue);
        return (short)clamped;
    }

    private static float RawToWorldCoordinate(short raw)
    {
        return raw / MovementRawCoordinateScale;
    }

    private static bool TryExtractSlashCommand(byte[] payload, out string command)
    {
        const int MaxCommandBytes = 256;
        command = string.Empty;

        for (var offset = 0; offset <= payload.Length - sizeof(int); offset++)
        {
            var length =
                payload[offset] |
                (payload[offset + 1] << 8) |
                (payload[offset + 2] << 16) |
                (payload[offset + 3] << 24);
            if (length <= 0 || length > MaxCommandBytes || offset + sizeof(int) + length > payload.Length)
            {
                continue;
            }

            var candidate = Encoding.UTF8.GetString(payload, offset + sizeof(int), length).Trim();
            if (candidate.StartsWith("/", StringComparison.Ordinal))
            {
                command = candidate;
                return true;
            }
        }

        for (var offset = 0; offset <= payload.Length - sizeof(short); offset++)
        {
            var length = payload[offset] | (payload[offset + 1] << 8);
            if (length <= 0 || length > MaxCommandBytes || offset + sizeof(short) + length > payload.Length)
            {
                continue;
            }

            var candidate = Encoding.UTF8.GetString(payload, offset + sizeof(short), length).Trim();
            if (candidate.StartsWith("/", StringComparison.Ordinal))
            {
                command = candidate;
                return true;
            }
        }

        for (var offset = 0; offset < payload.Length; offset++)
        {
            var length = (int)payload[offset];
            if (length <= 0 || length > MaxCommandBytes || offset + 1 + length > payload.Length)
            {
                continue;
            }

            var candidate = Encoding.UTF8.GetString(payload, offset + 1, length).Trim();
            if (candidate.StartsWith("/", StringComparison.Ordinal))
            {
                command = candidate;
                return true;
            }
        }

        for (var start = 0; start < payload.Length; start++)
        {
            if (payload[start] != (byte)'/')
            {
                continue;
            }

            var end = start + 1;
            while (end < payload.Length &&
                   end - start < MaxCommandBytes &&
                   payload[end] != 0 &&
                   (payload[end] >= 0x20 || payload[end] >= 0x80))
            {
                end++;
            }

            var candidate = Encoding.UTF8.GetString(payload, start, end - start).Trim();
            if (candidate.StartsWith("/", StringComparison.Ordinal))
            {
                command = candidate;
                return true;
            }
        }

        return false;
    }

    internal static (byte Flags, byte[] OptionalPayload) BuildTeleportMovementPayload(
        PracticeRoomManager.GamePosition position)
    {
        var flags = (byte)0x04;
        var payload = new List<byte>(12);

        if (position.YawRaw.HasValue)
        {
            flags |= 0x08;
            WriteInt16LittleEndian(payload, position.YawRaw.Value);
        }

        WriteInt16LittleEndian(payload, position.XRaw);
        WriteInt16LittleEndian(payload, position.YRaw);
        WriteInt16LittleEndian(payload, position.ZRaw);

        if (position.Facing0Raw.HasValue && position.Facing1Raw.HasValue)
        {
            flags |= 0x02;
            WriteInt16LittleEndian(payload, position.Facing0Raw.Value);
            WriteInt16LittleEndian(payload, position.Facing1Raw.Value);
        }

        return (flags, payload.ToArray());
    }

    private static void WriteInt16LittleEndian(List<byte> payload, short value)
    {
        var raw = unchecked((ushort)value);
        payload.Add((byte)raw);
        payload.Add((byte)(raw >> 8));
    }

    private async Task HandleClientHelloAsync(PacketReader reader)
    {
        var helloInt = reader.TryReadInt(out var tempInt) ? tempInt : 0;
        var helloLong = reader.TryReadLong(out var tempLong) ? tempLong : 0;
        _candidateCharacterId = ResolveCandidateCharacterId(helloLong, helloInt);
        // The Android client uses (0, roleId). The Windows client uses the native
        // room hello and does not implement the custom SC143 item-property frame.
        _useCustomReloadAmmoSync = helloInt == 0 && helloLong is > 0 and <= int.MaxValue;

        Log.Information(
            "Channel hello from {Remote}: value0={HelloInt} value1={HelloLong} candidateCharacterId={CandidateCharacterId}",
            _remoteLabel,
            helloInt,
            helloLong,
            _candidateCharacterId);

        await SendPacket15Async();
        _state = ChannelState.AwaitRoomEnter;
    }

    private async Task HandlePacket2RoomEnterAsync(PacketReader reader)
    {
        if (!AvatarStarClientProtocol.TryReadChannelRoomEnter(reader, out var enterRoom))
        {
            Log.Warning("Channel packet2 parse failed from {Remote}", _remoteLabel);
            await SendPacket16RoomEnterResultAsync(null, resultCode: 1);
            return;
        }

        Log.Information(
            "Channel enter room request from {Remote}: roomId={RoomId} token={Token} capability={Capability} hasCapability={HasCapability}",
            _remoteLabel,
            enterRoom.RoomId,
            enterRoom.Token,
            enterRoom.Capability,
            enterRoom.HasCapability);

        if (!_practiceRoomManager.TryGetByRoomId(enterRoom.RoomId, out var pendingRoom))
        {
            await SendPacket16RoomEnterResultAsync(null, resultCode: 1);
            return;
        }

        var enterRequest = ResolveEnteringPlayer(enterRoom, pendingRoom);

        if (!_practiceRoomManager.TryEnterRoom(
                enterRoom.RoomId,
                enterRoom.Password,
                enterRequest,
                out var room,
                out var resultCode))
        {
            await SendPacket16RoomEnterResultAsync(null, resultCode);
            return;
        }

        _currentRoomId = room.RoomId;
        _currentCharacterId = enterRequest.CharacterId;
        await SendPacket16RoomEnterResultAsync(room, resultCode: 0);
        _state = ChannelState.InRoom;
        _practiceRoomManager.RegisterRoomChannel(room.RoomId, this, _currentCharacterId);
        await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId);
        if (_practiceRoomManager.ResolveAutoStartChannel(room) is { } hostChannel)
            await hostChannel.StartRoomGameAsync();
    }

    private async Task HandlePacket3LeaveRoomAsync(PacketReader reader)
    {
        Log.Information(
            "Channel leave room request from {Remote}: roomId={RoomId} remaining={Remaining}",
            _remoteLabel,
            _currentRoomId,
            reader.Remaining);

        await CleanupRoomStateAsync(sendLeaveAck: true, trigger: "packet3-leave-room");
    }

    private async Task CleanupRoomStateAsync(bool sendLeaveAck, string trigger)
    {
        if (_currentRoomId != 0)
        {
            await CleanupGameStateAsync(resetMemberState: false, trigger);

            var roomId = _currentRoomId;
            var characterId = _currentCharacterId;
            _practiceRoomManager.UnregisterRoomChannel(roomId, this);
            if (_practiceRoomManager.TryLeaveRoom(
                    roomId,
                    characterId,
                    out var room,
                    out var roomRemoved) &&
                !roomRemoved &&
                room is not null)
            {
                await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId);
            }

            _currentRoomId = 0;
            _currentCharacterId = 0;
        }

        ResetLocalGameState();
        _returnedToRoomFromGame = false;
        _state = ChannelState.AwaitRoomEnter;

        if (sendLeaveAck)
        {
            await SendPacket17LeaveRoomAsync();
        }

        Log.Information(
            "Channel room cleanup from {Remote}: trigger={Trigger}",
            _remoteLabel,
            trigger);
    }

    private async Task CleanupGameStateAsync(bool resetMemberState, string trigger)
    {
        var parkPlayer = Interlocked.Exchange(ref _activeParkVisitor, null);
        if (parkPlayer is not null)
        {
            parkPlayer.SetParkPresence(this, false, DateTimeOffset.UtcNow);
            await _practiceRoomManager.SaveActivityProgressAsync(parkPlayer.Character.Id);
        }

        var roomId = _currentGameRoom?.RoomId ?? _currentRoomId;
        if (roomId != 0)
        {
            var removedUid = (byte)0;
            var leftGameChannel = false;
            if (resetMemberState &&
                _practiceRoomManager.TryLeaveGame(roomId, _currentCharacterId, this, out var room, out removedUid))
            {
                leftGameChannel = true;
                await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId, except: this);
            }
            else if (!_practiceRoomManager.UnregisterGameChannel(roomId, this, out removedUid))
            {
                removedUid = 0;
            }
            else
            {
                leftGameChannel = true;
                removedUid = removedUid == 0 ? _localGameUid : removedUid;
            }

            if (leftGameChannel && removedUid != 0)
            {
                var broadcastCount = await _practiceRoomManager.BroadcastGamePlayerLeftAsync(
                    roomId,
                    this,
                    removedUid);
                Log.Information(
                    "Channel packet108 broadcast from {Remote}: trigger={Trigger} leftUid={LeftUid} broadcastCount={BroadcastCount}",
                    _remoteLabel,
                    trigger,
                    removedUid,
                    broadcastCount);
            }
        }

        ResetLocalGameState();

        Log.Information(
            "Channel game cleanup from {Remote}: trigger={Trigger} roomId={RoomId} resetMemberState={ResetMemberState}",
            _remoteLabel,
            trigger,
            roomId,
            resetMemberState);
    }

    private void ResetLocalGameState()
    {
        _currentGameRoom = null;
        _endedMatch = null;
        _localGameUid = LocalGameUid;
        _localPlayerEnterPacketSent = false;
        _gameScoreSnapshotSent = false;
        _localPlayerEnterBroadcastSent = false;
        Interlocked.Exchange(ref _gameInitSpawnHandshakeStarted, 0);
        Interlocked.Exchange(ref _activeClientGameInitRefreshSent, 0);
        unchecked
        {
            _gameInitSpawnHandshakeGeneration++;
        }
        _playerEnteringClearRetriesRemaining = 0;
        _silentLoadoutHudRefreshRetriesRemaining = 0;
        _currentWeaponSlot = 0;
        _previousWeaponSlot = 0;
        ClearWeaponReloads();
        _knownGamePlayerUids.Clear();
        lock (_openSkillAbilityIds) _openSkillAbilityIds.Clear();
        Volatile.Write(ref _bossStageEntitiesSent, 0);
        Volatile.Write(ref _bossSpawnPreludeSent, 0);
        StopBossStateLoop();
        _bossPlayerSpawned = false;
        _bossClientLoadingComplete = false;
        _bossStateTrackStartedAtUtc = default;
        _bossStateTrackStageIndex = -1;
        ClearPendingExplosions();
        _movementDebugSamplesRemaining = MovementDebugSampleLogLimit;
        _lastGameMovementInputByte = 0;
        _lastGameMovementTick = 0;
        _hasLastGameMovementInputByte = false;
        _setCurrentHealthOverride = null;
        _setWalkSpeedOverride = null;
        _setJumpAirSpeedOverride = null;
        _setJump2EndHeightOverride = null;
        _setBulletAmmoOneClipOverridesByItemId.Clear();
        _setWeaponFireTimeOverridesByItemId.Clear();
        StopKnifeAutoRearmLoop();
        StopGameMatchTimerLoop();
        StopHealingBeaconLoops();
        _professionSkillCasts.Clear();
        _pendingProfessionDevices.Clear();
    }

    private async Task HandlePacket6RoomChangeOptionAsync(PacketReader reader)
    {
        if (!AvatarStarClientProtocol.TryReadChannelRoomOptionChange(reader, out var optionChange))
        {
            Log.Warning("Channel packet6 parse failed from {Remote}", _remoteLabel);
            return;
        }

        Log.Information(
            "Channel room option change from {Remote}: roomId={RoomId} roomName={RoomName} levelId={LevelId} gameType={GameType} maxClientNum={MaxClientNum} spawnTime={SpawnTime} joinHalfWay={JoinHalfWay} checkBalance={CheckBalance} canBeWatched={CanBeWatched} matching={Matching} enterLimit={EnterLimit}",
            _remoteLabel,
            _currentRoomId,
            optionChange.RoomName,
            optionChange.LevelId,
            optionChange.GameType,
            optionChange.MaxClientNum,
            optionChange.SpawnTime,
            optionChange.JoinHalfWay,
            optionChange.CheckBalance,
            optionChange.CanBeWatched,
            optionChange.Matching,
            optionChange.EnterLimit);

        // 客户端建房/改设置时一般不填地图名（抓包里该字段为空串），
        // 官方服务端是按 levelId 回填地图显示名，这里照做，否则房间列表和房间信息里地图是空白。
        var optionMapName = string.IsNullOrWhiteSpace(optionChange.MapName)
            ? LobbyLevelCatalog.ResolveMapShowName(optionChange.LevelId) ?? string.Empty
            : optionChange.MapName;

        PracticeRoomManager.PracticeRoomSession? room = null;
        var resultCode = 1;
        if (_currentRoomId == 0 ||
            !_practiceRoomManager.TryUpdateRoomOptions(
                _currentRoomId,
                _currentCharacterId,
                new PracticeRoomManager.PracticeRoomUpdateRequest(
                    RoomName: optionChange.RoomName,
                    UsePassword: optionChange.UsePassword,
                    Password: optionChange.Password,
                    LevelId: optionChange.LevelId,
                    GameType: optionChange.GameType,
                    MaxClientNum: optionChange.MaxClientNum,
                    SpawnTime: optionChange.SpawnTime,
                    JoinHalfWay: optionChange.JoinHalfWay,
                    CheckBalance: optionChange.CheckBalance,
                    Matching: optionChange.Matching,
                    CanBeWatched: optionChange.CanBeWatched,
                    MapName: optionMapName,
                    EnterLimit: optionChange.EnterLimit),
                out room,
                out resultCode))
        {
            Log.Warning(
                "Channel packet6 update failed from {Remote}: roomId={RoomId} resultCode={ResultCode}",
                _remoteLabel,
                _currentRoomId,
                resultCode);
            await SendPacket20RoomOptionChangeResultAsync(resultCode);
            return;
        }

        if (room is null)
        {
            Log.Warning("Channel packet6 update produced null room from {Remote}", _remoteLabel);
            await SendPacket20RoomOptionChangeResultAsync(resultCode);
            return;
        }

        await SendPacket2RoomInfoChangedAsync(room);
        await SendPacket4RoomOptionChangedAsync(room);
        await SendPacket18RoomClientListSyncAsync(room);
        await SendPacket20RoomOptionChangeResultAsync(resultCode: 0);
        await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId, except: this);
    }

    private async Task HandlePacket12ChangeSlotAsync(PacketReader reader)
    {
        if (!reader.TryReadByte(out var slotIndex))
        {
            Log.Warning("Channel packet12 parse failed from {Remote}", _remoteLabel);
            return;
        }

        Log.Information(
            "Channel change slot request from {Remote}: roomId={RoomId} slotIndex={SlotIndex}",
            _remoteLabel,
            _currentRoomId,
            slotIndex);

        PracticeRoomManager.PracticeRoomSession? room = null;
        var resultCode = 1;
        if (_currentRoomId == 0 ||
            !_practiceRoomManager.TryMoveMemberSlot(_currentRoomId, _currentCharacterId, slotIndex, out room, out resultCode))
        {
            Log.Warning(
                "Channel packet12 move failed from {Remote}: roomId={RoomId} slotIndex={SlotIndex} resultCode={ResultCode}",
                _remoteLabel,
                _currentRoomId,
                slotIndex,
                resultCode);
            return;
        }

        if (room is null)
        {
            Log.Warning("Channel packet12 move produced null room from {Remote}", _remoteLabel);
            return;
        }

        await SendPacket26SlotChangedAsync(room, _currentCharacterId, slotIndex);
        await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId);
    }

    private async Task HandlePacket8RoomReadyAsync(PacketReader reader)
    {
        if (!reader.TryReadByte(out var readyByte))
        {
            Log.Warning("Channel packet8 ready parse failed from {Remote}", _remoteLabel);
            await SendPacket21GameReadyResultAsync(resultCode: 1);
            return;
        }

        var ready = readyByte != 0;
        PracticeRoomManager.PracticeRoomSession? room = null;
        var resultCode = 1;
        if (_currentRoomId == 0 ||
            !_practiceRoomManager.TrySetMemberReady(_currentRoomId, _currentCharacterId, ready, out room, out resultCode))
        {
            Log.Warning(
                "Channel packet8 ready failed from {Remote}: roomId={RoomId} ready={Ready} resultCode={ResultCode}",
                _remoteLabel,
                _currentRoomId,
                ready,
                resultCode);
            await SendPacket21GameReadyResultAsync(resultCode);
            return;
        }

        Log.Information(
            "Channel packet8 ready from {Remote}: roomId={RoomId} ready={Ready}",
            _remoteLabel,
            _currentRoomId,
            ready);

        await SendPacket21GameReadyResultAsync(resultCode: 0);
        await SendPacket6RoomReadyNotifyAsync(_currentCharacterId, ready);
        await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId);
    }

    private async Task HandlePacket10StartGameAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Warning(
                "Channel packet10 start game from {Remote}: unexpected remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        await StartRoomGameAsync();
    }

    internal long RoomCharacterId => _currentCharacterId;
    private PlayerStore.PlayerState? _activeParkVisitor;

    internal async Task StartRoomGameAsync(bool fromEnterRequest = false)
    {
        Task SendFailureAsync(int resultCode) => fromEnterRequest
            ? SendPacket100GameEnterResultAsync(resultCode)
            : SendPacket22GameStartResultAsync(resultCode);

        if (_state != ChannelState.InRoom || !_practiceRoomManager.TryGetByRoomId(_currentRoomId, out var pendingRoom) ||
            pendingRoom.HostCharacterId != _currentCharacterId)
        {
            await SendFailureAsync(1);
            return;
        }

        List<PlayerStore.PlayerState> party = [];
        var fitnessCost = 0;
        if (pendingRoom.GameType == LobbyLevelCatalog.BossGameType)
        {
            if (!VentureMapCatalog.TryGet(pendingRoom.LevelId, out var map))
            {
                await SendFailureAsync(1);
                return;
            }

            foreach (var member in pendingRoom.Members.Where(member => member.CharacterId > 0))
            {
                if (!_playerStore.TryGetPlayer(member.CharacterId, out var player) ||
                    player.Character.Level < map.Level || player.GetVentureForce() < map.VenturePower)
                {
                    await SendFailureAsync(1);
                    return;
                }
                party.Add(player);
            }

            fitnessCost = map.FitnessConsumer;
            if (party.Count < map.MinCount || party.Count > map.MaxCount)
            {
                await SendFailureAsync(1);
                return;
            }
        }

        if (!_practiceRoomManager.TryStartGame(pendingRoom.RoomId, out var room, out var resultCode,
                fitnessCost == 0 ? null : () => PlayerStore.PlayerState.TryPayVentureFitness(party, fitnessCost)))
        {
            Log.Warning(
                "Channel packet10 start failed from {Remote}: roomId={RoomId} resultCode={ResultCode}",
                _remoteLabel,
                _currentRoomId,
                resultCode);
            await SendFailureAsync(resultCode);
            return;
        }

        if (room is null)
        {
            Log.Warning("Channel packet10 start produced null room from {Remote}", _remoteLabel);
            await SendFailureAsync(resultCode);
            return;
        }

        foreach (var member in party) await _practiceRoomManager.SaveActivityProgressAsync(member.Character.Id);
        if (!fromEnterRequest)
            await SendPacket22GameStartResultAsync(resultCode: 0);
        if (room.GameType == LobbyLevelCatalog.ParkGameType)
        {
            // The original park opens directly from the room option and game-enter frames.
            await SendPacket4RoomOptionChangedAsync(room);
        }
        else
        {
            await SendPacket2RoomInfoChangedAsync(room);
            await SendPacket18RoomClientListSyncAsync(room);
            await SendPacket8GameStartNotifyAsync();
        }
        await _practiceRoomManager.BroadcastGameStartAsync(room.RoomId, this);
        ScheduleDeferredGameEnterSequence(
            room,
            fromEnterRequest ? "packet100-restart" : "packet10-start",
            room.GameType == LobbyLevelCatalog.ParkGameType ? 0 : DeferredGameEnterStartDelayMilliseconds);

        Log.Information(
            "Channel game start accepted from {Remote}: roomId={RoomId} requestPacket={RequestPacket}",
            _remoteLabel,
            room.RoomId,
            fromEnterRequest ? 100 : 10);
    }

    private async Task HandlePacket100EnterGameAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Warning(
                "Channel packet100 enter game from {Remote}: unexpected remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        // The room button can retain its EnterGame callback after returning to the
        // lobby, even when GetSelfRoomInfo already allows editing the waiting room.
        if (reader.Remaining == 0 && _returnedToRoomFromGame &&
            _practiceRoomManager.TryGetByRoomId(_currentRoomId, out var waitingRoom) &&
            waitingRoom is { RoomState: 1, IsBattlefieldMatch: false } &&
            waitingRoom.HostCharacterId == _currentCharacterId &&
            waitingRoom.GameType is not (LobbyLevelCatalog.BossGameType or LobbyLevelCatalog.ParkGameType))
        {
            await StartRoomGameAsync(fromEnterRequest: true);
            return;
        }

        var resultCode = 1;
        if (_currentRoomId == 0 ||
            !_practiceRoomManager.TryEnterGame(_currentRoomId, _currentCharacterId, out var room, out resultCode))
        {
            Log.Warning(
                "Channel packet100 enter failed from {Remote}: roomId={RoomId} resultCode={ResultCode}",
                _remoteLabel,
                _currentRoomId,
                resultCode);
            await SendPacket100GameEnterResultAsync(resultCode);
            return;
        }

        Log.Information(
            "Channel packet100 enter accepted from {Remote}: roomId={RoomId} contextId={ContextId}; waiting for RPC quiet window",
            _remoteLabel,
            room.RoomId,
            room.ContextId);

        await _practiceRoomManager.BroadcastRoomSnapshotAsync(room.RoomId);
        ScheduleDeferredGameEnterSequence(
            room,
            "packet100-enter",
            DeferredGameEnterPacket100DelayMilliseconds);
    }

    private async Task HandlePacket100DuplicateEnterGameAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet100 duplicate enter from {Remote}: trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        if (_currentGameRoom is null)
        {
            Log.Warning("Channel packet100 duplicate enter from {Remote} ignored: no active game room", _remoteLabel);
            await SendPacket100GameEnterResultAsync(resultCode: 1);
            return;
        }

        Log.Information(
            "Channel packet100 duplicate enter from {Remote}: roomId={RoomId}; resending enter result only",
            _remoteLabel,
            _currentGameRoom.RoomId);
        await SendPacket100GameEnterResultAsync(resultCode: 0);
    }

    private async Task BeginGameEnterSequenceAsync(
        PracticeRoomManager.PracticeRoomSession room,
        string source)
    {
        if (_state == ChannelState.InGame && _currentGameRoom is not null)
        {
            Log.Information(
                "Channel game enter duplicate ignored from {Remote}: source={Source} roomId={RoomId}",
                _remoteLabel,
                source,
                _currentGameRoom.RoomId);
            await SendPacket100GameEnterResultAsync(resultCode: 0);
            return;
        }

        var localMember = room.Members.FirstOrDefault(member => member.CharacterId == _currentCharacterId);
        if (localMember is null || ResolvePlayerState(localMember.CharacterId) is not { } localPlayerState)
        {
            Log.Warning("Channel game enter rejected from {Remote}: source={Source} roomId={RoomId} characterId={CharacterId}",
                _remoteLabel, source, room.RoomId, _currentCharacterId);
            await SendPacket100GameEnterResultAsync(resultCode: 1);
            return;
        }

        _state = ChannelState.InGame;
        _returnedToRoomFromGame = false;
        _currentGameRoom = room;
        _endedMatch = null;
        var localCharacterId = localMember.CharacterId;
        var localCharacterName = localMember.CharacterName;
        _localGameUid = _practiceRoomManager.RegisterGameChannel(
            room.RoomId,
            this,
            localCharacterId,
            localCharacterName);
        _practiceRoomManager.ConfigureBattlePlayer(room.RoomId, _localGameUid, ResolveGameTeamId(localMember), localPlayerState);
        if (room.GameType == LobbyLevelCatalog.ParkGameType)
        {
            _activeParkVisitor = localPlayerState;
            localPlayerState.SetParkPresence(this, true, DateTimeOffset.UtcNow);
        }
        UpdateLocalGameSpawnPosition(room, overwriteExisting: true, source);
        _localPlayerEnterPacketSent = false;
        _gameScoreSnapshotSent = false;
        _localPlayerEnterBroadcastSent = false;
        Volatile.Write(ref _gameInitSpawnHandshakeStarted, 0);
        Volatile.Write(ref _activeClientGameInitRefreshSent, 0);
        unchecked
        {
            _gameInitSpawnHandshakeGeneration++;
        }
        _playerEnteringClearRetriesRemaining = 0;
        _silentLoadoutHudRefreshRetriesRemaining = 0;
        _currentWeaponSlot = 0;
        _previousWeaponSlot = 0;
        ClearWeaponReloads();
        _knownGamePlayerUids.Clear();
        lock (_openSkillAbilityIds) _openSkillAbilityIds.Clear();
        Volatile.Write(ref _bossStageEntitiesSent, 0);
        Volatile.Write(ref _bossSpawnPreludeSent, 0);
        StopBossStateLoop();
        _bossPlayerSpawned = false;
        _bossClientLoadingComplete = false;
        _bossStateTrackStartedAtUtc = default;
        _bossStateTrackStageIndex = -1;
        ClearPendingExplosions();
        _movementDebugSamplesRemaining = MovementDebugSampleLogLimit;
        _lastGameMovementInputByte = 0;
        _lastGameMovementTick = 0;
        _hasLastGameMovementInputByte = false;
        StopKnifeAutoRearmLoop();
        StopGameMatchTimerLoop();
        StopHealingBeaconLoops();
        _professionSkillCasts.Clear();
        _pendingProfessionDevices.Clear();

        if (!UseLegacyHotbarBootstrapSequence)
        {
            await SendPacket9GameClientEnterNotifyAsync(room);
        }

        await SendPacket100GameEnterResultAsync(resultCode: 0,
            subCode: room.GameType == LobbyLevelCatalog.ParkGameType ? (byte)5 : (byte)0);
        await SendPacket102GameAuthenticationAsync(room);
        await SendPacket103GameCharacterCreateListAsync(room);

        if (IsBossGameRoom(room))
        {
            // 官方 boss 图（远征模式.txt 18:54:12）：
            //   103(1998B 玩家与装备) → 112(180B) → 105
            //   →（客户端自己发 103 请求）→ 104 ×3 → 212 → 106 → 151 → 198/199 …
            // packet112 在 packet105 之前；packet104 ×3 与 packet212 只能跟在
            // **客户端自己的 packet103 请求**后面（见 TrySendBossGameInitSpawnPacketsAsync）。
            // 本机客户端（1.4.0.65795）在「还在加载 / 还没进局内」时收到 104 不会建 boss 模型，
            // 而 0.5 秒的兜底定时器常常抢在客户端请求（约 1 秒）之前 —— 抢跑的那一局
            // 表现就是「地图能进、boss 不出现」。官方 1.4.0.65828 客户端两种时序都能建。
            await SendBossGameInitPlayerStatePreludeAsync(room, source);
        }

        await SendPacket105GameLoadingReadyAsync();
        if (room.GameType == LobbyLevelCatalog.ParkGameType)
        {
            using var parkLoading = new PacketWriter();
            parkLoading.WriteShort(197);
            parkLoading.WriteByte(_localGameUid);
            parkLoading.WriteByte(0);
            await SendPacketAsync(parkLoading);
        }
        if (UseLegacyHotbarBootstrapSequence)
        {
            if (TryBeginGameInitSpawnHandshake())
            {
                await SendGameInitSpawnPacketsAsync(room, "legacy-hotbar-bootstrap", preferKnownPosition: false);
            }
        }
        else
        {
            ScheduleGameInitSpawnHandshakeFallback(room, source);
        }

        Log.Information(
            "Channel game enter bootstrap sent to {Remote}: source={Source} roomId={RoomId} localUid={LocalUid} legacyHotbarBootstrap={LegacyHotbarBootstrap}",
            _remoteLabel,
            source,
            room.RoomId,
            _localGameUid,
            UseLegacyHotbarBootstrapSequence);
    }

    private void ScheduleDeferredGameEnterSequence(
        PracticeRoomManager.PracticeRoomSession room,
        string source,
        int initialDelayMilliseconds)
    {
        var roomId = room.RoomId;
        var generation = _gameInitSpawnHandshakeGeneration;
        _ = BeginDeferredGameEnterSequenceAsync(room, roomId, generation, source, initialDelayMilliseconds);
    }

    private async Task BeginDeferredGameEnterSequenceAsync(
        PracticeRoomManager.PracticeRoomSession room,
        int roomId,
        int generation,
        string source,
        int initialDelayMilliseconds)
    {
        try
        {
            if (initialDelayMilliseconds > 0)
            {
                await Task.Delay(initialDelayMilliseconds);
            }

            if (_state != ChannelState.InRoom ||
                _currentRoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration)
            {
                return;
            }

            var quietWaitMs = await WaitForGameClientRpcQuietAsync(roomId, generation);
            if (_state != ChannelState.InRoom ||
                _currentRoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration)
            {
                return;
            }

            Log.Information(
                "Channel deferred game enter bootstrap -> {Remote}: source={Source} roomId={RoomId} delayMs={DelayMs} rpcQuietWaitMs={QuietWaitMs}",
                _remoteLabel,
                source,
                roomId,
                initialDelayMilliseconds,
                quietWaitMs);

            await BeginGameEnterSequenceAsync(room, source);
        }
        catch (Exception ex)
        {
            Log.Warning(
                ex,
                "Channel deferred game enter bootstrap failed -> {Remote}: source={Source} roomId={RoomId}",
                _remoteLabel,
                source,
                roomId);
        }
    }

    private async Task<int> WaitForGameClientRpcQuietAsync(int roomId, int generation)
    {
        var started = DateTimeOffset.UtcNow;
        var waitedMs = 0;
        while ((_state == ChannelState.InRoom || _state == ChannelState.InGame) &&
               _currentRoomId == roomId &&
               generation == _gameInitSpawnHandshakeGeneration &&
               _practiceRoomManager.TryGetGameClientRpcActivity(_currentCharacterId, out var activity))
        {
            var now = DateTimeOffset.UtcNow;
            var idleMs = (int)Math.Max(0, (now - activity.LastSeenAt).TotalMilliseconds);
            if (idleMs >= DeferredGameEnterRpcQuietMilliseconds ||
                (now - started).TotalMilliseconds >= DeferredGameEnterMaxDelayMilliseconds)
            {
                break;
            }

            var delayMs = Math.Clamp(DeferredGameEnterRpcQuietMilliseconds - idleMs, 100, 250);
            await Task.Delay(delayMs);
            waitedMs = (int)Math.Max(waitedMs, (DateTimeOffset.UtcNow - started).TotalMilliseconds);
        }

        return waitedMs;
    }

    public async Task SendRoomSnapshotAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        if (_currentRoomId != room.RoomId)
        {
            return;
        }

        await SendPacket19RoomInfoSyncAsync(room);
        await SendPacket18RoomClientListSyncAsync(room);
    }

    public async Task SendRemoteGameStartAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        if (_currentRoomId != room.RoomId || _state != ChannelState.InRoom)
        {
            return;
        }

        await SendPacket2RoomInfoChangedAsync(room);
        await SendPacket18RoomClientListSyncAsync(room);
        await SendPacket8GameStartNotifyAsync();
        ScheduleDeferredGameEnterSequence(
            room,
            "remote-start",
            DeferredGameEnterStartDelayMilliseconds);

        Log.Information(
            "Channel remote game start -> {Remote}: roomId={RoomId}; deferredEnterDelayMs={DelayMs}",
            _remoteLabel,
            room.RoomId,
            DeferredGameEnterStartDelayMilliseconds);
    }

    private async Task HandlePacket103GameCharacterRequestAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet103 <- {Remote}: character request trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        if (_currentGameRoom is null)
        {
            Log.Warning("Channel packet103 character request from {Remote} ignored: no active game room", _remoteLabel);
            return;
        }

        if (!TryBeginGameInitSpawnHandshake())
        {
            Log.Verbose("Channel packet103 character request from {Remote} ignored: game init/spawn handshake already sent", _remoteLabel);
            return;
        }

        Log.Information("Channel packet103 <- {Remote}: client requested game init/spawn handshake", _remoteLabel);

        await SendGameInitSpawnPacketsAsync(_currentGameRoom, "packet103", preferKnownPosition: false);

        // 冒险远征的本地出生被 151 的 10 秒倒计时推后了（见 RunBossLocalSpawnAsync），
        // 在那之前不能播「玩家进入」通知，也不能提前清掉加载遮罩。
        if (IsBossGameRoom(_currentGameRoom))
        {
            return;
        }

        await SendLocalPlayerEnteredOnceAsync();
        _playerEnteringClearRetriesRemaining = PlayerEnteringClearRetryCount;
        await SendPendingPlayerEnteringClearAsync("packet111");
    }

    private bool TryBeginGameInitSpawnHandshake()
    {
        if (Interlocked.Exchange(ref _gameInitSpawnHandshakeStarted, 1) != 0)
        {
            return false;
        }
        return true;
    }

    private async Task<bool> TryHandleSetCommandAsync(short packetId, string command)
    {
        if (_currentGameRoom is null)
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=no-active-room",
                _remoteLabel,
                packetId,
                command);
            return true;
        }

        var args = command.Length <= SetCommandName.Length
            ? string.Empty
            : command[SetCommandName.Length..].Trim();
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-set-syntax",
                _remoteLabel,
                packetId,
                command);
            return true;
        }

        var key = parts[0].Trim();
        var valueText = parts[1].Trim();
        if (key.Equals("health", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var health))
            {
                Log.Warning(
                    "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-health",
                    _remoteLabel,
                    packetId,
                    command);
                return true;
            }

            await SetLocalHealthAsync(Math.Clamp(health, 1, 100000), packetId);
            return true;
        }

        if (key.Equals("bullet", StringComparison.OrdinalIgnoreCase))
        {
            if (!int.TryParse(valueText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bulletCount))
            {
                Log.Warning(
                    "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-bullet",
                    _remoteLabel,
                    packetId,
                    command);
                return true;
            }

            await SetLocalWeaponBulletCountAsync(Math.Clamp(bulletCount, 0, 100000), packetId);
            return true;
        }

        if (key.Equals("rof", StringComparison.OrdinalIgnoreCase) || 
    key.Equals("firetime", StringComparison.OrdinalIgnoreCase) ||
    key.Equals("firespeed", StringComparison.OrdinalIgnoreCase))
{
    if (!float.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var fireTime))
    {
        Log.Warning(
            "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-rof",
            _remoteLabel,
            packetId,
            command);
        return true;
    }

    // 射速值越小越快，限制在合理范围
    fireTime = Math.Clamp(fireTime, 0.01f, 10f);
    await SetLocalWeaponFireTimeAsync(fireTime, packetId);
    return true;
}

        if (!float.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            Log.Warning(
                "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=invalid-float",
                _remoteLabel,
                packetId,
                command);
            return true;
        }

        value = Math.Clamp(value, 0.1f, 1000f);
        if (key.Equals("speed", StringComparison.OrdinalIgnoreCase))
        {
            _setWalkSpeedOverride = value;
            await RefreshLocalCharacterCreateWithPositionSaveAsync("set-speed");
            Log.Information(
                "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} speed={Speed}",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                FormatProtocolFloat(value));
            return true;
        }



        if (key.Equals("jump", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("airspeed", StringComparison.OrdinalIgnoreCase))
        {
            _setJumpAirSpeedOverride = value;
            await RefreshLocalCharacterCreateWithPositionSaveAsync("set-airspeed");
            Log.Information(
                "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} airspeed={AirSpeed}",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                FormatProtocolFloat(value));
            return true;
        }

        if (key.Equals("jump2", StringComparison.OrdinalIgnoreCase))
        {
            _setJump2EndHeightOverride = value;
            await RefreshLocalCharacterCreateWithPositionSaveAsync("set-jump2");
            Log.Information(
                "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} jump2EndHeight={Jump2EndHeight}",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                FormatProtocolFloat(value));
            return true;
        }

        Log.Warning(
            "In-game command ignored from {Remote}: packetId={PacketId} command={Command} reason=unknown-set-key key={Key}",
            _remoteLabel,
            packetId,
            command,
            key);
        return true;
    }

    private async Task SetLocalWeaponFireTimeAsync(float fireTime, short packetId)
    {
        var slotOneBased = ResolveCurrentReloadReadySlot();
        var item = ResolveLocalLoadoutItem(slotOneBased);
        if (item is null)
        {
            Log.Warning(
                "In-game command {Command} failed from {Remote}: packetId={PacketId} localUid={LocalUid} slot={Slot} fireTime={FireTime} reason=current-weapon-not-found",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                slotOneBased,
                fireTime);
            return;
        }

        // 保存射速覆盖值
        _setWeaponFireTimeOverridesByItemId[item.ItemId] = fireTime;

        // 使用带位置保存的刷新来应用新属性
        await RefreshLocalCharacterCreateWithPositionSaveAsync($"set-rof-{fireTime}");

        // 额外发送 weapon stats 更新包（如果客户端支持）
        await SendPacket143GameLoadoutItemPropertyRefreshAsync(
            item,
            "fire_time",  // 射速属性名
            (int)(fireTime * 1000), // 转换为毫秒或保持合适格式
            "set-rof");

        // 刷新 HUD 显示
        await SendPacket143GameLoadoutItemPropertyRefreshAsync(
            item,
            GameLoadoutHudRefreshPropertyName,
            ResolveAmmoOneClipForClient(item),
            "set-rof-refresh");

        Log.Information(
            "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} slot={Slot} itemId={ItemId} resource={Resource} fireTime={FireTime} (lower = faster fire rate)",
            SetCommandName,
            _remoteLabel,
            packetId,
            _localGameUid,
            slotOneBased,
            item.ItemId,
            item.Resource,
            fireTime);
    }
    private async Task SetLocalWeaponBulletCountAsync(int bulletCount, short packetId)
    {
        var slotOneBased = ResolveCurrentReloadReadySlot();
        var item = ResolveLocalLoadoutItem(slotOneBased);
        if (item is null)
        {
            Log.Warning(
                "In-game command {Command} failed from {Remote}: packetId={PacketId} localUid={LocalUid} slot={Slot} bullet={BulletCount} reason=current-weapon-not-found",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                slotOneBased,
                bulletCount);
            return;
        }

        var ammoOneClip = bulletCount;
        _setBulletAmmoOneClipOverridesByItemId[item.ItemId] = ammoOneClip;

        // 使用带位置保存的刷新，而不是直接刷新
        await RefreshLocalCharacterCreateWithPositionSaveAsync("set-bullet");

        // 刷新完成后，再发送额外的 reload 确认包
        await SendPacket175GameReloadReadyAsync(slotOneBased, "set-bullet");
        await SendPacket143GameLoadoutItemPropertyRefreshAsync(
            item,
            GameLoadoutHudRefreshPropertyName,
            bulletCount,
            "set-bullet-after");

        Log.Information(
            "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} slot={Slot} itemId={ItemId} resource={Resource} bullet={BulletCount} ammoOneClip={AmmoOneClip}; character refreshed with position preserved",
            SetCommandName,
            _remoteLabel,
            packetId,
            _localGameUid,
            slotOneBased,
            item.ItemId,
            item.Resource,
            bulletCount,
            ammoOneClip);
    }

    /// <summary>
    /// The in-game /set health command publishes the actor's vitals through packet 158.
    /// </summary>
    private async Task SetLocalHealthAsync(int health, short packetId)
    {
        if (_currentGameRoom is null)
        {
            return;
        }

        _setCurrentHealthOverride = health;
        if (!_practiceRoomManager.TrySetGamePlayerHealth(
                _currentGameRoom.RoomId,
                _localGameUid,
                health,
                out var vitals,
                allowMaxHealthOverride: true))
        {
            Log.Warning(
                "In-game command {Command} failed from {Remote}: packetId={PacketId} localUid={LocalUid} health={Health} reason=player-not-found",
                SetCommandName,
                _remoteLabel,
                packetId,
                _localGameUid,
                health);
            return;
        }

        var broadcastCount = await _practiceRoomManager.BroadcastGameActorVitalsAsync(_currentGameRoom.RoomId, _localGameUid, vitals);
        Log.Information(
            "In-game command {Command} handled from {Remote}: packetId={PacketId} localUid={LocalUid} health={Health} broadcastCount={BroadcastCount}",
            SetCommandName,
            _remoteLabel,
            packetId,
            _localGameUid,
            health,
            broadcastCount);
    }

    private async Task RefreshLocalCharacterCreateAsync(string trigger)
    {
        if (_currentGameRoom is null)
        {
            return;
        }

        var player = ResolveGamePlayersForPacket(_currentGameRoom)
            .FirstOrDefault(player => player.Uid == _localGameUid);
        if (player is null)
        {
            return;
        }

        await SendPacket103GameCharacterCreateAsync(player);
        Log.Information(
            "Channel packet{PacketId} refresh -> {Remote}: trigger={Trigger} uid={Uid}",
            GameCharacterInfoPacketId,
            _remoteLabel,
            trigger,
            _localGameUid);
    }

    private async Task RefreshLocalCharacterCreateWithPositionSaveAsync(string trigger)
    {
        if (_currentGameRoom is null) return;

        // 保存当前位置
        var hasPosition = TryGetLocalGamePosition(out var savedPosition);

        // 刷新角色
        await RefreshLocalCharacterCreateAsync(trigger);

        // 恢复位置
        if (hasPosition)
        {
            await Task.Delay(50); // 等待客户端处理

            // 发送位置纠正包
            await SendPacket111GameTeleportAsync(
                RawToWorldCoordinate(savedPosition.XRaw),
                RawToWorldCoordinate(savedPosition.YRaw),
                RawToWorldCoordinate(savedPosition.ZRaw),
                0f,
                $"{trigger}-position-restore");

            Log.Information(
                "Position restored after character refresh: trigger={Trigger} position=({X},{Y},{Z})",
                trigger,
                RawToWorldCoordinate(savedPosition.XRaw),
                RawToWorldCoordinate(savedPosition.YRaw),
                RawToWorldCoordinate(savedPosition.ZRaw));
        }
    }

    private void ScheduleGameInitSpawnHandshakeFallback(
        PracticeRoomManager.PracticeRoomSession room,
        string source)
    {
        var roomId = room.RoomId;
        var generation = _gameInitSpawnHandshakeGeneration;
        // boss 图的局内初始化必须由客户端自己的 packet103 请求触发（见 BeginGameEnterSequenceAsync 里的说明）：
        // 0.5 秒的兜底会和客户端请求（约 1 秒）抢跑，抢跑时 packet104 落在「还在加载」的窗口里，
        // boss 模型就不建。所以 boss 图的兜底推迟到 BossGameInitFallbackDelayMilliseconds，
        // 正常情况下客户端请求先到，兜底随后因为握手已开始而直接返回。
        var delayMilliseconds = IsBossGameRoom(room)
            ? BossGameInitFallbackDelayMilliseconds
            : GameInitSpawnFallbackDelayMilliseconds;
        _ = SendGameInitSpawnHandshakeFallbackAsync(roomId, generation, source, delayMilliseconds);
    }

    private async Task SendGameInitSpawnHandshakeFallbackAsync(
        int roomId,
        int generation,
        string source,
        int delayMilliseconds)
    {
        try
        {
            await Task.Delay(delayMilliseconds);
            if (_state != ChannelState.InGame ||
                _currentGameRoom is not { } room ||
                room.RoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration ||
                !TryBeginGameInitSpawnHandshake())
            {
                return;
            }

            Log.Information(
                "Channel game init/spawn fallback waiting for RPC quiet -> {Remote}: source={Source} roomId={RoomId} delayMs={DelayMs}",
                _remoteLabel,
                source,
                roomId,
                delayMilliseconds);

            var quietWaitMs = await WaitForGameClientRpcQuietAsync(roomId, generation);
            if (_state != ChannelState.InGame ||
                _currentGameRoom is not { } activeRoom ||
                activeRoom.RoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration)
            {
                return;
            }

            Log.Information(
                "Channel game init/spawn fallback -> {Remote}: source={Source} roomId={RoomId} delayMs={DelayMs} rpcQuietWaitMs={QuietWaitMs}",
                _remoteLabel,
                source,
                roomId,
                delayMilliseconds,
                quietWaitMs);

            await SendGameInitSpawnPacketsAsync(room, "game-enter-fallback", preferKnownPosition: false);
            _playerEnteringClearRetriesRemaining = PlayerEnteringClearRetryCount;
            await SendPendingPlayerEnteringClearAsync("game-enter-fallback");
        }
        catch (Exception ex)
        {
            Log.Warning(
                ex,
                "Channel game init/spawn fallback failed -> {Remote}: source={Source} roomId={RoomId}",
                _remoteLabel,
                source,
                roomId);
        }
    }

    private async Task SendGameInitSpawnPacketsAsync(
        PracticeRoomManager.PracticeRoomSession room,
        string trigger,
        bool preferKnownPosition)
    {
        // 「冒险远征」(kBoss) 的房间在初始化时要把 boss 的三个阶段实体下发给客户端：
        // 官方抓包里这三条 packet104 就夹在 packet105 与 packet106 之间。
        if (await TrySendBossGameInitSpawnPacketsAsync(room, trigger))
        {
            return;
        }

        // 先发送初始化包
        await SendPacket106GameInitAsync(room);
        // The retail server follows packet 106 with the in-game battle state frames (packet 146
        // and packet 165) and the packet 231 match timer before the local spawn (packet 111).
        await SendPacket146GameBattleStateAsync(trigger);
        await SendPacket231GameTimerAsync(trigger);
        await SendCurrentGameTeamScoreAsync(trigger);
        StartGameMatchTimerLoop();

        if (room.GameType == LobbyLevelCatalog.ParkGameType)
            await SendPacket151PlayerEnteringCompleteAsync(trigger, 0);

        // 添加短暂延迟
        await Task.Delay(50);

        // 再发送生成位置包
        if (preferKnownPosition && TryGetLocalGamePosition(out var position))
        {
            await SendPacket111GameTeleportAsync(
                RawToWorldCoordinate(position.XRaw),
                RawToWorldCoordinate(position.YRaw),
                RawToWorldCoordinate(position.ZRaw),
                0f,
                trigger);
        }
        else
        {
            await SendPacket111GameSpawnAsync(room, trigger);
        }

        // The local 111 already sends its own vitals. Seed the actors loaded through the roster as well.
        foreach (var player in _practiceRoomManager.ListGamePlayers(room.RoomId).Where(player => player.Uid != _localGameUid))
        {
            if (_practiceRoomManager.TryGetGameActorVitals(room.RoomId, player.Uid, out var vitals))
                await SendGameActorVitalsAsync(player.Uid, vitals);
        }
    }

    /// <summary>
    /// 「冒险远征」开局的 boss 资料前奏：packet104 ×3（BOSS 一阶 / 二阶 / 三阶）→ packet212（切到一阶）。
    /// 官方把这两步都放在 packet105 之后、客户端自己发 packet103 请求之前，
    /// 客户端只在场景加载阶段据此建 boss 模型。
    /// 字节与阶段表来自 Resources/boss_stages.json（见 docs/ingame-boss-expedition.md）。
    /// 客户端 packet103 请求这条路径与 8 秒兜底路径各可能触发一次，所以这里放到两次。
    /// 出生前那次见 <see cref="SendBossSpawnPreludeAsync"/>。
    /// </summary>
    private async Task SendBossStagePreludeAsync(string trigger)
    {
        if (Interlocked.Increment(ref _bossStageEntitiesSent) > 2)
        {
            return;
        }

        await SendBossStagePreludePayloadsAsync(trigger);
    }

    /// <summary>
    /// 本地出生（packet111）之前再补一次的 boss 实体定义（packet104 ×3 + packet212）。
    /// 本机客户端（1.4.0.65795）只有在「场景刚切进来」的窗口里才会用 104 建 boss 实体：
    /// 第二局从房间直接进图时，跟 packet105 一起下发的那次会被丢掉，表现就是
    /// 「第一局有 boss、第二局 boss 直接没了」。这里在客户端 packet157「地图加载完成」
    /// 之后、出生帧之前再补一次，一局保证发一次。
    /// </summary>
    private async Task SendBossSpawnPreludeAsync(string trigger)
    {
        if (Interlocked.Exchange(ref _bossSpawnPreludeSent, 1) != 0)
        {
            return;
        }

        await SendBossStagePreludePayloadsAsync(trigger);
    }

    private async Task SendBossStagePreludePayloadsAsync(string trigger)
    {
        if (!BossStageCatalog.HasStages)
        {
            Log.Warning(
                "Channel boss stage prelude skipped -> {Remote}: boss_stages.json unavailable trigger={Trigger}",
                _remoteLabel,
                trigger);
        }

        foreach (var stage in BossStageCatalog.Stages)
        {
            await SendPayloadAsync(stage.Payload, encrypt: true);

            Log.Information(
                "Channel packet{PacketId} -> {Remote}: boss stage={Stage} display={Display} health={Health} payloadBytes={PayloadBytes} trigger={Trigger}",
                BossStageCatalog.PacketId,
                _remoteLabel,
                stage.Stage,
                stage.Display,
                stage.Health,
                stage.Payload.Length,
                trigger);
        }

        await SendBossGameInitPreludePacket212Async(trigger);
    }

    private static bool IsBossGameRoom(PracticeRoomManager.PracticeRoomSession room)
    {
        return room.GameType == LobbyLevelCatalog.BossGameType;
    }

    /// <summary>
    /// 冒险远征的局内初始化（官方抓包 18:54:12–18:54:25）。
    /// 客户端发 packet103 请求后才走这里：packet106（30 字节最小包）
    /// → packet151（float = 倒计时 10 秒）→ 每 200ms 的 packet198/199 状态流
    /// → 倒计时结束后才出生（RunBossLocalSpawnAsync）。
    /// 104 ×3 与 packet212 不在这里：它们必须赶在 packet105 之后、客户端请求之前下发，
    /// 见 SendBossStagePreludeAsync。
    /// 返回 true 表示整条链路已被这里接管，调用方不要再走练习房的初始化流程。
    /// </summary>
    private async Task<bool> TrySendBossGameInitSpawnPacketsAsync(
        PracticeRoomManager.PracticeRoomSession room,
        string trigger)
    {
        if (!IsBossGameRoom(room))
        {
            return false;
        }

        // 104 ×3 与 212 正常已经在 105 之后的前奏里发过
        // （BeginGameEnterSequenceAsync）；这里再调一次是兜底，方法幂等（发过就直接返回）。
        await SendBossStagePreludeAsync(trigger);

        if (!BossCombatCatalog.HasData)
        {
            Log.Warning(
                "Channel boss game init from {Remote} fell back to the practice-room flow: boss_combat.json unavailable",
                _remoteLabel);
            return false;
        }

        if (_bossPlayerSpawned)
        {
            // 已经出过生：把这条链路当成「静默刷新」，
            // 只重发出生/位置帧，不能再来一次倒计时。
            await SendPacket111GameSpawnAsync(room, trigger + "-boss-refresh");
            return true;
        }

        await SendBossGameInitPacket106Async(trigger);
        await SendPacket151Async(
            BossCombatCatalog.LoadingCountdownSeconds,
            trigger + "-boss-countdown",
            _playerEnteringClearRetriesRemaining);

        StartBossStateLoop();
        ScheduleBossLocalSpawn(room, trigger);
        return true;
    }

    /// <summary>
    /// packet112（180 字节）：玩家局内状态帧。官方在 105 之前发一条（对局中每秒约 3.5 条），
    /// 客户端用它建立局内玩家条目（uid 字节改写成本地 uid）。
    /// </summary>
    private async Task SendBossGameInitPlayerStatePreludeAsync(
        PracticeRoomManager.PracticeRoomSession room,
        string trigger)
    {
        var payload = BossCombatCatalog.GameInitPlayerStatePacket(_localGameUid);
        if (payload.Length == 0)
        {
            return;
        }

        var copies = Math.Max(1, BossCombatCatalog.PlayerStateRepeatCount);
        for (var copy = 0; copy < copies; copy++)
        {
            await SendPayloadAsync(payload, encrypt: true);
        }

        Log.Information(
            "Channel packet112 -> {Remote}: boss player-state prelude copies={Copies} bytes={Bytes} uid={Uid} trigger={Trigger}",
            _remoteLabel,
            copies,
            payload.Length,
            _localGameUid,
            trigger);
    }

    /// <summary>packet212：官方 boss 初始化里的战斗前奏帧（16 字节）。</summary>
    private async Task SendBossGameInitPreludePacket212Async(string trigger)
    {
        var payload = BossCombatCatalog.PreludePacket;
        if (payload.Length == 0)
        {
            return;
        }

        await SendPayloadAsync(payload, encrypt: true);

        Log.Information(
            "Channel packet212 -> {Remote}: boss battle prelude bytes={Bytes} trigger={Trigger}",
            _remoteLabel,
            payload.Length,
            trigger);
    }

    /// <summary>
    /// packet106：官方 boss 图上是 30 字节的空玩家列表最小包（练习房的那套玩家/装备块在 boss 图里会让
    /// 客户端解析出错），uid 字节改写成本地 uid。
    /// </summary>
    private async Task SendBossGameInitPacket106Async(string trigger)
    {
        var room = _currentGameRoom;
        var payload = BossCombatCatalog.GameInitPacket106(_localGameUid);
        if (room is null)
        {
            return;
        }

        if (payload.Length == 0)
        {
            await SendPacket106GameInitAsync(room);
            return;
        }

        _knownGamePlayerUids.Clear();
        _knownGamePlayerUids.Add(_localGameUid);

        Log.Information(
            "Channel packet106 -> {Remote}: boss minimal init gameType={GameType} localUid={LocalUid} bytes={Bytes} trigger={Trigger} hex={Hex}",
            _remoteLabel,
            room.GameType,
            _localGameUid,
            payload.Length,
            trigger,
            Convert.ToHexString(payload));

        await SendPayloadAsync(payload, encrypt: true);
    }

    /// <summary>启动 boss 状态流（packet198 + packet199，每 200ms 一组）。</summary>
    private void StartBossStateLoop()
    {
        if (_bossStateLoopCts is not null)
        {
            return;
        }

        _bossStateStageIndex = 0;
        _bossStageSecondsRemaining = ResolveBossStageTimeLimit(0);
        var cts = new CancellationTokenSource();
        _bossStateLoopCts = cts;
        _ = RunBossStateLoopAsync(cts.Token);

        Log.Information(
            "Channel boss state loop started -> {Remote}: intervalMs={Interval} stage={Stage} stageSeconds={StageSeconds} stageHealth={StageHealth}",
            _remoteLabel,
            BossCombatCatalog.StateIntervalMilliseconds,
            _bossStateStageIndex + 1,
            _bossStageSecondsRemaining,
            ResolveBossStageHealth(_bossStateStageIndex));
    }

    private void StopBossStateLoop()
    {
        var cts = _bossStateLoopCts;
        if (cts is null)
        {
            return;
        }

        _bossStateLoopCts = null;
        cts.Cancel();
    }

    private async Task RunBossStateLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            var intervalMilliseconds = Math.Max(50, BossCombatCatalog.StateIntervalMilliseconds);
            var interval = TimeSpan.FromMilliseconds(intervalMilliseconds);
            var elapsedSeconds = intervalMilliseconds / 1000d;
            var frameCount = 0;
            while (!cancellationToken.IsCancellationRequested &&
                   _state == ChannelState.InGame &&
                   _currentGameRoom is not null)
            {
                frameCount++;
                await SendBossStateFramesAsync(elapsedSeconds, frameCount);
                await Task.Delay(interval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Channel boss state loop stopped -> {Remote}", _remoteLabel);
        }
    }

    /// <summary>
    /// 每隔 200ms 一条 packet198（阶段、朝向、当前血量）+ 一条 packet199（本阶段剩余时间，
    /// 官方一阶段 300 秒 / 二阶段 420 秒 / 三阶段 600 秒）。
    /// 目前是「基础 boss」：停在第一阶段并按阶段满血发布，后续接伤害时把 health 换成实际血量即可。
    /// </summary>
    private async Task SendBossStateFramesAsync(double elapsedSeconds, int frameCount)
    {
        _bossStageSecondsRemaining = Math.Max(0d, _bossStageSecondsRemaining - elapsedSeconds);

        var health = (float)ResolveBossStageHealth(_bossStateStageIndex);
        var state = BossCombatCatalog.BossStatePacket(
            _bossStateStageIndex,
            health,
            ResolveBossStateTrackElapsedMilliseconds());
        if (state.Length > 0)
        {
            await SendPayloadAsync(state, encrypt: true);
        }

        var timer = BossCombatCatalog.BossStageTimerPacket(_bossStageSecondsRemaining);
        if (timer.Length > 0)
        {
            await SendPayloadAsync(timer, encrypt: true);
        }

        if (frameCount == 1)
        {
            Log.Information(
                "Channel packet198 -> {Remote}: boss state stage={Stage} health={Health} remainingSeconds={Remaining} stateBytes={StateBytes} timerBytes={TimerBytes}",
                _remoteLabel,
                _bossStateStageIndex + 1,
                health,
                FormatProtocolFloat((float)_bossStageSecondsRemaining),
                state.Length,
                timer.Length);
        }
        else if (frameCount % BossStateVerboseLogIntervalFrames == 0)
        {
            Log.Verbose(
                "Channel packet198 -> {Remote}: boss state stage={Stage} health={Health} remainingSeconds={Remaining}",
                _remoteLabel,
                _bossStateStageIndex + 1,
                health,
                FormatProtocolFloat((float)_bossStageSecondsRemaining));
        }
    }

    /// <summary>
    /// boss 动作轨道已走过的毫秒数；还没本地出生（倒计时阶段）时返回 null，
    /// 这时只发拓包里「定住不动」的 198 模板（和官方倒计时阶段一致）。
    /// </summary>
    private double? ResolveBossStateTrackElapsedMilliseconds()
    {
        if (!_bossPlayerSpawned || _bossStateTrackStartedAtUtc == default)
        {
            return null;
        }

        if (_bossStateTrackStageIndex != _bossStateStageIndex)
        {
            _bossStateTrackStageIndex = _bossStateStageIndex;
            _bossStateTrackStartedAtUtc = DateTimeOffset.UtcNow;
        }

        return Math.Max(0d, (DateTimeOffset.UtcNow - _bossStateTrackStartedAtUtc).TotalMilliseconds);
    }

    private static int ResolveBossStageHealth(int stageIndex)
    {
        var stages = BossCombatCatalog.Stages;
        if (stageIndex < 0 || stageIndex >= stages.Count)
        {
            return 0;
        }

        return stages[stageIndex].Health;
    }

    private static double ResolveBossStageTimeLimit(int stageIndex)
    {
        var stages = BossCombatCatalog.Stages;
        if (stageIndex < 0 || stageIndex >= stages.Count)
        {
            return 0d;
        }

        return stages[stageIndex].TimeLimitSeconds;
    }

    /// <summary>
    /// 倒计时结束后才让本地玩家出生（官方是 10 秒）：packet151(0.0) 清进入遮罩、
    /// 战斗状态帧、出生包。这是 boss 图能进局内的关键——场景没加载完就出生会掉线。
    /// </summary>
    private void ScheduleBossLocalSpawn(
        PracticeRoomManager.PracticeRoomSession room,
        string trigger)
    {
        var roomId = room.RoomId;
        var generation = _gameInitSpawnHandshakeGeneration;
        var delayMilliseconds = (int)Math.Round(Math.Max(0d, BossCombatCatalog.BossSpawnDelaySeconds) * 1000d);
        _ = RunBossLocalSpawnAsync(room, roomId, generation, delayMilliseconds, trigger);
    }

    private async Task RunBossLocalSpawnAsync(
        PracticeRoomManager.PracticeRoomSession room,
        int roomId,
        int generation,
        int delayMilliseconds,
        string trigger)
    {
        try
        {
            if (delayMilliseconds > 0)
            {
                await Task.Delay(delayMilliseconds);
            }

            if (_state != ChannelState.InGame ||
                _currentGameRoom is not { } currentRoom ||
                currentRoom.RoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration)
            {
                return;
            }

            // 客户端还没报「地图加载完成」（packet157）时再等一会儿，
            // 避免在场景没加载完时把出生帧推过去。
            var loadingWaitMilliseconds = 0;
            while (!_bossClientLoadingComplete &&
                   loadingWaitMilliseconds < BossSpawnLoadingWaitCapMilliseconds &&
                   _state == ChannelState.InGame &&
                   _currentGameRoom is { } waitingRoom &&
                   waitingRoom.RoomId == roomId &&
                   generation == _gameInitSpawnHandshakeGeneration)
            {
                await Task.Delay(BossSpawnLoadingPollMilliseconds);
                loadingWaitMilliseconds += BossSpawnLoadingPollMilliseconds;
            }

            if (_state != ChannelState.InGame ||
                _currentGameRoom is not { } spawnRoom ||
                spawnRoom.RoomId != roomId ||
                generation != _gameInitSpawnHandshakeGeneration)
            {
                return;
            }

            // 出生前再补一次 boss 实体（packet104 ×3 + packet212）：场景重载后
            // 客户端会丢掉 boss，这时它已经在局内，补发能把 boss 建回来。
            await SendBossSpawnPreludeAsync(trigger + "-boss-spawn");

            _bossStateTrackStageIndex = _bossStateStageIndex;
            _bossStateTrackStartedAtUtc = DateTimeOffset.UtcNow;
            _bossPlayerSpawned = true;
            await SendPacket151Async(0f, trigger + "-boss-spawn", _playerEnteringClearRetriesRemaining);
            await SendPacket146GameBattleStateAsync(trigger);
            await SendPacket231GameTimerAsync(trigger);
            await SendCurrentGameTeamScoreAsync(trigger);
            StartGameMatchTimerLoop();
            await SendPacket111GameSpawnAsync(room, trigger + "-boss-spawn");
            await SendLocalPlayerEnteredOnceAsync();
            _playerEnteringClearRetriesRemaining = PlayerEnteringClearRetryCount;
            await SendPendingPlayerEnteringClearAsync(trigger);
            await SendPendingSilentLoadoutHudRefreshAsync(trigger);

            Log.Information(
                "Channel boss local spawn -> {Remote}: delayMs={DelayMs} loadingWaitMs={LoadingWaitMs} localUid={LocalUid} trigger={Trigger}",
                _remoteLabel,
                delayMilliseconds,
                loadingWaitMilliseconds,
                _localGameUid,
                trigger);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Channel boss local spawn failed -> {Remote}", _remoteLabel);
        }
    }

    private async Task SendActiveClientGameInitRefreshOnceAsync(string trigger)
    {
        // boss 图倒计时期间不能重发初始化（会提前出生）；也不消耗那个「只发一次」
        // 的标志，等出生后再走正常流程。
        if (_currentGameRoom is not null && IsBossGameRoom(_currentGameRoom) && !_bossPlayerSpawned)
        {
            Log.Information(
                "Channel active-client init refresh deferred -> {Remote}: trigger={Trigger} reason=boss-countdown",
                _remoteLabel,
                trigger);
            return;
        }

        if (_currentGameRoom is null ||
            Interlocked.Exchange(ref _activeClientGameInitRefreshSent, 1) != 0)
        {
            return;
        }

        Log.Information(
            "Channel active-client init refresh -> {Remote}: trigger={Trigger} roomId={RoomId}",
            _remoteLabel,
            trigger,
            _currentGameRoom.RoomId);

        await SendGameInitSpawnPacketsAsync(_currentGameRoom, trigger, preferKnownPosition: true);
        await SendLocalPlayerEnteredOnceAsync();
        _playerEnteringClearRetriesRemaining = PlayerEnteringClearRetryCount;
        await SendPendingPlayerEnteringClearAsync(trigger);
        await SendPendingSilentLoadoutHudRefreshAsync(trigger);
    }

    private async Task HandlePacket104GamePingAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet104 <- {Remote}: ping trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        await SendPacket109GamePingBackAsync();
    }

    private async Task HandlePacket120GameClientNotifyAsync(PacketReader reader)
    {
        if (!reader.TryReadByte(out var notifyValue))
        {
            Log.Warning("Channel packet120 <- {Remote}: ignored, missing notify value", _remoteLabel);
            return;
        }

        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet120 <- {Remote}: value={Value} trailing={Remaining}",
                _remoteLabel,
                notifyValue,
                reader.Remaining);
            return;
        }

        if (_currentGameRoom is not null && notifyValue < ClientWeaponSlotNotifyMax)
        {
            TryApplyLocalWeaponSlot(notifyValue, ClientWeaponSlotNotifyMax);
            await SyncLocalWeaponSelectionAsync(notifyValue, "packet120-weapon-slot");
            var broadcastCount = await _practiceRoomManager.BroadcastGameWeaponSlotAsync(
                _currentGameRoom.RoomId,
                this,
                _localGameUid,
                notifyValue,
                "packet120-weapon-slot");

            Log.Information(
                "Channel packet120 <- {Remote}: weapon-slot uid={Uid} slot={Slot} broadcastCount={BroadcastCount}",
                _remoteLabel,
                _localGameUid,
                notifyValue,
                broadcastCount);
            await SendPendingPlayerEnteringClearAsync("packet120");
            await SendPendingSilentLoadoutHudRefreshAsync("packet120");
            return;
        }

        Log.Verbose("Channel packet120 <- {Remote}: value={Value}", _remoteLabel, notifyValue);
        await SendPendingPlayerEnteringClearAsync("packet120");
        await SendPendingSilentLoadoutHudRefreshAsync("packet120");
    }

    /// <summary>
    /// In-game skill/equipment activation (`0x88 &lt;slot&gt;`). The slot matches the packet103
    /// character equipment block, so profession skills (type 1) can be activated from the in-game
    /// skill bar. The retail server acknowledges the activation with packet 160, pushes the packet
    /// 162 ability effect frame when the ability opens an aura/buff (that frame is what opens the
    /// ability on the client) and closes the ability the previous quick slot opened with packet
    /// 155, then passes the activation on to the other players in the room.
    /// </summary>
    private async Task HandlePacket136GameSkillActivateAsync(PacketReader reader)
    {
        if (!reader.TryReadByte(out var slot))
        {
            Log.Warning(
                "Channel packet136 <- {Remote}: malformed skill activation remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        var room = _currentGameRoom;
        if (room is null || !_practiceRoomManager.CanCastProfessionSkill(room.RoomId, _localGameUid)) return;
        if (await TryActivateBattleMedicineAsync(room, slot)) return;

        var slotSummary = DescribeGameEquipmentSlot(room, slot);
        var definition = ResolveGameEquipmentSkillDefinition(room, slot);
        var skillLevel = ResolveGameEquipmentSkillLevel(room, slot);
        if (definition is null || definition.Id == SamuraiSkills.Counter || skillLevel <= 0) return;
        var skillId = definition.Id;
        if (!definition.IsActive)
        {
            // The captured passive slot announcements initialize the owner's HUD.
            if (skillId is not (5 or 6 or 8 or 39)) return;
            await SendPacket160GameSkillActivateAsync(_localGameUid, slot, "packet136-passive");
            await SendPacket162SkillEffectOpenAsync(skillId, slot, definition.BuffId, skillLevel, "packet136-passive");
            return;
        }

        if (SamuraiSkills.IsSamurai(skillId))
        {
            var state = GetLocalPlayerState(room);
            if (state is null || !_practiceRoomManager.TryActivateSamurai(
                    room.RoomId, this, _localGameUid, state, skillId, skillLevel, out var combat))
                return;
            await SendPacket160GameSkillActivateAsync(_localGameUid, slot, "samurai");
            await _practiceRoomManager.BroadcastGameSkillActivateAsync(room.RoomId, this,
                _localGameUid, slot, skillId, -1, skillLevel, "samurai");
            await _practiceRoomManager.BroadcastSamuraiCombatAsync(room.RoomId, combat);
            return;
        }

        if (!_professionSkillCasts.TryActivate(definition, skillLevel, slot, Environment.TickCount64)) return;

        var closedAbilityCount = skillId == 11 ? await CloseOpenSkillAbilitiesAsync("packet136-sprint", 15) : 0;
        await SendPacket160GameSkillActivateAsync(_localGameUid, slot, "packet136-local",
            hasSlotEffect: skillId is not (4 or 11 or 42));
        if (skillId == 1)
        {
            var grants = _practiceRoomManager.ApplyProfessionShield(room.RoomId, _localGameUid, skillLevel,
                definition.ResolveDistance(skillLevel));
            await _practiceRoomManager.BroadcastProfessionShieldAsync(room.RoomId, this, _localGameUid, slot, skillLevel, grants);
            return;
        }
        if (skillId == 4)
        {
            await _practiceRoomManager.BroadcastProfessionHasteAsync(room.RoomId, this, _localGameUid, slot, skillLevel,
                definition.ResolveDistance(skillLevel));
            return;
        }
        if (skillId == 42)
        {
            await _practiceRoomManager.ApplyProfessionOverreactionAsync(room.RoomId, this, _localGameUid, slot, skillLevel);
            return;
        }
        var conduction = skillId == 38 ? _practiceRoomManager.ApplyLifeConduction(room.RoomId, _localGameUid, 8f) : null;
        if (skillId == 38 && conduction is null) return;
        var buffId = definition.BuffId;
        var effectOpenSent = await SendPacket162SkillEffectOpenAsync(definition.Id, slot, buffId, skillLevel, "packet136-local");
        // The packet162 frame carries the ability parameters and is what opens the ability on the
        // client, so the ability id it opened is remembered and closed when a later activation
        // replaces it - but only for the abilities the retail server really replaces (see
        // CapturedSkillEffectFrame.ClosedOnReplace). The ability-id-only frames (Fatal Shot, Poison
        // Pierce, Trap and the guardian Battlefield Heal / Achilles Heel) and Arrow Shower stay open
        // until the match ends, so closing them on the next press would end an effect the retail
        // server keeps running.
        var abilityOpened = effectOpenSent && buffId >= 0;
        if (skillId == GuardianArrowShowerSkillId && abilityOpened) ArmArrowShower(room, skillLevel);
        if (abilityOpened && SkillAbilityUsesExplicitClose(definition.Id))
        {
            lock (_openSkillAbilityIds) _openSkillAbilityIds.Add((byte)buffId);
        }
        // The retail server never answers an activation with packet155: the capture presses
        // Battlefield Heal, Shockwave, Arrow Shower, Healing Beacon and Achilles Heel back to back
        // and only the Arrow Shower ever gets a packet155, seconds later, once its volley is done.
        // Packet155 closes an ability state (see CloseOpenSkillAbilitiesAsync), it does not open one,
        // so answering the press with a 155 killed the state the placement had just established: the
        // Healing Beacon stopped emitting its heal pulses and the enemy device occupying the same
        // small ability id (Healing Beacon ships ability 1) was torn down with it. Only the legacy
        // modes still answer the activation.
        var abilityStateReply = SkillAbilityMode switch
        {
            GameSkillAbilityMode.Off => false,
            GameSkillAbilityMode.Cancel => false,
            _ => true,
        };
        var castSeconds = 0f;
        if (abilityStateReply && buffId >= 0)
        {
            castSeconds = SkillAbilityMode == GameSkillAbilityMode.CastTime
                ? ResolveSkillEffectCastTimeSeconds(definition.Id)
                : 0f;
            ScheduleSkillAbilityOpen((byte)buffId, castSeconds, "packet136-ability");
        }

        var broadcastCount = room is null
            ? 0
            : await _practiceRoomManager.BroadcastGameSkillActivateAsync(
                room.RoomId,
                this,
                _localGameUid,
                slot,
                skillId,
                buffId,
                skillLevel,
                "packet136");
        // Packet 160/162 only drive the client animation; the effect (the guardian heal amount,
        // the Shockwave push) is resolved and published by the server, exactly like the damage of
        // the shooting path. It is only resolved for a slot that really holds a profession skill: a
        // weapon or empty slot resolves to skill id 0 as well, and skill 0 is also the guardian
        // Battlefield Heal, so acting on the raw id fired a heal for every weapon key press.
        if (definition is not null)
        {
            await ApplyGameSkillActivationEffectAsync(room, definition.Id, slot, skillLevel, "packet136-effect");
            if (conduction is not null && room is not null)
                await _practiceRoomManager.BroadcastSamuraiCombatAsync(room.RoomId, conduction);
        }
        else
        {
            Log.Debug(
                "Channel packet136 <- {Remote}: slot={Slot} holds no profession skill, no server effect applied ({SlotSummary})",
                _remoteLabel,
                slot,
                slotSummary);
        }

        Log.Information(
            "Channel packet136 <- {Remote}: slot={Slot} activated ({SlotSummary}); skillId={SkillId} level={SkillLevel} buffId={BuffId} mode={Mode} packet160 ack sent, packet162 effectOpen={EffectOpenSent}, closedAbilities={ClosedAbilityCount}, packet155 abilityStateReply={AbilityStateReply} replyDelaySeconds={CastSeconds}, peerBroadcastCount={BroadcastCount}",
            _remoteLabel,
            slot,
            slotSummary,
            skillId,
            skillLevel,
            buffId,
            SkillAbilityMode,
            effectOpenSent,
            closedAbilityCount,
            abilityStateReply,
            castSeconds,
            broadcastCount);
    }

    /// <summary>
    /// In-game ability release (`0x98 ...`). Packet 136 only starts the quick-slot ability; once the
    /// client has resolved where the ability lands it releases it with packet 152, and the retail
    /// server relays that cast to the room as packet 185 so every client plays the same effect. The
    /// ability state of a self-buff (packet 155) is closed when the quick slot that opened it is
    /// replaced, so a release only has to be relayed.
    /// </summary>
    private async Task HandlePacket152GameSkillCastAsync(PacketReader reader)
    {
        var payload = reader.RemainingSpan.ToArray();
        if (payload.Length > 0)
        {
            _ = reader.TryReadFixedBytes(payload.Length, out _);
        }

        if (payload.Length != 14 || payload[0] != 1)
        {
            Log.Debug("Channel packet152 <- {Remote}: malformed skill cast bytes={Bytes}", _remoteLabel, payload.Length);
            return;
        }

        var room = _currentGameRoom;
        var castSlot = payload[1];
        var slotSummary = room is null
            ? "no-active-room"
            : DescribeGameEquipmentSlot(room, castSlot);
        // The retail server answers a packet152 release with the packet185 relay only: placed
        // abilities such as Trap and the guardian Healing Beacon carry their effect in the packet152
        // payload, and their quick slot opened no packet162/155 ability state at all. The packet185
        // frame itself is per ability (kind + parameter), so the skill and its invested level travel
        // with the relay instead of every placement reusing the Trap frame.
        var definition = ResolveGameEquipmentSkillDefinition(room, castSlot);
        if (room is null || definition is null || ResolveGameSkillCastWorldPosition(payload) is not { } position ||
            !_practiceRoomManager.CanCastProfessionSkill(room.RoomId, _localGameUid) ||
            !_professionSkillCasts.TryRelease(definition.Id, castSlot, Environment.TickCount64)) return;

        var now = Environment.TickCount64;
        foreach (var pending in _pendingProfessionDevices.Values.Where(device => device.IsReportExpired(now)).ToArray())
            _pendingProfessionDevices.TryRemove(pending.Id, out _);
        var device = new PlacedProfessionDevice(room.AllocateProfessionDeviceId(), new(position.X, position.Y, position.Z), now);
        _pendingProfessionDevices[device.Id] = device;

        var castBuffId = definition.BuffId;
        var castSkillId = definition.Id;
        var castSkillLevel = ResolveGameEquipmentSkillLevel(room, castSlot);
        var broadcastCount = await _practiceRoomManager.BroadcastGameSkillCastAsync(
            room.RoomId, _localGameUid, device.Id, payload, castSkillId, castSkillLevel, "packet152");
        if (castSkillId == GuardianHealingBeaconSkillId)
        {
            // The device pulses where it landed, not where the caster stands, so the landing
            // position travels with the release payload.
            StartHealingBeaconLoop(
                castSkillId,
                castSkillLevel,
                device,
                "packet152");
        }
        else if (castSkillId == 13)
        {
            _ = _practiceRoomManager.RunProfessionTrapAsync(room.RoomId, _localGameUid, castSkillLevel, device);
        }

        Log.Information(
            "Channel packet152 <- {Remote}: skill release slot={Slot} ({SlotSummary}) skillId={SkillId} level={Level} buffId={BuffId} payloadBytes={PayloadBytes} hex={PayloadHex}; packet185 relayed to {BroadcastCount} channel(s)",
            _remoteLabel,
            castSlot,
            slotSummary,
            castSkillId,
            castSkillLevel,
            castBuffId,
            payload.Length,
            Convert.ToHexString(payload),
            broadcastCount);
    }

    private void HandlePlacedProfessionDeviceReport(ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 11 || !_pendingProfessionDevices.TryGetValue(payload[0], out var device)) return;
        if (!device.TryReport(payload, Environment.TickCount64)) return;
        _pendingProfessionDevices.TryRemove(device.Id, out _);
        Log.Information("Profession device landed uid={Uid} deviceId={DeviceId} position={Position}",
            _localGameUid, device.Id, device.Position);
    }

    /// <summary>
    /// Whether the ability takes an explicit SC155 when it is interrupted.
    /// </summary>
    private static bool SkillAbilityUsesExplicitClose(int skillId)
    {
        return CapturedSkillEffectFrames.TryGetValue(skillId, out var captured) && captured.ClosedOnReplace;
    }

    /// <summary>
    /// Reads the float patch 14 mistook for the packet162 cast time (it is really the delta flags
    /// word), or 0 when the skill has no captured frame (the retail server sends no packet162 for
    /// placed abilities such as Trap). Only the legacy <see cref="GameSkillAbilityMode.CastTime"/>
    /// mode still uses it, to keep sending packet155 the way patch 14 did.
    /// </summary>
    private static float ResolveSkillEffectCastTimeSeconds(int skillId)
    {
        if (!CapturedSkillEffectFrames.TryGetValue(skillId, out var captured) ||
            captured.Template.Length < GameSkillEffectOpenLegacyCastTimeOffset + sizeof(float))
        {
            return 0f;
        }

        return BitConverter.ToSingle(captured.Template, GameSkillEffectOpenLegacyCastTimeOffset);
    }

    /// <summary>
    /// Sends packet 155 for every ability the local player currently has open and forgets them. The
    /// retail server sends it when another quick slot is activated (and, at match end, for every
    /// ability still open), so this is what actually ends a self-buff such as Stealth or Sprint.
    /// </summary>
    private async Task<int> CloseOpenSkillAbilitiesAsync(string trigger, byte? onlyAbilityId = null)
    {
        byte[] abilityIds;
        lock (_openSkillAbilityIds)
        {
            abilityIds = _openSkillAbilityIds.Where(id => onlyAbilityId is null || id == onlyAbilityId).ToArray();
            foreach (var id in abilityIds) _openSkillAbilityIds.Remove(id);
        }
        foreach (var abilityId in abilityIds)
        {
            await SendPacket155SkillCastStateAsync(_localGameUid, abilityId, trigger + "-close");
            // The other players opened the same ability from the relayed packet162 frame, so they
            // need the same state close or a teammate keeps showing the caster's Stealth/Sprint aura
            // for the rest of the match.
            await BroadcastSkillCastStateToPeersAsync(abilityId, trigger + "-close");
        }

        return abilityIds.Length;
    }

    /// <summary>
    /// Relays one packet155 ability state to the other players of the room, anchored on the local
    /// player, so an ability the caster opened or ended looks the same on every client.
    /// </summary>
    private async Task BroadcastSkillCastStateToPeersAsync(byte abilityId, string trigger)
    {
        var room = _currentGameRoom;
        if (room is null)
        {
            return;
        }

        await _practiceRoomManager.BroadcastGameSkillCastStateAsync(
            room.RoomId,
            this,
            _localGameUid,
            abilityId,
            trigger);
    }

    /// <summary>
    /// Answers a quick-slot activation with the packet 155 ability state. Only abilities that
    /// opened no ability state take this path in the default <see cref="GameSkillAbilityMode.Cancel"/>
    /// mode (placed abilities such as Trap); the legacy modes keep sending it for their reply.
    /// </summary>
    private void ScheduleSkillAbilityOpen(byte abilityId, float castSeconds, string trigger)
    {
        var delay = TimeSpan.FromSeconds(Math.Clamp(castSeconds, 0f, GameSkillAbilityOpenMaxCastSeconds));
        _ = RunSkillAbilityOpenAsync(abilityId, delay, trigger);
    }

    private async Task RunSkillAbilityOpenAsync(byte abilityId, TimeSpan delay, string trigger)
    {
        var generation = _gameInitSpawnHandshakeGeneration;
        var skillGeneration = _professionSkillCasts.Generation;
        try
        {
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay);
            }

            // The reply can be scheduled seconds into the future, so the room may already be gone
            // by the time it fires: drop it instead of writing to a disposed socket.
            if (_clientDisconnected || generation != _gameInitSpawnHandshakeGeneration ||
                skillGeneration != _professionSkillCasts.Generation || _endedMatch is not null ||
                _currentGameRoom is { } room && _practiceRoomManager.IsGameFinished(room.RoomId))
            {
                return;
            }

            await SendPacket155SkillCastStateAsync(_localGameUid, abilityId, trigger);
            await BroadcastSkillCastStateToPeersAsync(abilityId, trigger);
        }
        catch (Exception ex)
        {
            Log.Debug(
                ex,
                "Channel packet155 -> {Remote}: ability state uid={Uid} id={AbilityId} trigger={Trigger} failed",
                _remoteLabel,
                abilityId,
                trigger);
        }
    }

    /// <summary>
    /// The Shockwave reaction ability is opened on the pushed clients by the knockback broadcast, so
    /// it is closed again once the reaction has played: the retail server ends a queued ability state
    /// the same way (its Arrow Shower ability 3 gets a packet155 once the volley is done), and a state
    /// nobody ever closes keeps the receive effect attached to the pushed player for the whole match.
    /// </summary>
    private void ScheduleShockwaveReactionClose(byte[] victimUids, string trigger)
    {
        _ = RunShockwaveReactionCloseAsync(victimUids, GuardianShockwaveReactionCloseDelay, trigger);
    }

    private async Task RunShockwaveReactionCloseAsync(byte[] victimUids, TimeSpan delay, string trigger)
    {
        var generation = _gameInitSpawnHandshakeGeneration;
        try
        {
            await Task.Delay(delay);
            if (_clientDisconnected || generation != _gameInitSpawnHandshakeGeneration || _endedMatch is not null)
            {
                return;
            }

            var room = _currentGameRoom;
            if (room is null)
            {
                return;
            }

            foreach (var victimUid in victimUids)
            {
                await _practiceRoomManager.BroadcastGameSkillCastStateAsync(
                    room.RoomId,
                    this,
                    victimUid,
                    GuardianShockwaveReactionAbilityId,
                    trigger + "-reaction");
            }

            Log.Debug(
                "Channel packet155 -> {Remote}: shockwave reaction state closed victims={Victims} trigger={Trigger}",
                _remoteLabel,
                Convert.ToHexString(victimUids),
                trigger);
        }
        catch (Exception ex)
        {
            Log.Debug(
                ex,
                "Channel packet155 -> {Remote}: shockwave reaction state close failed trigger={Trigger}",
                _remoteLabel,
                trigger);
        }
    }

    /// <summary>Describes an equipment-block slot of the local player for logging purposes.</summary>
    private string DescribeGameEquipmentSlot(PracticeRoomManager.PracticeRoomSession? room, byte slot)
    {
        if (room is null)
        {
            return "no-active-room";
        }

        var playerState = GetLocalPlayerState(room);
        var loadoutItems = playerState?.GetGameLoadoutItems() ??
            Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        var equipmentItems = GetSupportedGameEquipmentBlockItems(loadoutItems);
        foreach (var item in equipmentItems)
        {
            if (item.Slot != slot)
            {
                continue;
            }

            if (item.ItemType == (byte)ShopItemDatabase.ItemType.Skill)
            {
                var definition = SkillCatalog.FindSkill(item.SkillId);
                return $"skillId={item.SkillId},level={item.SkillLevel},res={item.Resource},display={definition?.ResolveDisplay(item.SkillLevel) ?? item.DisplayName}";
            }

            return $"type={item.ItemType},subtype={NormalizeGameEquipmentSubtype(item.Subtype)},res={item.Resource}";
        }

        return "unknown-slot";
    }

    // A missing or non-skill slot must not be confused with skill id 0 (Battlefield Heal).
    private SkillDefinition? ResolveGameEquipmentSkillDefinition(
        PracticeRoomManager.PracticeRoomSession? room,
        byte slot)
    {
        if (room is null)
        {
            return null;
        }

        var playerState = GetLocalPlayerState(room);
        var loadoutItems = playerState?.GetGameLoadoutItems() ??
            Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        foreach (var item in GetSupportedGameEquipmentBlockItems(loadoutItems))
        {
            if (item.Slot == slot && item.ItemType == (byte)ShopItemDatabase.ItemType.Skill)
            {
                return SkillCatalog.FindSkill(item.SkillId);
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the battle level of the profession skill held by a character equipment block slot (0
    /// when the slot is empty, holds a weapon, or requires a skill the player has not learned). Data such as
    /// the Arrow Shower volley size is picked with this level, so it follows the points the player
    /// actually spent.
    /// </summary>
    private int ResolveGameEquipmentSkillLevel(
        PracticeRoomManager.PracticeRoomSession? room,
        byte slot)
    {
        if (room is null)
        {
            return 0;
        }

        var playerState = GetLocalPlayerState(room);
        var loadoutItems = playerState?.GetGameLoadoutItems() ??
            Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        foreach (var item in GetSupportedGameEquipmentBlockItems(loadoutItems))
        {
            if (item.Slot == slot && item.ItemType == (byte)ShopItemDatabase.ItemType.Skill)
            {
                return item.SkillLevel;
            }
        }

        return 0;
    }

    private async Task HandlePacket137GameClientReadyAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet137 <- {Remote}: trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        Log.Verbose("Channel packet137 <- {Remote}: client-side ready notify", _remoteLabel);
        await SendPendingPlayerEnteringClearAsync("packet137");
        await SendPendingSilentLoadoutHudRefreshAsync("packet137");
    }

    private async Task HandlePacket141GameSpawnReadyAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet141 <- {Remote}: trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        Log.Information("Channel packet141 <- {Remote}: local spawn ready; marking local player entered", _remoteLabel);
        if (_currentGameRoom is not null)
        {
            var localMember = GetLocalGameMember(_currentGameRoom);
            _practiceRoomManager.ConfigureBattlePlayer(_currentGameRoom.RoomId, _localGameUid,
                ResolveGameTeamId(localMember), GetLocalPlayerState(_currentGameRoom));
            UpdateLocalGameSpawnPosition(_currentGameRoom, overwriteExisting: true, "packet141");
        }

        if (UseLegacyHotbarBootstrapSequence)
        {
            Log.Information(
                "Channel packet141 <- {Remote}: legacy hotbar bootstrap active; skipping packet107/151 follow-up",
                _remoteLabel);
            return;
        }

        await SendLocalPlayerEnteredOnceAsync();
        _playerEnteringClearRetriesRemaining = PlayerEnteringClearRetryCount;
        _silentLoadoutHudRefreshRetriesRemaining = SilentLoadoutHudRefreshRetryCount;
        await SendPendingPlayerEnteringClearAsync("packet141");
        await SendPendingSilentLoadoutHudRefreshAsync("packet141");
        StartKnifeAutoRearmLoopIfNeeded("packet141");
        if (_currentGameRoom is not null)
        {
            if (!_gameScoreSnapshotSent)
            {
                _gameScoreSnapshotSent = true;
                await _practiceRoomManager.SendGameScoreSnapshotAsync(_currentGameRoom.RoomId, this);
            }
            await _practiceRoomManager.ActivateBotsAsync(_currentGameRoom.RoomId, this);
        }
    }

    private async Task HandlePacket113GameActionScalarAsync(PacketReader reader)
    {
        if (!reader.TryReadInt(out var rawValue))
        {
            Log.Warning(
                "Channel packet113 <- {Remote}: malformed action scalar remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        var room = _currentGameRoom;
        var uid = _localGameUid;
        await SendPacket114GameActionScalarAckAsync(rawValue, "packet113-local-ack");
        await SendKnifeWeaponRearmAsync("packet113");
        if (room is not null)
            await _practiceRoomManager.ReportGameFallAsync(room, this, uid, BitConverter.Int32BitsToSingle(rawValue));
    }

    private async Task HandleGrenadeLauncherDetonationAsync(PacketReader reader)
    {
        if (_currentGameRoom is not { } room) return;
        // The client detonates its oldest shell when it receives the scalar 114 echo.
        // A short request may carry only the selected slot, with no command word.
        var command = reader.TryReadInt(out var raw) ? raw : LauncherDetonateCommand;
        await DetonateQueuedLauncherShellAsync(room, command);
    }

    private async Task HandlePacket114GameProjectileNotifyAsync(PacketReader reader)
    {
        var payload = reader.RemainingSpan.ToArray();
        if (payload.Length > 0)
        {
            _ = reader.TryReadFixedBytes(payload.Length, out _);
        }

        PracticeRoomManager.GameDamageBroadcastResult damageResult;
        string reason;
        byte attackerUid = 0;
        byte slotOneBased = 0;
        if (_currentGameRoom is null)
        {
            reason = "room-missing";
            damageResult = PracticeRoomManager.GameDamageBroadcastResult.NotApplied;
        }
        else if (!TryReadProjectileNotifyHit(payload, out attackerUid, out slotOneBased))
        {
            reason = "payload-not-hit";
            damageResult = PracticeRoomManager.GameDamageBroadcastResult.NotApplied;
        }
        else if (await TryHandleExplosionNotifyAsync(payload, attackerUid, slotOneBased))
        {
            return;
        }
        else if (attackerUid == _localGameUid)
        {
            reason = "self-notify";
            damageResult = PracticeRoomManager.GameDamageBroadcastResult.NotApplied;
        }
        else if (!_practiceRoomManager.TryGetRecentProjectileDamage(
                     _currentGameRoom.RoomId,
                     attackerUid,
                     slotOneBased,
                     out var damage,
                     out var hitRule,
                     out var projectileShot))
        {
            reason = "recent-projectile-missing";
            damageResult = PracticeRoomManager.GameDamageBroadcastResult.NotApplied;
        }
        else if (IsDuplicateProjectileNotify(_currentGameRoom.RoomId, attackerUid, _localGameUid, slotOneBased))
        {
            reason = "duplicate";
            damageResult = PracticeRoomManager.GameDamageBroadcastResult.NotApplied;
        }
        else
        {
            damageResult = await _practiceRoomManager.BroadcastGameDamageAsync(
                _currentGameRoom.RoomId,
                this,
                attackerUid,
                damage,
                hitRule,
                _localGameUid,
                new PracticeRoomManager.GameWeaponHit(projectileShot, PlayShot: false, Projectile: true));
            reason = damageResult.Reason;
        }

        Log.Information(
            "Channel packet114 <- {Remote}: projectile notify uid={Uid} attackerUid={AttackerUid} slot={Slot} payloadBytes={PayloadBytes} hex={PayloadHex} shorts={Shorts} floats={Floats}; damageApplied={DamageApplied}, victimUid={VictimUid}, victimHealth={VictimHealth}/{VictimMaxHealth}, killed={Killed}, damageBroadcastCount={DamageBroadcastCount}, deathBroadcastCount={DeathBroadcastCount}, damageReason={DamageReason}",
            _remoteLabel,
            _localGameUid,
            attackerUid,
            slotOneBased,
            payload.Length,
            Convert.ToHexString(payload),
            FormatProjectilePayloadShorts(payload),
            FormatProjectilePayloadFloats(payload),
            damageResult.Applied,
            damageResult.VictimUid,
            damageResult.VictimHealth,
            damageResult.VictimMaxHealth,
            damageResult.Killed,
            damageResult.BroadcastCount,
            damageResult.DeathBroadcastCount,
            reason);
    }

    private async Task HandlePacket156GameInfoOverlayRequestAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet156 <- {Remote}: expected empty payload trailing={Trailing}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        if (_currentGameRoom is not null && IsBossGameRoom(_currentGameRoom))
        {
            // 官方 boss 图上这条请求的回包是 157（4 个 0 字节）+ 一条 112，
            // 客户端收到后自己会发「加载完成」的 157（见 _bossClientLoadingComplete）。
            await SendBossOverlayInfoAsync("packet156");
        }

        Log.Information("Channel packet156 <- {Remote}: game-info overlay show request; packet194 ack sent", _remoteLabel);
        await SendPacket194GameInfoOverlayShowAckAsync();
    }

    private async Task HandlePacket162ConfirmRefreshBornPointAsync(PacketReader reader)
    {
        var payload = reader.RemainingSpan.ToArray();
        if (payload.Length > 0)
        {
            _ = reader.TryReadFixedBytes(payload.Length, out _);
        }

        if (_currentGameRoom is null)
        {
            Log.Warning(
                "Channel packet162 <- {Remote}: confirm-refresh-born-point ignored, no active game room trailingBytes={TrailingBytes} hex={PayloadHex}",
                _remoteLabel,
                payload.Length,
                Convert.ToHexString(payload));
            return;
        }

        if (_practiceRoomManager.TryGetGamePlayerHealth(_currentGameRoom.RoomId, _localGameUid, out var health, out _) && health <= 0)
        {
            await _practiceRoomManager.RespawnGamePlayerAsync(_currentGameRoom.RoomId, _localGameUid, "packet162");
            return;
        }

        var localMember = GetLocalGameMember(_currentGameRoom);
        _practiceRoomManager.ConfigureBattlePlayer(_currentGameRoom.RoomId, _localGameUid,
            ResolveGameTeamId(localMember), GetLocalPlayerState(_currentGameRoom));
        _professionSkillCasts.ClearPending();
        ClearWeaponReloads();
        UpdateLocalGameSpawnPosition(_currentGameRoom, overwriteExisting: true, "packet162");

        await SendPacket111GameSpawnAsync(_currentGameRoom);
        var broadcastCount = await _practiceRoomManager.BroadcastGamePlayerRespawnAsync(
            _currentGameRoom.RoomId,
            this,
            _localGameUid);

        Log.Information(
            "Channel packet162 <- {Remote}: confirm-refresh-born-point uid={Uid} health={Health} trailingBytes={TrailingBytes} hex={PayloadHex}; packet111 local respawn sent, broadcastCount={BroadcastCount}",
            _remoteLabel,
            _localGameUid,
            ResolveLocalRuntimeMaxHealth(_currentGameRoom),
            payload.Length,
            Convert.ToHexString(payload),
            broadcastCount);
    }

    private async Task HandlePacket157GameClientNoPayloadAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet157 <- {Remote}: expected empty payload trailing={Trailing}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        // The retail server answers the loading-complete notify with the player-entering overlay
        // clear (packet151, float 0.0), which is what hands control over to the in-game HUD.
        // 冒险远征的 boss 场景很大，这条通知还兼作「地图加载完成」，
        // 出生包要等它（见 RunBossLocalSpawnAsync）。
        _bossClientLoadingComplete = true;
        Log.Information("Channel packet157 <- {Remote}: loading complete; packet151 overlay clear sent", _remoteLabel);
        await SendPacket151PlayerEnteringCompleteAsync("packet157", _playerEnteringClearRetriesRemaining);
    }

    private async Task HandlePacket121LeaveGameAsync(PacketReader reader)
    {
        if (reader.Remaining > 0)
        {
            Log.Verbose(
                "Channel packet121 <- {Remote}: leave-game trailing={Remaining}",
                _remoteLabel,
                reader.Remaining);
        }

        await CleanupGameStateAsync(resetMemberState: true, trigger: "packet121-leave-game");
        _returnedToRoomFromGame = _currentRoomId != 0;
        _state = _returnedToRoomFromGame ? ChannelState.InRoom : ChannelState.AwaitRoomEnter;

        await SendPacket12GameLeaveNotifyAsync();
        if (_practiceRoomManager.TryGetByRoomId(_currentRoomId, out var room))
            await SendRoomSnapshotAsync(room);
    }

    private async Task HandlePacket105GameSyncAsync(PacketReader reader)
    {
        if (_currentGameRoom is not { } room)
        {
            Log.Warning("Channel packet105 <- {Remote}: ignored, no active game room", _remoteLabel);
            return;
        }

        if (!reader.TryReadByte(out var tick) || !reader.TryReadByte(out var flags))
        {
            Log.Warning(
                "Channel packet105 <- {Remote}: malformed sync payload remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        _lastGameMovementTick = tick;

        var expectedOptionalBytes = GetGameMovementOptionalByteCount(flags);
        if (reader.Remaining < expectedOptionalBytes)
        {
            Log.Warning(
                "Channel packet105 <- {Remote}: truncated sync payload tick={Tick} flags=0x{Flags:X2} remaining={Remaining} expectedOptionalBytes={ExpectedOptionalBytes}",
                _remoteLabel,
                tick,
                flags,
                reader.Remaining,
                expectedOptionalBytes);
            return;
        }

        if (!reader.TryReadFixedBytes(expectedOptionalBytes, out var optionalPayload))
        {
            Log.Warning(
                "Channel packet105 <- {Remote}: failed to consume optional payload tick={Tick} flags=0x{Flags:X2} remaining={Remaining} expectedOptionalBytes={ExpectedOptionalBytes}",
                _remoteLabel,
                tick,
                flags,
                reader.Remaining,
                expectedOptionalBytes);
            return;
        }

        var trailingBytes = reader.Remaining;
        var trailingPayloadHex = trailingBytes > 0
            ? Convert.ToHexString(reader.RemainingSpan.ToArray())
            : string.Empty;
        var sampleAt = Environment.TickCount64;
        var movement = new PracticeRoomManager.GameMovementDelta(
            _localGameUid,
            tick,
            flags,
            optionalPayload,
            DateTimeOffset.UtcNow);
        // The scripted bow self-push rides the original input tick. Native launches
        // are simulated by the client and leave its movement stream untouched.
        var blastMotionActive = _practiceRoomManager.TryGetBlastMotionPosition(room, _localGameUid, out var blastPosition);
        if (blastMotionActive) movement = ApplyBlastPosition(movement, blastPosition);
        var movementSample = DecodeGameMovementSample(movement.Flags, movement.OptionalPayload);
        if (movementSample.InputByte.HasValue)
        {
            _lastGameMovementInputByte = movementSample.InputByte.Value;
            _hasLastGameMovementInputByte = true;
        }

        if (movementSample.HasPosition && !blastMotionActive)
        {
            _practiceRoomManager.UpdateGamePosition(
                room.RoomId,
                _localGameUid,
                new PracticeRoomManager.GamePosition(
                    movementSample.PositionXRaw,
                    movementSample.PositionYRaw,
                    movementSample.PositionZRaw,
                    movementSample.YawRaw,
                    movementSample.HasFacing ? movementSample.Facing0Raw : null,
                    movementSample.HasFacing ? movementSample.Facing1Raw : null,
                    DateTimeOffset.UtcNow));
        }

        var broadcastCount = 0;
        // The capture carries empty CS105 heartbeats but no empty SC110 frames. Keep processing
        // state-only input locally, including the back-device flag used by the fall tracker.
        if (movement.OptionalPayload.Length > 0)
        {
            _practiceRoomManager.UpdateGameMovement(room.RoomId, movement);
            broadcastCount = await _practiceRoomManager.BroadcastGameMovementAsync(room.RoomId, this, movement);
            await SendPacket110GameMovementAsync(movement);
        }

        if (!blastMotionActive && (movementSample.HasPosition || (flags & PracticeRoomManager.BackDeviceMovementFlag) != 0))
        {
            await _practiceRoomManager.ObserveGameFallAsync(room, this, movement.Uid,
                movementSample.HasPosition ? movementSample.PositionYRaw : null, flags, sampleAt);
        }

        var hasRollOrDirectionInput =
            movementSample.InputByte.HasValue &&
            (movementSample.InputByte.Value & 0xF6) != 0;
        if (EnableMovementCoordinateChangeLog &&
            (hasRollOrDirectionInput || movementSample.HasPosition || _movementDebugSamplesRemaining > 0))
        {
            if (_movementDebugSamplesRemaining > 0)
            {
                _movementDebugSamplesRemaining--;
            }

            Log.Information(
                "Channel packet105 movement sample <- {Remote}: tick={Tick} flags=0x{Flags:X2} input={InputByte} inputKnown={InputKnown} direction={Direction} actionBits={ActionBits} hasYaw={HasYaw} yawRaw={YawRaw} hasPos={HasPosition} posRaw={PositionRaw} hasFacing={HasFacing} facingRaw={FacingRaw} optionalBytes={OptionalBytes} trailingBytes={TrailingBytes} uid={Uid} broadcastCount={BroadcastCount}",
                _remoteLabel,
                tick,
                flags,
                FormatOptionalByte(movementSample.InputByte),
                movementSample.InputByte.HasValue || _hasLastGameMovementInputByte,
                FormatMovementDirection(movementSample.InputByte ?? (_hasLastGameMovementInputByte ? _lastGameMovementInputByte : null)),
                FormatMovementActionBits(movementSample.InputByte ?? (_hasLastGameMovementInputByte ? _lastGameMovementInputByte : null)),
                movementSample.YawRaw.HasValue,
                movementSample.YawRaw?.ToString(CultureInfo.InvariantCulture) ?? "-",
                movementSample.HasPosition,
                movementSample.HasPosition
                    ? $"({movementSample.PositionXRaw},{movementSample.PositionYRaw},{movementSample.PositionZRaw})"
                    : "-",
                movementSample.HasFacing,
                movementSample.HasFacing
                    ? $"({movementSample.Facing0Raw},{movementSample.Facing1Raw})"
                    : "-",
                optionalPayload.Length,
                trailingBytes,
                movement.Uid,
                broadcastCount);
        }

        Log.Verbose(
            "Channel packet105 <- {Remote}: tick={Tick} flags=0x{Flags:X2} optionalBytes={OptionalBytes} trailingBytes={TrailingBytes} uid={Uid} broadcastCount={BroadcastCount} trailingPayload={TrailingPayloadHex}",
            _remoteLabel,
            tick,
            flags,
            optionalPayload.Length,
            trailingBytes,
            movement.Uid,
            broadcastCount,
            trailingPayloadHex);

        await SendActiveClientGameInitRefreshOnceAsync("packet105-active-client");
        await SendPendingPlayerEnteringClearAsync("packet105");
        await SendPendingSilentLoadoutHudRefreshAsync("packet105");
    }

    private async Task HandlePacket106GameActionPoseAsync(PacketReader reader)
    {
        var payload = reader.RemainingSpan.ToArray();
        if (!reader.TryReadByte(out var action) ||
            !reader.TryReadShort(out var originXRaw) ||
            !reader.TryReadShort(out var originYRaw) ||
            !reader.TryReadShort(out var originZRaw) ||
            !reader.TryReadShort(out var facing0Raw) ||
            !reader.TryReadShort(out var facing1Raw) ||
            !reader.TryReadByte(out var poseState) ||
            !TryReadProtocolFloat(reader, out var vectorX) ||
            !TryReadProtocolFloat(reader, out var vectorY) ||
            !TryReadProtocolFloat(reader, out var vectorZ))
        {
            Log.Warning(
                "Channel packet106 <- {Remote}: malformed action-pose payloadBytes={PayloadBytes} remaining={Remaining} hex={PayloadHex}",
                _remoteLabel,
                payload.Length,
                reader.Remaining,
                Convert.ToHexString(payload));
            return;
        }

        byte? optionalTag = null;
        short? optionalValue = null;
        byte? optionalByte = null;
        if (reader.TryReadByte(out var optionalTagValue))
        {
            optionalTag = optionalTagValue;
            if (optionalTagValue != 0 &&
                reader.TryReadShort(out var optionalShortValue) &&
                reader.TryReadByte(out var optionalByteValue))
            {
                optionalValue = optionalShortValue;
                optionalByte = optionalByteValue;
            }
        }

        var trailingBytes = reader.Remaining;
        var trailingPayloadHex = string.Empty;
        if (trailingBytes > 0)
        {
            reader.TryReadFixedBytes(trailingBytes, out var trailingPayload);
            trailingPayloadHex = Convert.ToHexString(trailingPayload ?? Array.Empty<byte>());
        }

        var originX = ActionPoseRawToWorldCoordinate(originXRaw);
        var originY = ActionPoseRawToWorldCoordinate(originYRaw);
        var originZ = ActionPoseRawToWorldCoordinate(originZRaw);
        if (_currentGameRoom is null)
        {
            Log.Warning(
                "Channel packet106 <- {Remote}: action-pose ignored, no active game room action={Action} poseState={PoseState} origin={Origin} vector={Vector}",
                _remoteLabel,
                action,
                poseState,
                FormatGameVector3(originX, originY, originZ),
                FormatGameVector3(vectorX, vectorY, vectorZ));
            return;
        }

        if (!IsFiniteGameVector3(originX, originY, originZ) ||
            !IsFiniteGameVector3(vectorX, vectorY, vectorZ))
        {
            Log.Warning(
                "Channel packet106 <- {Remote}: action-pose skipped action={Action} poseState={PoseState} origin={Origin} vector={Vector} payloadBytes={PayloadBytes} hex={PayloadHex}",
                _remoteLabel,
                action,
                poseState,
                FormatGameVector3(originX, originY, originZ),
                FormatGameVector3(vectorX, vectorY, vectorZ),
                payload.Length,
                Convert.ToHexString(payload));
            return;
        }

        // The local client sends launcher position updates with an out-of-range pose slot.
        // Consume them before slot fallback, ammo accounting and player position updates.
        if (action == 0 && poseState == 6 && TryRecordLauncherPosition(_currentGameRoom,
            new(originX, originY, originZ), new(vectorX, vectorY, vectorZ))) return;

        // In the 9511 capture this byte matches the preceding zero-based CS120 slot + 1.
        var slotOneBased = ResolveShootSlotOneBased(poseState);
        var weaponItem = ResolveLocalLoadoutItem(slotOneBased);
        if (weaponItem is not { ItemType: (byte)ShopItemDatabase.ItemType.Equipment }) return;
        if (!IsArrowShowerContinuation(_currentGameRoom, weaponItem) && TryBlockShotDuringReload(weaponItem))
        {
            Log.Information("Shot blocked during reload uid={Uid} slot={Slot} weapon={Weapon}",
                _localGameUid, slotOneBased, weaponItem.Resource);
            return;
        }
        UpdateLocalGamePositionFromActionPose(originX, originY, originZ, facing0Raw, facing1Raw);
        var shoot = new PracticeRoomManager.GameShootAction(
            _localGameUid,
            action,
            slotOneBased,
            originXRaw,
            originYRaw,
            originZRaw,
            facing0Raw,
            facing1Raw,
            vectorX,
            vectorY,
            vectorZ,
            DateTimeOffset.UtcNow);
        var clientTargetUid = ResolveClientShootTargetUid(optionalTag, optionalValue);
        if (IsHeavyProjectileWeapon(weaponItem) || IsBowProjectileWeapon(weaponItem))
        {
            await FireExplosiveProjectileAsync(_currentGameRoom, weaponItem, shoot, clientTargetUid);
            return;
        }

        RecordAcceptedWeaponShot(_currentGameRoom, weaponItem);
        if (NormalizeGameEquipmentSubtype(weaponItem.Subtype) == 16)
        {
            var bolt = _practiceRoomManager.PreparePlayerCrossbowHit(_currentGameRoom, this, shoot,
                ResolveGameWeaponDamage(weaponItem), ResolveGameWeaponHitRule(weaponItem));
            await _practiceRoomManager.BroadcastGameShootAsync(_currentGameRoom.RoomId, this, shoot);
            if (bolt is not null) _ = _practiceRoomManager.ResolveCrossbowHitAsync(bolt);
            await CloseOpenSkillAbilitiesAsync("packet106-crossbow", 15);
            return;
        }
        await CloseOpenSkillAbilitiesAsync("packet106-shoot", 15);
        var weaponDamage = ResolveGameWeaponDamage(weaponItem);
        var hitRule = ResolveGameWeaponHitRule(weaponItem);
        var (broadcastCount, damageResult) = await _practiceRoomManager.BroadcastGameShotDamageAsync(
            _currentGameRoom.RoomId,
            this,
            shoot,
            weaponDamage,
            hitRule,
            clientTargetUid);

        Log.Information(
            "Channel packet106 <- {Remote}: shoot action={Action} uid={Uid} slot={Slot} poseState={PoseState} weapon={WeaponResource} weaponDamage={WeaponDamage} hitRadius={HitRadius} maxRange={MaxRange} origin={Origin} vector={Vector} facing0={Facing0} facing1={Facing1} optionalTag={OptionalTag} optionalValue={OptionalValue} optionalByte={OptionalByte} clientTargetUid={ClientTargetUid} trailingBytes={TrailingBytes} trailingPayload={TrailingPayloadHex}; packet113 broadcastCount={BroadcastCount}, damageApplied={DamageApplied}, victimUid={VictimUid}, victimHealth={VictimHealth}/{VictimMaxHealth}, killed={Killed}, damageBroadcastCount={DamageBroadcastCount}, deathBroadcastCount={DeathBroadcastCount}, damageReason={DamageReason}, candidates={DamageCandidateCount}, positioned={DamagePositionedCandidateCount}, attackerTeam={DamageAttackerTeamId}, bestHitScore={DamageBestHitScore}",
            _remoteLabel,
            action,
            _localGameUid,
            slotOneBased,
            poseState,
            weaponItem?.Resource ?? "-",
            weaponDamage,
            hitRule.HitRadius,
            hitRule.MaxRange,
            FormatGameVector3(originX, originY, originZ),
            FormatGameVector3(vectorX, vectorY, vectorZ),
            unchecked((ushort)facing0Raw),
            unchecked((ushort)facing1Raw),
            optionalTag,
            optionalValue,
            optionalByte,
            clientTargetUid,
            trailingBytes,
            trailingPayloadHex,
            broadcastCount,
            damageResult.Applied,
            damageResult.VictimUid,
            damageResult.VictimHealth,
            damageResult.VictimMaxHealth,
            damageResult.Killed,
            damageResult.BroadcastCount,
            damageResult.DeathBroadcastCount,
            damageResult.Reason,
            damageResult.CandidateCount,
            damageResult.PositionedCandidateCount,
            damageResult.AttackerTeamId,
            FormatGameHitScore(damageResult.BestHitScore));
    }

    private async Task HandlePacket112GameActionVectorAsync(PacketReader reader)
    {
        if (!reader.TryReadByte(out var action) ||
            !TryReadProtocolFloat(reader, out var originX) ||
            !TryReadProtocolFloat(reader, out var originY) ||
            !TryReadProtocolFloat(reader, out var originZ) ||
            !TryReadProtocolFloat(reader, out var vectorX) ||
            !TryReadProtocolFloat(reader, out var vectorY) ||
            !TryReadProtocolFloat(reader, out var vectorZ) ||
            !reader.TryReadShort(out var facing0Raw) ||
            !reader.TryReadShort(out var facing1Raw))
        {
            Log.Warning(
                "Channel packet112 <- {Remote}: malformed action-vector payload remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        if (_currentGameRoom is not { } room || ResolveLocalLoadoutItem(action) is not { } item ||
            NormalizeGameEquipmentSubtype(item.Subtype) != 10)
        {
            return;
        }

        await ThrowGrenadeAsync(room, item, new(originX, originY, originZ), new(vectorX, vectorY, vectorZ),
            facing0Raw, facing1Raw);
    }

    private async Task HandlePacket117GameReloadAsync(PacketReader reader)
    {
        if (_currentGameRoom is not { } room)
        {
            Log.Warning("Channel packet117 <- {Remote}: reload ignored, no active game room", _remoteLabel);
            return;
        }

        if (reader.Remaining > 0)
        {
            var trailingBytes = reader.Remaining;
            reader.TryReadFixedBytes(trailingBytes, out var trailingPayload);
            Log.Verbose(
                "Channel packet117 <- {Remote}: unexpected reload trailingBytes={TrailingBytes} hex={PayloadHex}",
                _remoteLabel,
                trailingBytes,
                Convert.ToHexString(trailingPayload ?? Array.Empty<byte>()));
            return;
        }

        if (ResolveReloadRequestItem() is not { } item || !CanReloadWeapon(item) ||
            !_practiceRoomManager.TryGetExplosionOwner(room, this, _localGameUid, out var owner, out _)) return;

        var newReload = BeginWeaponReload(owner, item, "packet117");
        if (newReload is not null) _ = FinishWeaponReloadAfterDelayAsync(newReload);

        Task? localReply = null;
        lock (_weaponReloadLock)
        {
            if (!TryGetWeaponReloadNoLock(item, out var pending) || pending.Announced) return;
            pending.Announced = true;
            if (_useCustomReloadAmmoSync)
                localReply = SendPacket175GameReloadReadyAsync(item.Slot, "packet117-custom-ack");
            else if (ResolveCurrentReloadReadySlot() == item.Slot)
                localReply = SendPacket117RemoteReloadActionAsync(owner.Uid);
        }
        if (localReply is not null) await localReply;
        // SC117 has no slot. A late report can belong to a different weapon than the one
        // peers currently see. Its deadline is still tracked on the original item.
        if (ResolveCurrentReloadReadySlot() == item.Slot)
            await _practiceRoomManager.BroadcastGameReloadActionAsync(room.RoomId, this, owner.Uid);
    }

    private async Task HandlePacket118GameDropWeaponAsync(PacketReader reader)
    {
        if (_currentGameRoom is null)
        {
            Log.Warning("Channel packet118 <- {Remote}: drop-weapon ignored, no active game room", _remoteLabel);
            return;
        }

        if (reader.Remaining > 0)
        {
            var trailingBytes = reader.Remaining;
            reader.TryReadFixedBytes(trailingBytes, out var trailingPayload);
            Log.Verbose(
                "Channel packet118 <- {Remote}: unexpected drop-weapon trailingBytes={TrailingBytes} hex={PayloadHex}",
                _remoteLabel,
                trailingBytes,
                Convert.ToHexString(trailingPayload ?? Array.Empty<byte>()));
        }

        var broadcastCount = await _practiceRoomManager.BroadcastGameDropWeaponAsync(
            _currentGameRoom.RoomId,
            this,
            _localGameUid);

        Log.Verbose(
            "Channel packet118 <- {Remote}: drop-weapon uid={Uid} broadcastCount={BroadcastCount}",
            _remoteLabel,
            _localGameUid,
            broadcastCount);
    }

    private void HandlePacket125GamePickUpDropItem(PacketReader reader)
    {
        if (_currentGameRoom is null)
        {
            Log.Warning("Channel packet125 <- {Remote}: pickup-drop-item ignored, no active game room", _remoteLabel);
            return;
        }

        var payload = reader.RemainingSpan.ToArray();
        if (reader.Remaining > 0)
        {
            reader.TryReadFixedBytes(reader.Remaining, out _);
        }

        Log.Information(
            "Channel packet125 <- {Remote}: pickup-drop-item uid={Uid} payloadBytes={PayloadBytes} hex={PayloadHex}; broadcast skipped",
            _remoteLabel,
            _localGameUid,
            payload.Length,
            Convert.ToHexString(payload));
    }

    private async Task HandlePacket142GameReloadReadyAsync(PacketReader reader)
    {
        if (_currentGameRoom is null)
        {
            Log.Warning("Channel packet142 <- {Remote}: reload-ready ignored, no active game room", _remoteLabel);
            return;
        }

        var slot = reader.TryReadByte(out var clientSlot) && clientSlot > 0
            ? clientSlot
            : ResolveCurrentReloadReadySlot();
        if (slot > ClientWeaponSlotCount || reader.Remaining != 0 || ResolveLocalLoadoutItem(slot) is not { } item) return;

        // This notification is advisory. Both early and repeated reports leave the
        // pending refill to the original CS117 deadline, or the grenade rearm timer.
        if (NormalizeGameEquipmentSubtype(item.Subtype) == 10) return;
        Task reply;
        lock (_weaponReloadLock)
        {
            if (TryGetWeaponReloadNoLock(item, out _)) return;
            reply = SendPacket175GameReloadReadyAsync(slot, "packet142-reload-ack");
        }
        await reply;
    }

    private async Task HandlePacket143GameActionStateAsync(PacketReader reader)
    {
        if (!reader.TryReadInt(out var actionCode) || !reader.TryReadByte(out var actionState))
        {
            Log.Warning(
                "Channel packet143 <- {Remote}: malformed action-state payload remaining={Remaining}",
                _remoteLabel,
                reader.Remaining);
            return;
        }

        if (reader.Remaining > 0)
        {
            var trailingBytes = reader.Remaining;
            reader.TryReadFixedBytes(trailingBytes, out var trailingPayload);
            Log.Verbose(
                "Channel packet143 <- {Remote}: actionCode={ActionCode} state={ActionState} trailingBytes={TrailingBytes} hex={PayloadHex}",
                _remoteLabel,
                actionCode,
                actionState,
                trailingBytes,
                Convert.ToHexString(trailingPayload ?? Array.Empty<byte>()));
        }

        if (_currentGameRoom is null)
        {
            Log.Warning(
                "Channel packet143 <- {Remote}: action-state ignored, no active game room actionCode={ActionCode} state={ActionState}",
                _remoteLabel,
                actionCode,
                actionState);
            return;
        }

        if (TryResolveWeaponSlotChange(actionCode, actionState, out var weaponSlot, out var weaponSlotReason))
        {
            await SyncLocalWeaponSelectionAsync(weaponSlot, weaponSlotReason);
            var weaponSlotBroadcastCount = await _practiceRoomManager.BroadcastGameWeaponSlotAsync(
                _currentGameRoom.RoomId,
                this,
                _localGameUid,
                weaponSlot,
                weaponSlotReason);

            Log.Information(
                "Channel packet143 <- {Remote}: weapon-slot broadcast actionCode={ActionCode} state={ActionState} uid={Uid} slot={Slot} reason={Reason} broadcastCount={BroadcastCount}",
                _remoteLabel,
                actionCode,
                actionState,
                _localGameUid,
                weaponSlot,
                weaponSlotReason,
                weaponSlotBroadcastCount);
            return;
        }

        Log.Verbose(
            "Channel packet143 <- {Remote}: actionCode={ActionCode} state={ActionState} consumed",
            _remoteLabel,
            actionCode,
            actionState);
    }

    private bool TryResolveWeaponSlotChange(
        int actionCode,
        byte actionState,
        out byte weaponSlot,
        out string reason)
    {
        weaponSlot = 0;
        reason = string.Empty;

        if (actionState == GameActionStateInactive)
        {
            return false;
        }

        var availableSlots = GetAvailableClientWeaponSlots(ClientWeaponSlotCount);
        if (availableSlots.Length == 0)
        {
            return false;
        }

        if (actionCode is >= GameActionFirstDirectWeaponSlotCode and <= GameActionLastDirectWeaponSlotCode)
        {
            var requestedSlot = (byte)(actionCode - GameActionFirstDirectWeaponSlotCode);
            if (!availableSlots.Contains(requestedSlot) || !TryApplyLocalWeaponSlot(requestedSlot))
            {
                return false;
            }

            weaponSlot = requestedSlot;
            reason = "packet143-direct-weapon-slot";
            return true;
        }

        if (actionCode == GameActionNextWeaponCode)
        {
            foreach (var candidateSlot in availableSlots.Where(slot => slot < ClientScrollableWeaponSlotCount))
            {
                if (candidateSlot <= _currentWeaponSlot)
                {
                    continue;
                }

                if (!TryApplyLocalWeaponSlot(candidateSlot))
                {
                    return false;
                }

                weaponSlot = candidateSlot;
                reason = "packet143-next-weapon";
                return true;
            }

            return false;
        }

        if (actionCode == GameActionPreviousWeaponCode)
        {
            foreach (var candidateSlot in availableSlots
                         .Where(slot => slot < ClientScrollableWeaponSlotCount)
                         .OrderByDescending(slot => slot))
            {
                if (candidateSlot >= _currentWeaponSlot)
                {
                    continue;
                }

                if (!TryApplyLocalWeaponSlot(candidateSlot))
                {
                    return false;
                }

                weaponSlot = candidateSlot;
                reason = "packet143-previous-weapon";
                return true;
            }

            return false;
        }

        if (actionCode != GameActionAlternateWeaponCode)
        {
            return false;
        }

        if (_previousWeaponSlot != _currentWeaponSlot &&
            availableSlots.Contains(_previousWeaponSlot) &&
            TryApplyLocalWeaponSlot(_previousWeaponSlot))
        {
            weaponSlot = _currentWeaponSlot;
            reason = "packet143-alternate-previous-weapon";
            return true;
        }

        foreach (var candidateSlot in availableSlots)
        {
            if (candidateSlot == _currentWeaponSlot)
            {
                continue;
            }

            if (!TryApplyLocalWeaponSlot(candidateSlot))
            {
                return false;
            }

            weaponSlot = candidateSlot;
            reason = "packet143-alternate-first-weapon";
            return true;
        }

        return false;
    }

    private bool TryApplyLocalWeaponSlot(byte weaponSlot, byte maxSlotExclusive = ClientWeaponSlotCount)
    {
        if (weaponSlot >= maxSlotExclusive || weaponSlot == _currentWeaponSlot)
        {
            return false;
        }

        _previousWeaponSlot = _currentWeaponSlot;
        _currentWeaponSlot = weaponSlot;
        return true;
    }

    private byte[] GetAvailableClientWeaponSlots(byte slotCount)
    {
        if (_currentGameRoom is null)
        {
            return [];
        }

        var playerState = GetLocalPlayerState(_currentGameRoom);
        var loadoutItems = playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        return GetSupportedGameEquipmentItems(loadoutItems)
            .Select(item => (int)item.Slot - 1)
            .Where(slot => slot >= 0 && slot < slotCount)
            .Distinct()
            .OrderBy(slot => slot)
            .Select(slot => (byte)slot)
            .ToArray();
    }

    private byte ResolveCurrentReloadReadySlot()
    {
        return (byte)(Math.Min((int)_currentWeaponSlot, ClientWeaponSlotCount - 1) + 1);
    }

    private byte ResolveShootSlotOneBased(byte poseState)
    {
        if (poseState is > 0 and <= ClientWeaponSlotCount)
        {
            return poseState;
        }

        return ResolveCurrentReloadReadySlot();
    }

    private async Task<bool> SendLocalReloadReadyAsync(byte slotOneBased, string trigger)
    {
        slotOneBased = (byte)Math.Clamp((int)slotOneBased, 1, ClientWeaponSlotCount);
        var item = ResolveLocalLoadoutItem(slotOneBased);
        var ammoRefreshSent = false;
        if (item is not null)
        {
            await SendPacket143GameLoadoutItemRefreshAsync(item, trigger);
            ammoRefreshSent = true;
        }

        await SendPacket175GameReloadReadyAsync(slotOneBased, trigger);
        return ammoRefreshSent;
    }

    private PlayerStore.PlayerState.GameLoadoutItem? ResolveLocalLoadoutItem(byte slotOneBased)
    {
        if (_currentGameRoom is null)
        {
            return null;
        }

        var playerState = GetLocalPlayerState(_currentGameRoom);
        var loadoutItems = playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        return loadoutItems.FirstOrDefault(item => item.Slot == slotOneBased && IsSupportedGameEquipmentItem(item));
    }

    internal static int ResolveGameWeaponDamage(PlayerStore.PlayerState.GameLoadoutItem? item)
    {
        if (item is not null &&
            TryGetWeaponTipNumber(item, "output", out var output) &&
            output > 0f)
        {
            return Math.Clamp(WeaponUpgrades.Damage(output, item.RefitLevel, ResolveWeaponAddition(item)), 1, MaxGameHurtDamage);
        }

        return DefaultGameHurtDamage;
    }

    private static WeaponUpgrades.Addition? ResolveWeaponAddition(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (item.AdditionMap is not { Count: > 0 }) return null;
        var tip = ResolveWeaponDefinition(item)?.Tip as IReadOnlyDictionary<string, object?>;
        return WeaponUpgrades.ResolveAddition(item.AdditionMap, WeaponUpgrades.GetProperties(NormalizeGameEquipmentSubtype(item.Subtype), tip));
    }

    private byte ResolveClientShootTargetUid(byte? optionalTag, short? optionalValue)
    {
        if (optionalTag is not > 0 ||
            optionalTag.Value == _localGameUid)
        {
            return 0;
        }

        return optionalTag.Value;
    }

    internal static PracticeRoomManager.GameDamageHitRule ResolveGameWeaponHitRule(
        PlayerStore.PlayerState.GameLoadoutItem? item)
    {
        var subtype = item is null ? (byte)0 : NormalizeGameEquipmentSubtype(item.Subtype);
        var hitRadius = subtype switch
        {
            4 => ShotgunShootHitRadius,
            6 => MeleeShootHitRadius,
            13 => ShieldShootHitRadius,
            12 => ArrowProjectileHitRadius,
            _ => DefaultShootHitRadius
        };
        var maxRange = subtype switch
        {
            4 => ShotgunShootMaxRange,
            6 => MeleeShootMaxRange,
            13 => ShieldShootMaxRange,
            11 => DefaultShootMaxRange,
            12 or 16 => DefaultShootMaxRange,
            _ => DefaultShootMaxRange
        };
        var criticalRate = 0f;
        var criticalMultiplier = 2f;
        if (item is not null)
        {
            if (TryGetWeaponTipNumber(item, "criticalRate", out var rate)) criticalRate = rate;
            criticalRate = Math.Clamp(criticalRate + (float)WeaponUpgrades.Value(ResolveWeaponAddition(item), WeaponUpgrades.CriticalRate), 0f, 1f);
            if (TryGetWeaponTipNumber(item, "criticalDamage", out var multiplier)) criticalMultiplier = multiplier;
        }

        var knockbackDistance = 0f;
        var knockbackLift = 0f;
        var allowServerHitWithoutClientTarget = false;

        if (item is not null && subtype != 16 &&
            TryGetWeaponTipNumber(item, "distance", out var distance) &&
            distance > 0f)
        {
            var rangeAddition = (float)WeaponUpgrades.Value(ResolveWeaponAddition(item), WeaponUpgrades.Range);
            maxRange = Math.Clamp(NormalizeWeaponDistance(distance + rangeAddition), 0.5f, DefaultShootMaxRange);
        }

        if (item is not null && IsHeavyProjectileWeapon(item))
        {
            hitRadius = ResolveWeaponDamageRadius(item, HeavyProjectileHitRadius);
            maxRange = DefaultShootMaxRange;
            knockbackDistance = HeavyProjectileKnockbackDistance;
            knockbackLift = HeavyProjectileKnockbackLift;
            allowServerHitWithoutClientTarget = true;
        }
        else if (item is not null && IsBowProjectileWeapon(item))
        {
            hitRadius = ResolveWeaponDamageRadius(item, ArrowProjectileHitRadius);
            maxRange = DefaultShootMaxRange;
            knockbackDistance = ArrowProjectileKnockbackDistance;
            knockbackLift = ArrowProjectileKnockbackLift;
            allowServerHitWithoutClientTarget = true;
        }

        return new PracticeRoomManager.GameDamageHitRule(
            RequireShootHit: true,
            UseProximityHit: subtype is 6 or 13,
            HitRadius: hitRadius,
            MaxRange: maxRange,
            KnockbackDistance: knockbackDistance,
            KnockbackLift: knockbackLift,
            AllowServerHitWithoutClientTarget: allowServerHitWithoutClientTarget,
            CriticalRate: criticalRate,
            CriticalMultiplier: criticalMultiplier,
            WeaponSubtype: subtype,
            Knife: item?.Resource.StartsWith("knives_", StringComparison.OrdinalIgnoreCase) == true);
    }

    private static bool IsHeavyProjectileWeapon(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var subtype = NormalizeGameEquipmentSubtype(item.Subtype);
        return subtype is 11 or 14 ||
               item.Resource.StartsWith("rpg_", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsBowProjectileWeapon(PlayerStore.PlayerState.GameLoadoutItem item) =>
        NormalizeGameEquipmentSubtype(item.Subtype) == 12 ||
        item.Resource.StartsWith("bow_", StringComparison.OrdinalIgnoreCase);

    private static float ResolveWeaponDamageRadius(PlayerStore.PlayerState.GameLoadoutItem item, float fallback)
    {
        if (TryGetWeaponTipNumber(item, "damageRadius", out var damageRadius) && damageRadius > 0f)
        {
            return Math.Clamp(NormalizeWeaponDistance(damageRadius), 0.5f, DefaultShootMaxRange);
        }

        if (TryGetWeaponTipNumber(item, "damage_radius", out damageRadius) && damageRadius > 0f)
        {
            return Math.Clamp(NormalizeWeaponDistance(damageRadius), 0.5f, DefaultShootMaxRange);
        }

        return fallback;
    }

    private static float NormalizeWeaponDistance(float distance)
    {
        return WeaponUpgrades.NormalizeDistance(distance);
    }

    private static bool TryGetWeaponTipNumber(PlayerStore.PlayerState.GameLoadoutItem loadoutItem, string propertyName, out float value)
    {
        value = 0f;
        if (ResolveWeaponDefinition(loadoutItem)?.Tip is not IReadOnlyDictionary<string, object?> tip ||
            !tip.TryGetValue(propertyName, out var propertyValue))
        {
            return false;
        }

        return TryReadTipNumber(propertyValue, out value);
    }

    private static bool TryReadTipNumber(object? value, out float number)
    {
        number = 0f;
        switch (value)
        {
            case float f when float.IsFinite(f):
                number = f;
                return true;
            case double d when double.IsFinite(d):
                number = (float)d;
                return true;
            case int i:
                number = i;
                return true;
            case long l:
                number = l;
                return true;
            case IReadOnlyList<object?> list:
                foreach (var item in list)
                {
                    if (TryReadTipNumber(item, out number))
                    {
                        return true;
                    }
                }

                return false;
            case JsonElement element:
                return TryReadJsonElementNumber(element, out number);
            default:
                return false;
        }
    }

    private static bool TryReadJsonElementNumber(JsonElement element, out float number)
    {
        number = 0f;
        switch (element.ValueKind)
        {
            case JsonValueKind.Number when element.TryGetSingle(out var single) && float.IsFinite(single):
                number = single;
                return true;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (TryReadJsonElementNumber(item, out number))
                    {
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }
    }

    private static int GetGameMovementOptionalByteCount(byte flags)
    {
        var length = 0;
        if ((flags & 0x01) != 0)
        {
            length += 1;
        }

        if ((flags & 0x08) != 0)
        {
            length += 2;
        }

        if ((flags & 0x04) != 0)
        {
            length += 6;
        }

        if ((flags & 0x02) != 0)
        {
            length += 4;
        }

        return length;
    }

    private static bool TryReadProtocolFloat(PacketReader reader, out float value)
    {
        value = 0f;
        if (!reader.TryReadInt(out var rawValue))
        {
            return false;
        }

        value = BitConverter.Int32BitsToSingle(rawValue);
        return true;
    }

    private static void WriteGameObjectDeltaFlags(PacketWriter writer, int flags)
    {
        writer.WriteByte((byte)(flags >> 24));
        writer.WriteByte((byte)(flags >> 16));
        writer.WriteByte((byte)(flags >> 8));
        writer.WriteByte((byte)flags);
    }

    private static void WriteCompressedVector3Raw(PacketWriter writer, short x, short y, short z)
    {
        writer.WriteShort(x);
        writer.WriteShort(y);
        writer.WriteShort(z);
    }

    private static void WriteCompressedVector3(PacketWriter writer, float x, float y, float z)
    {
        writer.WriteShort(ToCompressedVectorRaw(x));
        writer.WriteShort(ToCompressedVectorRaw(y));
        writer.WriteShort(ToCompressedVectorRaw(z));
    }

    private static short ToCompressedVectorRaw(float value)
    {
        if (!float.IsFinite(value))
        {
            return 0;
        }

        return (short)Math.Clamp(
            (int)MathF.Round(value * ActionPoseRawCoordinateScale),
            short.MinValue + 1,
            short.MaxValue);
    }

    private static (float X, float Y, float Z) ResolveRemoteShootVector(PracticeRoomManager.GameShootAction shoot)
    {
        if (IsUsableShootVector(shoot.VectorX, shoot.VectorY, shoot.VectorZ))
        {
            return (shoot.VectorX, shoot.VectorY, shoot.VectorZ);
        }

        var yaw = RawAngleToRadians(shoot.Facing0Raw);
        var pitch = RawAngleToRadians(shoot.Facing1Raw);
        var cosPitch = MathF.Cos(pitch);
        var x = MathF.Sin(yaw) * cosPitch * ShootFallbackVectorLength;
        var y = MathF.Sin(pitch) * ShootFallbackVectorLength;
        var z = -MathF.Cos(yaw) * cosPitch * ShootFallbackVectorLength;
        return IsFiniteGameVector3(x, y, z) ? (x, y, z) : (0f, 0f, -ShootFallbackVectorLength);
    }

    private static bool IsUsableShootVector(float x, float y, float z)
    {
        return IsFiniteGameVector3(x, y, z) &&
               (MathF.Abs(x) > ShootVectorEpsilon ||
                MathF.Abs(y) > ShootVectorEpsilon ||
                MathF.Abs(z) > ShootVectorEpsilon);
    }

    private static float RawAngleToRadians(short raw)
    {
        return (raw & AngleRawMask) / FacingRawAngleScale;
    }

    private static float ActionPoseRawToWorldCoordinate(short raw)
    {
        return raw / ActionPoseRawCoordinateScale;
    }

    private static bool IsFiniteGameVector3(float x, float y, float z)
    {
        return float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z);
    }

    private static MovementSyncSample DecodeGameMovementSample(byte flags, byte[] payload)
    {
        var offset = 0;
        byte? inputByte = null;
        short? yawRaw = null;
        var hasPosition = false;
        short positionXRaw = 0;
        short positionYRaw = 0;
        short positionZRaw = 0;
        var hasFacing = false;
        short facing0Raw = 0;
        short facing1Raw = 0;

        if ((flags & 0x01) != 0 && TryReadInt8(payload, ref offset, out var input))
        {
            inputByte = input;
        }

        if ((flags & 0x08) != 0 && TryReadInt16LittleEndian(payload, ref offset, out var yaw))
        {
            yawRaw = yaw;
        }

        if ((flags & 0x04) != 0 &&
            TryReadInt16LittleEndian(payload, ref offset, out var posX) &&
            TryReadInt16LittleEndian(payload, ref offset, out var posY) &&
            TryReadInt16LittleEndian(payload, ref offset, out var posZ))
        {
            hasPosition = true;
            positionXRaw = posX;
            positionYRaw = posY;
            positionZRaw = posZ;
        }

        if ((flags & 0x02) != 0 &&
            TryReadInt16LittleEndian(payload, ref offset, out var facing0) &&
            TryReadInt16LittleEndian(payload, ref offset, out var facing1))
        {
            hasFacing = true;
            facing0Raw = facing0;
            facing1Raw = facing1;
        }

        return new MovementSyncSample(
            inputByte,
            yawRaw,
            hasPosition,
            positionXRaw,
            positionYRaw,
            positionZRaw,
            hasFacing,
            facing0Raw,
            facing1Raw);
    }

    private static bool TryReadInt8(byte[] payload, ref int offset, out byte value)
    {
        value = 0;
        if (offset >= payload.Length)
        {
            return false;
        }

        value = payload[offset];
        offset++;
        return true;
    }

    private static bool TryReadInt16LittleEndian(byte[] payload, ref int offset, out short value)
    {
        value = 0;
        if (payload.Length - offset < 2)
        {
            return false;
        }

        value = (short)(payload[offset] | (payload[offset + 1] << 8));
        offset += 2;
        return true;
    }

    private static string FormatProjectilePayloadShorts(byte[] payload)
    {
        if (payload.Length < 2)
        {
            return "-";
        }

        var values = new List<string>(payload.Length / 2);
        var offset = 0;
        while (TryReadInt16LittleEndian(payload, ref offset, out var value))
        {
            values.Add(value.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(",", values);
    }

    private static string FormatProjectilePayloadFloats(byte[] payload)
    {
        if (payload.Length < 4)
        {
            return "-";
        }

        var values = new List<string>(payload.Length / 4);
        for (var offset = 0; payload.Length - offset >= 4; offset += 4)
        {
            var raw = payload[offset] |
                      (payload[offset + 1] << 8) |
                      (payload[offset + 2] << 16) |
                      (payload[offset + 3] << 24);
            var value = BitConverter.Int32BitsToSingle(raw);
            values.Add(float.IsFinite(value)
                ? value.ToString("0.###", CultureInfo.InvariantCulture)
                : "-");
        }

        return string.Join(",", values);
    }

    private static bool TryReadProjectileNotifyHit(byte[] payload, out byte attackerUid, out byte slotOneBased)
    {
        attackerUid = 0;
        slotOneBased = 0;
        if (payload.Length < ProjectileNotifyMinHitPayloadBytes)
        {
            return false;
        }

        var rawAttackerUid = payload[0] |
                             (payload[1] << 8) |
                             (payload[2] << 16) |
                             (payload[3] << 24);
        if (rawAttackerUid is <= 0 or > byte.MaxValue)
        {
            return false;
        }

        attackerUid = (byte)rawAttackerUid;
        slotOneBased = payload[4];
        if (slotOneBased > ClientWeaponSlotCount)
        {
            slotOneBased = 0;
        }

        return true;
    }

    private bool IsDuplicateProjectileNotify(
        int roomId,
        byte attackerUid,
        byte victimUid,
        byte slotOneBased)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var key in _recentProjectileNotifyByKey
                     .Where(item => (now - item.Value).TotalSeconds > ProjectileNotifyDedupSeconds)
                     .Select(item => item.Key)
                     .ToArray())
        {
            _recentProjectileNotifyByKey.Remove(key);
        }

        var dedupKey = string.Create(
            CultureInfo.InvariantCulture,
            $"{roomId}:{attackerUid}:{victimUid}:{slotOneBased}");
        if (_recentProjectileNotifyByKey.ContainsKey(dedupKey))
        {
            return true;
        }

        _recentProjectileNotifyByKey[dedupKey] = now;
        return false;
    }

    private static string FormatOptionalByte(byte? value)
    {
        return value.HasValue
            ? $"0x{value.Value:X2}"
            : "-";
    }

    private static string FormatMovementDirection(byte? input)
    {
        if (!input.HasValue)
        {
            return "-";
        }

        var parts = new List<string>(4);
        var value = input.Value;
        if ((value & 0x10) != 0)
        {
            parts.Add("forward");
        }

        if ((value & 0x20) != 0)
        {
            parts.Add("back");
        }

        if ((value & 0x40) != 0)
        {
            parts.Add("left");
        }

        if ((value & 0x80) != 0)
        {
            parts.Add("right");
        }

        return parts.Count == 0
            ? "none"
            : string.Join("+", parts);
    }

    private static string FormatMovementActionBits(byte? input)
    {
        if (!input.HasValue)
        {
            return "-";
        }

        var parts = new List<string>(3);
        var value = input.Value;
        if ((value & 0x01) != 0)
        {
            parts.Add("bit01");
        }

        if ((value & 0x02) != 0)
        {
            parts.Add("bit02");
        }

        if ((value & 0x04) != 0)
        {
            parts.Add("bit04");
        }

        return parts.Count == 0
            ? "none"
            : string.Join("+", parts);
    }

    private readonly record struct MovementSyncSample(
        byte? InputByte,
        short? YawRaw,
        bool HasPosition,
        short PositionXRaw,
        short PositionYRaw,
        short PositionZRaw,
        bool HasFacing,
        short Facing0Raw,
        short Facing1Raw);

    private readonly record struct TeleportCoordinates(
        float X,
        float Y,
        float Z,
        bool Relative,
        PracticeRoomManager.GamePosition Position);

    private async Task SendPendingPlayerEnteringClearAsync(string trigger)
    {
        if (_playerEnteringClearRetriesRemaining <= 0)
        {
            return;
        }

        _playerEnteringClearRetriesRemaining--;
        await SendPacket151PlayerEnteringCompleteAsync(trigger, _playerEnteringClearRetriesRemaining);
    }

    private async Task SendPendingSilentLoadoutHudRefreshAsync(string trigger)
    {
        if (_silentLoadoutHudRefreshRetriesRemaining <= 0 || _currentGameRoom is null)
        {
            return;
        }

        var playerState = GetLocalPlayerState(_currentGameRoom);
        var loadoutItems = playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        if (loadoutItems.Count == 0)
        {
            _silentLoadoutHudRefreshRetriesRemaining = 0;
            Log.Verbose(
                "Channel packet143 silent in-game hotbar refresh skipped for {Remote}: trigger={Trigger} loadout=empty",
                _remoteLabel,
                trigger);
            return;
        }

        _silentLoadoutHudRefreshRetriesRemaining--;
        await SendPacket143SilentGameLoadoutHudRefreshAsync(
            loadoutItems,
            trigger,
            _silentLoadoutHudRefreshRetriesRemaining);
    }

    private void StartKnifeAutoRearmLoopIfNeeded(string trigger)
    {
        if (!EnableKnifeAutoRearmLoop || _knifeAutoRearmCts is not null || _currentGameRoom is null)
        {
            return;
        }

        var interval = ResolveKnifeAutoRearmInterval(_currentGameRoom);
        if (interval is null)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _knifeAutoRearmCts = cts;
        _ = RunKnifeAutoRearmLoopAsync(trigger, interval.Value, cts.Token);

        Log.Information(
            "Channel knife auto rearm loop started -> {Remote}: trigger={Trigger} intervalMs={IntervalMs}",
            _remoteLabel,
            trigger,
            (int)interval.Value.TotalMilliseconds);
    }

    private void StopKnifeAutoRearmLoop()
    {
        var cts = _knifeAutoRearmCts;
        if (cts is null)
        {
            return;
        }

        _knifeAutoRearmCts = null;
        cts.Cancel();
    }

    private async Task RunKnifeAutoRearmLoopAsync(
        string trigger,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(KnifeAutoRearmInitialDelaySeconds), cancellationToken);
            while (!cancellationToken.IsCancellationRequested &&
                   _state == ChannelState.InGame &&
                   _currentGameRoom is not null)
            {
                var sentCount = await SendKnifeWeaponRearmAsync($"auto-{trigger}");
                if (sentCount == 0)
                {
                    break;
                }

                await Task.Delay(interval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Channel knife auto rearm loop stopped after send failure -> {Remote}", _remoteLabel);
            if (_currentGameRoom is not null)
            {
                _practiceRoomManager.UnregisterGameChannel(_currentGameRoom.RoomId, this, out _);
            }
        }
        finally
        {
            if (_knifeAutoRearmCts?.Token == cancellationToken)
            {
                _knifeAutoRearmCts = null;
            }
        }
    }

    private TimeSpan? ResolveKnifeAutoRearmInterval(PracticeRoomManager.PracticeRoomSession room)
    {
        var playerState = GetLocalPlayerState(room);
        var knifeItems = (playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>())
            .Where(IsKnifeRearmGameEquipmentItem)
            .ToArray();
        if (knifeItems.Length == 0)
        {
            return null;
        }

        return knifeItems
            .Select(ResolveSpecialWeaponRearmInterval)
            .DefaultIfEmpty(TimeSpan.FromSeconds(SpecialWeaponRearmMinSeconds))
            .Min();
    }

    internal async Task<int> SendKnifeWeaponRearmAsync(string trigger)
    {
        if (_currentGameRoom is null)
        {
            return 0;
        }

        var playerState = GetLocalPlayerState(_currentGameRoom);
        var knifeItems = (playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>())
            .Where(IsKnifeRearmGameEquipmentItem)
            .OrderBy(item => item.Slot)
            .ToArray();
        var sentCount = 0;
        foreach (var item in knifeItems)
        {
            if (item.Slot == 0)
            {
                continue;
            }

            await SendPacket143GameLoadoutItemRefreshAsync(item, $"knife-rearm-{trigger}");
            await SendPacket175GameReloadReadyAsync(item.Slot, $"knife-rearm-{trigger}");
            sentCount++;
        }

        if (sentCount > 0)
        {
            Log.Information(
                "Channel knife weapon rearm -> {Remote}: trigger={Trigger} itemCount={ItemCount}",
                _remoteLabel,
                trigger,
                sentCount);
        }

        return sentCount;
    }

    private Task SendPacket15Async()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(15);
        return SendPacketAsync(writer);
    }

    private Task SendPacket6RoomReadyNotifyAsync(long characterId, bool ready)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(6);
        writer.WriteLong(characterId);
        writer.WriteByte(ready ? (byte)1 : (byte)0);

        Log.Information(
            "Channel packet6 -> {Remote}: characterId={CharacterId} ready={Ready}",
            _remoteLabel,
            characterId,
            ready);

        return SendPacketAsync(writer);
    }

    private Task SendPacket8GameStartNotifyAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(8);

        Log.Information("Channel packet8 -> {Remote}: game-start notify", _remoteLabel);
        return SendPacketAsync(writer);
    }

    private Task SendPacket9GameClientEnterNotifyAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        var member = GetLocalGameMember(room);
        var characterId = member?.CharacterId ?? room.HostCharacterId;

        writer.WriteShort(9);
        writer.WriteLong(characterId);

        Log.Information(
            "Channel packet9 -> {Remote}: characterId={CharacterId} game-client-enter notify",
            _remoteLabel,
            characterId);

        return SendPacketAsync(writer);
    }

    private Task SendPacket12GameLeaveNotifyAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(12);

        Log.Information("Channel packet12 -> {Remote}: game-leave notify", _remoteLabel);
        return SendPacketAsync(writer);
    }

    private Task SendPacket22GameStartResultAsync(int resultCode, byte subCode = 0)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(22);
        writer.WriteInt(resultCode);
        writer.WriteByte(subCode);

        Log.Information(
            "Channel packet22 -> {Remote}: resultCode={ResultCode} subCode={SubCode}",
            _remoteLabel,
            resultCode,
            subCode);

        return SendPacketAsync(writer);
    }

    private Task SendPacket21GameReadyResultAsync(int resultCode)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(21);
        writer.WriteInt(resultCode);

        Log.Information(
            "Channel packet21 -> {Remote}: resultCode={ResultCode}",
            _remoteLabel,
            resultCode);

        return SendPacketAsync(writer);
    }

    private Task SendPacket100GameEnterResultAsync(int resultCode, byte subCode = 0)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(100);
        writer.WriteInt(resultCode);
        writer.WriteByte(subCode);

        Log.Information(
            "Channel packet100 -> {Remote}: resultCode={ResultCode} subCode={SubCode}",
            _remoteLabel,
            resultCode,
            subCode);

        return SendPacketAsync(writer);
    }

    private Task SendPacket102GameAuthenticationAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        var levelCode = ResolveBattleLevelCode(room);
        var mapId = ResolveBattleMapId(levelCode);

        writer.WriteShort(102);
        writer.WriteString(levelCode);
        writer.WriteByte(room.GameType);
        writer.WriteByte(_localGameUid);
        if (room.GameType == LobbyLevelCatalog.ParkGameType)
            writer.WriteFloat(0.05f);
        else
            writer.WriteInt(mapId);

        Log.Information(
            "Channel packet102 -> {Remote}: levelCode={LevelCode} gameType={GameType} localUid={LocalUid} roomLevelId={RoomLevelId} mapId={MapId}",
            _remoteLabel,
            levelCode,
            room.GameType,
            _localGameUid,
            room.LevelId,
            mapId);

        return SendPacketAsync(writer);
    }

    private Task SendPacket105GameLoadingReadyAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(105);

        Log.Information("Channel packet105 -> {Remote}: game-loading substate advance", _remoteLabel);
        return SendPacketAsync(writer);
    }

    private Task SendPacket109GamePingBackAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(109);

        Log.Verbose("Channel packet109 -> {Remote}: ping back", _remoteLabel);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket110GameMovementAsync(PracticeRoomManager.GameMovementDelta movement)
    {
        var expected = GetGameMovementOptionalByteCount(movement.Flags);
        if (movement.OptionalPayload.Length != expected)
        {
            Log.Warning("Channel packet110 -> {Remote}: invalid movement uid={Uid} flags=0x{Flags:X2} payloadBytes={Bytes} expected={Expected}",
                _remoteLabel, movement.Uid, movement.Flags, movement.OptionalPayload.Length, expected);
            return Task.CompletedTask;
        }
        if (expected == 0) return Task.CompletedTask;

        using var writer = new PacketWriter();
        writer.WriteShort(110);
        writer.WriteByte(movement.Uid);
        writer.WriteByte(movement.Tick);
        writer.WriteByte(movement.Flags);
        writer.WriteRaw(movement.OptionalPayload);

        Log.Verbose(
            "Channel packet110 -> {Remote}: uid={Uid} tick={Tick} flags=0x{Flags:X2} optionalBytes={OptionalBytes}",
            _remoteLabel,
            movement.Uid,
            movement.Tick,
            movement.Flags,
            movement.OptionalPayload.Length);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket113RemoteShootAsync(PracticeRoomManager.GameShootAction shoot,
        PracticeRoomManager.GameDamageAction? damage = null, bool playShot = true)
    {
        using var writer = new PacketWriter();
        var vector = ResolveRemoteShootVector(shoot);

        writer.WriteShort(GameRemoteShootPacketId);
        // Packet 184 is the client's fixed Spurt hit, including its skill icon. Weapon hits
        // belong to 113, where target health is bit 20 (bit 14 is the attacker's score).
        var flags = damage.HasValue
            ? (GameRemoteShootObjectDeltaFlags & ~GameObjectDeltaSkipTargetFlag) |
              GameObjectDeltaTargetUidFlag | GameObjectDeltaWeaponVictimHealthFlag
            : GameRemoteShootObjectDeltaFlags;
        if (damage?.KillScore is not null) flags |= 0x00003C00; // 113: streak/best bits 10/11, kills/deaths 12/13.
        WriteGameObjectDeltaFlags(writer, flags);
        writer.WriteByte(shoot.Uid);
        if (damage is { } hit) writer.WriteByte(hit.VictimUid);
        writer.WriteByte(shoot.SlotOneBased);
        writer.WriteByte(playShot ? GameRemoteShootActionByte : (byte)0);
        if (damage?.KillScore is { } score)
        {
            WriteGameKillStreak(writer, score);
            WriteGameKillScore(writer, score);
        }
        if (damage is { } health) writer.WriteInt(health.VictimHealth);
        else writer.WriteByte(GameRemoteShootSkipTargetMarker);
        WriteCompressedVector3Raw(writer, shoot.OriginXRaw, shoot.OriginYRaw, shoot.OriginZRaw);
        WriteCompressedVector3(writer, vector.X, vector.Y, vector.Z);
        writer.WriteShort(shoot.Facing0Raw);
        writer.WriteShort(shoot.Facing1Raw);

        Log.Verbose(
            "Channel packet113 -> {Remote}: remote shoot uid={Uid} action={Action} slot={Slot} originRaw=({OriginX},{OriginY},{OriginZ}) vector={Vector} facing0={Facing0} facing1={Facing1}",
            _remoteLabel,
            shoot.Uid,
            shoot.Action,
            shoot.SlotOneBased,
            shoot.OriginXRaw,
            shoot.OriginYRaw,
            shoot.OriginZRaw,
            FormatGameVector3(vector.X, vector.Y, vector.Z),
            unchecked((ushort)shoot.Facing0Raw),
            unchecked((ushort)shoot.Facing1Raw));
        return SendPacketAsync(writer);
    }

    internal Task SendPacket117RemoteReloadActionAsync(byte actorUid)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(117);
        writer.WriteByte(actorUid);

        Log.Information(
            "Channel packet117 -> {Remote}: remote reload uid={Uid}",
            _remoteLabel,
            actorUid);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket118RemoteDropWeaponAsync(byte actorUid)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(118);
        writer.WriteByte(actorUid);

        Log.Verbose(
            "Channel packet118 -> {Remote}: remote drop-weapon uid={Uid}",
            _remoteLabel,
            actorUid);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket128RemoteWeaponSlotAsync(
        byte actorUid,
        byte weaponSlotZeroBased,
        string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(GameRemoteWeaponSlotPacketId);
        writer.WriteByte(actorUid);
        // Unlike packet113, native packet128 passes the index directly to SelectWeapon.
        writer.WriteByte(weaponSlotZeroBased);

        Log.Verbose(
            "Channel packet128 -> {Remote}: remote weapon-slot uid={Uid} slot={Slot} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            weaponSlotZeroBased,
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Packet 160: in-game skill/equipment activation state (`0x40 &lt;slot&gt; 01 01`), matching the
    /// retail server reply to the client packet 136 activation request.
    /// This acknowledges the receiving client's quick-slot request. It must never be replayed to
    /// peers: their local skill controller may activate the same slot. Peers receive 162/185 only.
    /// </summary>
    internal Task SendPacket160GameSkillActivateAsync(byte actorUid, byte slot, string trigger,
        bool hasSlotEffect = true, bool relay = false)
    {
        if (!relay && actorUid != _localGameUid) return Task.CompletedTask;
        using var writer = new PacketWriter();
        writer.WriteShort(GameSkillActivateStatePacketId);
        writer.WriteByte(actorUid);
        writer.WriteByte(slot);
        writer.WriteByte(GameSkillActivateStateFlag);
        writer.WriteByte(hasSlotEffect ? GameSkillActivateStateFlag : (byte)0);

        Log.Debug(
            "Channel packet160 -> {Remote}: uid={ActorUid} slot={Slot} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            slot,
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Per placed ability packet185 relay frame, captured from the retail sessions: the byte right
    /// after the caster uid (the kind the client keys the spawned object on) plus the u32 parameter
    /// the trailing bytes carry. The Assault Trap (quick slot 6) relays `01 &lt;payload&gt; 00 00 00 00
    /// 00 00 00` and the Guardian Healing Beacon (quick slot 7) relays `02 &lt;payload&gt; B8 0B 00 00 00
    /// 00 00`. The relayed payload starts with the device ID instead of the CS152 marker.
    /// </summary>
    /// <param name="Kind">Byte the client keys the placed object on (1 = trap/mine, 2 = device).</param>
    /// <param name="Parameters">
    /// Ability parameter per invested level (index 0 = level 1), written into the trailing u32; null
    /// when the frame carries no parameter and the trailing bytes stay zero.
    /// </param>
    private sealed record CapturedSkillCastFrame(byte Kind, int[]? Parameters = null);

    private static readonly Dictionary<int, CapturedSkillCastFrame> CapturedSkillCastFrames = new()
    {
        // Assault Trap: kind 1 with no parameter. Keep it explicit so a placement that is not in the
        // table cannot silently inherit the beacon kind.
        [13] = new(Kind: 1),
        // Guardian Healing Beacon: kind 2 and the total heal the retail server reports for the
        // invested level (`tips_abilities_Healing_Beacon_modeN` = 3000/4000/5000/6000/8000).
        [14] = new(Kind: 2, Parameters: [3000, 4000, 5000, 6000, 8000])
    };

    private static int ResolveSkillCastParameter(int[]? parameters, int level)
    {
        if (parameters is null || parameters.Length == 0)
        {
            return 0;
        }

        return parameters[Math.Clamp(level, 1, parameters.Length) - 1];
    }

    /// <summary>
    /// Packet 185: relays an in-game ability release (client packet 152) to a room client. The layout
    /// matches the retail server: `&lt;caster uid&gt; &lt;kind&gt; &lt;payload&gt; &lt;param u32&gt; 00 00 00`, with the
    /// kind / parameter pair taken from <see cref="CapturedSkillCastFrames"/> so each placed ability
    /// spawns the object the retail server spawns (the beacon used to come out as a mine because the
    /// Trap frame was replayed for it).
    /// </summary>
    internal Task SendPacket185GameSkillCastAsync(
        byte actorUid,
        byte deviceId,
        byte[] payload,
        int skillId,
        int skillLevel,
        string trigger)
    {
        if (!CapturedSkillCastFrames.TryGetValue(skillId, out var captured)) return Task.CompletedTask;
        var parameter = ResolveSkillCastParameter(captured.Parameters, skillLevel);

        using var writer = new PacketWriter();

        writer.WriteShort(GameSkillCastBroadcastPacketId);
        writer.WriteByte(actorUid);
        writer.WriteByte(captured.Kind);
        // In CS152 byte 0 is a marker. SC185 gives the device its room ID here.
        writer.WriteByte(deviceId);
        writer.WriteRaw(payload[1..]);
        writer.WriteInt(parameter);
        for (var i = 0; i < GameSkillCastBroadcastTrailingBytes - sizeof(int); i++)
        {
            writer.WriteByte(0);
        }

        Log.Debug(
            "Channel packet185 -> {Remote}: skill cast relay trigger={Trigger} skillId={SkillId} level={Level} kind={Kind} parameter={Parameter} payloadBytes={PayloadBytes} hex={PayloadHex}",
            _remoteLabel,
            trigger,
            skillId,
            skillLevel,
            captured.Kind,
            parameter,
            payload.Length,
            Convert.ToHexString(payload));
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Packet 155: closes an in-game ability state (`0x40 00 00 00 &lt;abilityId&gt; 00`). The payload byte
    /// is the ability ("buff") id, not the quick slot. See <see cref="CloseOpenSkillAbilitiesAsync"/>:
    /// the retail server sends it when the ability the packet162 frame opened has to end, not to
    /// open it.
    /// </summary>
    internal Task SendPacket155SkillCastStateAsync(byte actorUid, byte abilityId, string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(GameSkillCastStatePacketId);
        writer.WriteByte(actorUid);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteByte(abilityId);
        writer.WriteByte(GameSkillCastStateTrailingByte);

        Log.Debug(
            "Channel packet155 -> {Remote}: ability state uid={Uid} id={AbilityId} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            abilityId,
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Packet 162: opens the in-game ability of a quick-slot ability right after packet 160. The
    /// payload carries the ability parameters the client applies to the caster and the retail server
    /// fills it from its own skill tables; the frame is what actually turns the ability on, which is
    /// why the ability id it opened goes into the open-ability set closed later by packet155. The
    /// frames below were captured verbatim from the retail server and are replayed byte for byte,
    /// except for the identity bytes the client correlates with the packet136 request: the actor uid,
    /// plus the quick slot and ability id whenever the captured frame actually stores them.
    /// Abilities without a captured frame (placed abilities such as Trap travel through the
    /// packet152/185 path instead) send no packet162 and have no ability state to open or close.
    /// </summary>
    /// <param name="Template">Captured frame, replayed verbatim.</param>
    /// <param name="Slot">Quick slot the captured frame was produced for.</param>
    /// <param name="BuffId">In-game ability ("buff") id the captured frame opens.</param>
    /// <param name="ClosedOnReplace">
    /// True when the retail server closes this ability again as soon as another quick slot is
    /// activated (Stealth and Deadly Sprint); false for the abilities that stay open until the
    /// player leaves the match.
    /// </param>
    /// <param name="VolleyCounts">
    /// Number of projectiles the ability fires per invested level (index 0 = level 1) for the
    /// abilities whose captured frame stores that count in the slot-shaped byte instead of a quick
    /// slot (Arrow Shower); null for every other ability.
    /// </param>
    /// <param name="Extra">
    /// Second ability frame of an activation that opens two abilities at once (the Biochemical
    /// skills). It is stamped and sent right after the primary frame, and it carries its own ability
    /// id: the two frames of such a skill name different abilities, so the companion is built with
    /// <see cref="BuffId"/> of its own rather than the skill's. Null for every single-ability skill.
    /// </param>
    private sealed record CapturedSkillEffectFrame(
        byte[] Template,
        byte Slot,
        byte BuffId,
        bool ClosedOnReplace = false,
        int[]? VolleyCounts = null,
        CapturedSkillEffectFrame? Extra = null);

    private static readonly float[] StealthDetectionMeters = [11f, 10f, 9f, 8f, 6f, 3f];

    private static readonly Dictionary<int, CapturedSkillEffectFrame> CapturedSkillEffectFrames = new()
    {
        // Sprint uses the 9511 local shape (#1099), with the actual slot and level.
        [2] = new(Convert.FromHexString("A2000101800B4040040F000000A0410000C040"), Slot: 4, BuffId: 15, ClosedOnReplace: true),
        [5] = new(Convert.FromHexString("A2000100000B40400E1000"), Slot: 14, BuffId: 16),
        [8] = new(Convert.FromHexString("A2000100000B40400D1100"), Slot: 13, BuffId: 17),
        [11] = new(Convert.FromHexString("A2000100801B40400506030000004041"), Slot: 5, BuffId: 6, ClosedOnReplace: true),
        // Guardian session (retail capture log-2026-10-14.txt, quick slots 4/5/6/7/13): Battlefield
        // Heal, Achilles Heel and Arrow Shower are the only guardian slots the retail server answers
        // with a packet162 frame, and none of them is replaced on the next activation. Shockwave
        // ships no frame at all (its cast effect plays locally once the packet160 ack arrives) and
        // Healing Beacon resolves through the packet152/185 placement path exactly like Trap.
        // Battlefield Heal ships the shortest frame of the family: `A2 00 <flags> 40 40 <slot>
        // <ability> 00` (11 bytes), nothing after the ability byte because the heal amount lives in
        // the client tables (game_text `tips_abilities_Battlefield_Heal_modeN` = 600..2000). An
        // earlier revision stored a 12th byte by mistake; the frame is a delta block whose field
        // count has to match the flags word, so the client dropped the whole frame and the ability
        // never opened - the heal animation played (local cast effect) but nothing was ever healed.
        [0] = new(Convert.FromHexString("A2000100000B4040040000"), Slot: 4, BuffId: 0),
        [6] = new(Convert.FromHexString("A2000100000B40400D0D00"), Slot: 13, BuffId: 13),
        // Arrow Shower packs the volley size where the other frames carry the quick slot - the retail
        // frame ships 02 on quick slot 6 and the shipped game_text agrees (`tips_abilities_
        // Arrow_Shower_modeN` = 箭矢数 2/3/4/5/6 for modes 1-5, 9 for mode 6) - so the frame is not
        // slot-rewritten and the client instead fires the volley the invested level buys. The client
        // shoots those arrows itself (one packet106 action pose per arrow, which the server relays as
        // packet113), so this byte is what makes the count follow the skill level.
        [9] = new(
            Convert.FromHexString("A200010000134040020300"),
            Slot: 6,
            BuffId: 3,
            VolleyCounts: [2, 3, 4, 5, 6, 9]),
        // Heavy session (retail capture log-2026-10-14.txt, quick slots 4/5): Shield and Haste are
        // self-buffs, so the retail server answers a press with the packet160 acknowledgement and one
        // packet162 ability frame and nothing else. The capture presses Shield (quick slot 4) and
        // then Haste (quick slot 5) without ever receiving a packet155, so neither ability is
        // replaced by the next activation, and neither is a placement, so no packet152/185 is
        // involved either.
        // Shield ships the shortest parameter list of the family: `A2 00 <flags> 40 40 <slot>
        // <ability> 00 <float>`, where the single float is the 10 second duration every mode shares
        // (`tips_abilities_Shield_mode1..6` differ only in the 600..2000 absorbed points, the
        // duration word is constant), and the absorbed points stay in the client tables.
        [1] = new(Convert.FromHexString("A2000100800B404004080000002041"), Slot: 4, BuffId: 8),
        // Biochemical session (retail capture log-2026-10-14.txt, quick slots 4/5/13): every
        // Biochemical activation answers the press with TWO packet162 frames instead of one, so each
        // entry carries the second one as Extra and the senders push them in the captured order. The
        // capture (and the shipped client text) names them by the display the character equipment
        // block carries - `id_datalist_shengmingchuandao_01` = 生命抽取 (skill 38, quick slot 4),
        // `id_datalist_guojifanying_01` = 生命传导 (skill 42, quick slot 5) and
        // `id_datalist_shengmingchouqu_01` = 瘟疫传播 (skill 39, quick slot 13) - which is why the
        // resource names below read one skill off from the Chinese labels.
        //   quick slot 13 / skill 39 (suckblood): ability 72 (`buff/72.lua` = suckBlood.tga) then
        //   ability 63 (`buff/63.lua` = cross_first), both slot-shaped frames of the Trap family.
        //   quick slot 4 / skill 38 (conduction): a 20 byte frame that keeps its ability id at offset
        //   10 (61, the skill's own buff id) and trails a zero float plus the u16 1890 = 90% of the
        //   capture character's 2100 HP, then the 14 byte frame of ability 60 (`buff/60.lua` =
        //   biochemistry_effect_transmission1 + cureQuantityIncrement.tga, 10s).
        //   quick slot 5 / skill 42 (overreaction): ability 67 (`buff/67.lua` = overdraft.tga) then
        //   ability 68 (`buff/68.lua` = overreaction.tga + biochemistry_effect_excite1), each with an
        //   8s parameter.
        // None of the three is replaced by the next activation (the whole capture receives no
        // packet155) and none is a placement, so the packet152/185 path is not involved either. The
        // recorded Slot / BuffId only have to differ from the bytes the frames really store to keep
        // them verbatim (the rewrite fires only when the byte matches): slot 13 rewrites 0D to the
        // same 0D, and the frames of skills 38/42 store 00 where the other families store the slot.
        // Retail also ends the second ability of skill 42 with packet163 about a second later
        // (`A3 00 01 00 80 03 40 40 44 00 00 00 00 00`, the very same body with the parameter
        // zeroed); the client already runs the 8s the frame parameter gives it, so packet163 is not
        // replayed yet.
        [38] = new(
            Convert.FromHexString("A20001104203404000003D000000000062070000"),
            Slot: 4,
            BuffId: 61,
            Extra: new(Convert.FromHexString("A2000100800340403C0000002041"), Slot: 4, BuffId: 60)),
        [39] = new(
            Convert.FromHexString("A2000100000B40400D4800"),
            Slot: 13,
            BuffId: 72,
            Extra: new(Convert.FromHexString("A2000100000B40400D3F00"), Slot: 13, BuffId: 63)),
    };

    /// <summary>
    /// Builds the packet162 ability frames an activation opens for a skill, or null when the skill
    /// has no captured frame (placed abilities such as Trap and the guardian Shockwave, whose cast
    /// effect the client plays locally). Almost every skill opens exactly one ability, but the
    /// Biochemical ones answer a single press with two frames, which is what
    /// <see cref="CapturedSkillEffectFrame.Extra"/> carries; the companion is stamped and sent right
    /// after the primary frame, in the captured order.
    /// </summary>
    private static byte[][]? BuildSkillEffectFrames(int skillId, byte slot, int buffId, int level)
    {
        if (!CapturedSkillEffectFrames.TryGetValue(skillId, out var captured))
        {
            return null;
        }

        var primary = BuildSkillEffectFrame(captured, slot, buffId, level);
        if (primary is null)
        {
            return null;
        }

        if (captured.Extra is null)
        {
            return [primary];
        }

        // The companion frame names its own ability, so it is built with that id instead of the
        // skill's: feeding it the skill's buff id would rewrite the byte that names the second
        // ability.
        var extra = BuildSkillEffectFrame(captured.Extra, slot, captured.Extra.BuffId, level);
        return extra is null ? [primary] : [primary, extra];
    }

    /// <summary>
    /// Builds one packet162 ability frame. Everything is replayed verbatim, exactly like the retail
    /// frames: after the flags word and the uid pair the frame carries the ability parameter byte,
    /// the ability id and, for the abilities that ship parameters, the parameter floats (Stealth
    /// carries 20.0s of invisibility and a 6m detection radius). The parameter / ability bytes are
    /// only rewritten when the captured frame actually stores them, so a frame that packs the ability
    /// id in the slot-shaped byte (Deadly Sprint ships 06, the spurt ability, on quick slot 5) is not
    /// corrupted by a blind slot write. The identity bytes are left as captured: the senders stamp
    /// them, because the uid they need differs between the caster and every other room client.
    /// </summary>
    private static byte[]? BuildSkillEffectFrame(CapturedSkillEffectFrame captured, byte slot, int buffId, int level)
    {
        if (captured.Template.Length <= GameSkillEffectOpenSlotOffset)
        {
            return null;
        }

        var frame = (byte[])captured.Template.Clone();
        if (captured.VolleyCounts is { Length: > 0 } volleyCounts)
        {
            // Arrow Shower: the byte carries the volley size the invested level buys, so the retail
            // frame's constant 2 (mode 1) is replaced by the captured table.
            frame[GameSkillEffectOpenSlotOffset] = (byte)ResolveSkillVolleyCount(volleyCounts, level);
        }
        else if (frame[GameSkillEffectOpenSlotOffset] == captured.Slot)
        {
            frame[GameSkillEffectOpenSlotOffset] = slot;
        }

        if (captured.BuffId == 6) frame[10] = (byte)Math.Clamp(level, 1, 6);
        if (captured.BuffId == 15) BitConverter.GetBytes(StealthDetectionMeters[Math.Clamp(level, 1, 6) - 1]).CopyTo(frame, 15);

        var abilityOffset = GameSkillEffectOpenSlotOffset + 1;
        if (buffId is > 0 and <= byte.MaxValue && frame[abilityOffset] == captured.BuffId)
        {
            frame[abilityOffset] = (byte)buffId;
        }

        return frame;
    }

    private static readonly float[] HasteSeconds = [3f, 4f, 5f, 6f, 7f, 10f];

    internal Task SendProfessionHasteAsync(byte casterUid, byte targetUid, byte slot, int level, bool localCaster)
    {
        // The owner receives a slotted activation. Observers receive 9511 #460–462.
        using var writer = new PacketWriter();
        writer.WriteRaw(localCaster ? [0xA2, 0, 1, 1, 0x80, 0x0B] : new byte[] { 0xA2, 0, 1, 1, 0x80, 0x03 });
        writer.WriteByte(casterUid);
        writer.WriteByte(targetUid);
        if (localCaster) writer.WriteByte(slot);
        writer.WriteByte(9);
        writer.WriteByte(0);
        writer.WriteFloat(HasteSeconds[Math.Clamp(level, 1, HasteSeconds.Length) - 1]);
        writer.WriteFloat(5f);
        return SendPacketAsync(writer);
    }

    internal async Task SendProfessionOverreactionAsync(byte uid, PracticeRoomManager.GameActorVitals vitals, bool active)
    {
        if (active) await SendTimedEffectAsync(162, 67, 8f);
        else await SendTimedEffectAsync(163, 68, 0f);

        // 9511 #3586 and #5632: ability 73 holds u16 max HP, duration, speed, i32 current HP.
        using (var writer = new PacketWriter())
        {
            writer.WriteRaw([0xA2, 0, 1, 0x11, 0xC0, 3, uid, uid, 73, 0]);
            writer.WriteShort(unchecked((short)Math.Clamp(vitals.MaxHealth, 0, ushort.MaxValue)));
            writer.WriteShort(0);
            writer.WriteFloat(active ? 8f : 0f);
            writer.WriteFloat(active ? 7f : 4.4f);
            writer.WriteInt(vitals.Health);
            await SendPacketAsync(writer);
        }
        if (active) await SendTimedEffectAsync(162, 68, 8f);
        await SendGameActorVitalsAsync(uid, vitals);

        Task SendTimedEffectAsync(short opcode, byte ability, float seconds)
        {
            using var writer = new PacketWriter();
            writer.WriteShort(opcode);
            writer.WriteRaw([1, 0, 0x80, 3, uid, uid, ability, 0]);
            writer.WriteFloat(seconds);
            return SendPacketAsync(writer);
        }
    }

    private byte[][]? BuildRuntimeSkillEffectFrames(int skillId, byte slot, int buffId, int level, byte actorUid)
    {
        var frames = BuildSkillEffectFrames(skillId, slot, buffId, level);
        if (skillId == 38 && frames is { Length: > 0 } && _currentGameRoom is { } room &&
            _practiceRoomManager.TryGetGameActorVitals(room.RoomId, actorUid, out var vitals))
        {
            // Ability 61 carries the caster's remaining HP, at offset 16 in the 20-byte frame.
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(frames[0].AsSpan(16), vitals.Health);
        }
        return frames;
    }

    internal async Task<bool> SendPacket162SkillEffectOpenAsync(
        int skillId,
        byte slot,
        int buffId,
        int level,
        string trigger)
    {
        var frames = BuildRuntimeSkillEffectFrames(skillId, slot, buffId, level, _localGameUid);
        if (frames is null)
        {
            return false;
        }

        foreach (var frame in frames)
        {
            // Every in-game packet (160/155/185/...) carries the actor uid right after its opcode, and
            // the captured frames still hold the retail player's uid (0x40 in the capture session) in
            // BOTH identity bytes. Leaving them in place makes the client drop the frame as another
            // player's effect, so the ability never opens locally: the quick slot plays its wind-up,
            // but no aura, no invisibility and no movement buff is ever applied.
            if (SkillEffectUid != SkillEffectUidMode.None &&
                frame.Length > GameSkillEffectOpenTargetUidOffset)
            {
                if (SkillEffectUid != SkillEffectUidMode.Target)
                {
                    frame[GameSkillEffectOpenCasterUidOffset] = _localGameUid;
                }

                if (SkillEffectUid != SkillEffectUidMode.Actor)
                {
                    frame[GameSkillEffectOpenTargetUidOffset] = _localGameUid;
                }
            }

            using var writer = new PacketWriter();
            writer.WriteRaw(frame);

            Log.Debug(
                "Channel packet162 -> {Remote}: skill effect open skillId={SkillId} slot={Slot} level={Level} trigger={Trigger} uidMode={UidMode} hex={Hex}",
                _remoteLabel,
                skillId,
                slot,
                level,
                trigger,
                SkillEffectUid,
                Convert.ToHexString(frame));
            await SendPacketAsync(writer);
        }

        return true;
    }

    /// <summary>
    /// Relays the packet162 ability frame to another room client. The frame is what turns the ability
    /// on for whoever reads it, so it has to be anchored on the CASTER: both identity bytes carry the
    /// caster's in-game uid, exactly like the captured self-frames do. Stamping the receiver's own
    /// uid would apply the aura/invisibility to the wrong player, which is why the relay needs its
    /// own sender instead of reusing the local one.
    /// </summary>
    internal async Task<bool> SendPacket162RemoteSkillEffectOpenAsync(
        int skillId,
        byte actorUid,
        byte slot,
        int buffId,
        int level,
        string trigger)
    {
        var frames = BuildRuntimeSkillEffectFrames(skillId, slot, buffId, level, actorUid);
        if (frames is null)
        {
            return false;
        }

        foreach (var frame in frames)
        {
            if (frame.Length > GameSkillEffectOpenTargetUidOffset)
            {
                frame[GameSkillEffectOpenCasterUidOffset] = actorUid;
                frame[GameSkillEffectOpenTargetUidOffset] = actorUid;
            }

            using var writer = new PacketWriter();
            writer.WriteRaw(frame);

            Log.Debug(
                "Channel packet162 -> {Remote}: remote skill effect open actorUid={ActorUid} skillId={SkillId} slot={Slot} level={Level} trigger={Trigger} hex={Hex}",
                _remoteLabel,
                actorUid,
                skillId,
                slot,
                level,
                trigger,
                Convert.ToHexString(frame));
            await SendPacketAsync(writer);
        }

        return true;
    }

    /// <summary>
    /// Picks the volley size the captured Arrow Shower table buys for the invested level, clamped to
    /// the captured range (an unlearned skill fires the mode-1 volley, exactly like the retail frame
    /// that ships 2 arrows).
    /// </summary>
    private static int ResolveSkillVolleyCount(int[] counts, int level)
    {
        return counts[Math.Clamp(level, 1, counts.Length) - 1];
    }
    /// <summary>
    /// Picks the value the invested level buys from a per-level table (index 0 = level 1), clamped
    /// to the table, so an unlearned skill resolves the mode-1 value exactly like the retail frames.
    /// </summary>
    private static int ResolveSkillLevelValue(int[] values, int level)
    {
        return values[Math.Clamp(level, 1, values.Length) - 1];
    }

    /// <summary>
    /// Applies what a quick-slot activation really does on the server. Packet 160/162 only make the
    /// client play the animation: the health bars every client renders come from the health the
    /// server publishes (packet 184), so the guardian heals and the Shockwave push have to be
    /// resolved here exactly like the shooting path resolves its damage. Without this the ability
    /// opened on the client - aura, icon and animation - but nothing ever changed on the bars.
    /// </summary>
    private async Task ApplyGameSkillActivationEffectAsync(
        PracticeRoomManager.PracticeRoomSession? room,
        int skillId,
        byte slot,
        int skillLevel,
        string trigger)
    {
        if (room is null)
        {
            return;
        }

        switch (skillId)
        {
            case GuardianBattlefieldHealSkillId:
            {
                var amount = ResolveSkillLevelValue(GuardianBattlefieldHealAmounts, skillLevel);
                var result = await _practiceRoomManager.HealGamePlayersAsync(
                    room.RoomId,
                    _localGameUid,
                    amount,
                    GuardianBattlefieldHealRadius,
                    includeSelf: true,
                    trigger);

                Log.Information(
                    "Channel skill effect -> {Remote}: trigger={Trigger} skillId={SkillId} level={Level} battlefield-heal amount={Amount} radius={Radius} applied={Applied} healCount={HealCount} broadcastCount={BroadcastCount} reason={Reason}",
                    _remoteLabel,
                    trigger,
                    skillId,
                    skillLevel,
                    amount,
                    GuardianBattlefieldHealRadius,
                    result.Applied,
                    result.HealCount,
                    result.BroadcastCount,
                    result.Reason);
                break;
            }

            case GuardianShockwaveSkillId:
            {
                var result = await _practiceRoomManager.KnockbackGamePlayersInRadiusAsync(
                    room.RoomId,
                    _localGameUid,
                    GuardianShockwaveRadius,
                    GuardianShockwaveKnockbackDistance,
                    GuardianShockwaveKnockbackLift,
                    slot,
                    GuardianShockwaveReactionAbilityId,
                    trigger);
                if (result.Applied && result.VictimUids.Length > 0)
                {
                    ScheduleShockwaveReactionClose(result.VictimUids, trigger);
                }

                Log.Information(
                    "Channel skill effect -> {Remote}: trigger={Trigger} skillId={SkillId} level={Level} shockwave radius={Radius} applied={Applied} hitCount={HitCount} broadcastCount={BroadcastCount} reason={Reason}",
                    _remoteLabel,
                    trigger,
                    skillId,
                    skillLevel,
                    GuardianShockwaveRadius,
                    result.Applied,
                    result.HitCount,
                    result.BroadcastCount,
                    result.Reason);
                break;
            }
        }
    }

    /// <summary>
    /// Decodes the landing position of a placed ability from the packet152 payload
    /// (`&lt;01&gt; &lt;slot&gt; &lt;x raw&gt; &lt;y raw&gt; &lt;z raw&gt; ...`). The raw shorts use the same 256-per-metre scale
    /// as the movement position and the shoot origin, so the device can be resolved against the
    /// server side player positions when its pulses are applied.
    /// </summary>
    private static (float X, float Y, float Z)? ResolveGameSkillCastWorldPosition(byte[] payload)
    {
        const int positionOffset = 2;
        if (payload.Length < positionOffset + (3 * sizeof(short)))
        {
            return null;
        }

        var x = BitConverter.ToInt16(payload, positionOffset) / MovementRawCoordinateScale;
        var y = BitConverter.ToInt16(payload, positionOffset + sizeof(short)) / MovementRawCoordinateScale;
        var z = BitConverter.ToInt16(payload, positionOffset + (2 * sizeof(short))) / MovementRawCoordinateScale;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            return null;
        }

        return (x, y, z);
    }

    /// <summary>
    /// Starts the pulse loop of a placed Healing Beacon: every two seconds it heals the teammates
    /// (the owner included, since the device heals whoever fights next to it) around the landing
    /// position for the per-pulse amount the invested level buys, until the level's total heal is
    /// spent. Every device owns its loop, so placing a second beacon does not end the first one;
    /// the loops end with the match (see StopHealingBeaconLoops).
    /// </summary>
    private void StartHealingBeaconLoop(
        int skillId,
        int skillLevel,
        PlacedProfessionDevice device,
        string trigger)
    {
        var cts = new CancellationTokenSource();
        lock (_healingBeaconLoops)
        {
            _healingBeaconLoops.Add(cts);
        }

        _ = RunHealingBeaconLoopAsync(skillId, skillLevel, device, trigger, cts);
    }

    private void StopHealingBeaconLoops()
    {
        CancellationTokenSource[] loops;
        lock (_healingBeaconLoops)
        {
            loops = _healingBeaconLoops.ToArray();
        }

        // Each loop disposes its own cancellation source when it observes the cancellation.
        foreach (var loop in loops)
        {
            loop.Cancel();
        }
    }

    private async Task RunHealingBeaconLoopAsync(
        int skillId,
        int skillLevel,
        PlacedProfessionDevice device,
        string trigger,
        CancellationTokenSource cts)
    {
        var roomId = _currentGameRoom?.RoomId ?? 0;
        var cancellationToken = cts.Token;
        try
        {
            var perPulse = ResolveSkillLevelValue(GuardianHealingBeaconPulseAmounts, skillLevel);
            var remaining = ResolveSkillLevelValue(GuardianHealingBeaconTotals, skillLevel);
            var pulses = 0;
            await Task.WhenAll(Task.Delay(GuardianHealingBeaconPulseInterval, cancellationToken), device.WaitForLandingAsync(cancellationToken));
            while (!cancellationToken.IsCancellationRequested &&
                   remaining > 0 &&
                   pulses < GuardianHealingBeaconMaxPulses)
            {
                if (_clientDisconnected ||
                    _state != ChannelState.InGame ||
                    _currentGameRoom is not { } room ||
                    room.RoomId != roomId)
                {
                    break;
                }

                pulses++;
                var amount = Math.Min(perPulse, remaining);
                var position = device.Position;
                var result = await _practiceRoomManager.HealGamePlayersAroundAsync(
                    roomId,
                    _localGameUid,
                    (position.X, position.Y, position.Z),
                    amount,
                    GuardianHealingBeaconRadius,
                    includeSelf: true,
                    $"{trigger}-beacon-pulse", recoveryBuff: 1);

                Log.Information(
                    "Channel skill effect -> {Remote}: trigger={Trigger} skillId={SkillId} level={Level} beacon-pulse pulse={Pulse} amount={Amount} radius={Radius} applied={Applied} healCount={HealCount} broadcastCount={BroadcastCount} remaining={Remaining} reason={Reason}",
                    _remoteLabel,
                    trigger,
                    skillId,
                    skillLevel,
                    pulses,
                    amount,
                    GuardianHealingBeaconRadius,
                    result.Applied,
                    result.HealCount,
                    result.BroadcastCount,
                    remaining,
                    result.Reason);

                if (result.Applied)
                {
                    // Only a pulse that really healed somebody spends the level's total heal; a
                    // beacon pulsing at nobody keeps its budget for the next pulse.
                    remaining -= amount;
                }

                await Task.Delay(GuardianHealingBeaconPulseInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(
                ex,
                "Channel skill effect -> {Remote}: beacon pulse loop failed trigger={Trigger} skillId={SkillId}",
                _remoteLabel,
                trigger,
                skillId);
        }
        finally
        {
            lock (_healingBeaconLoops)
            {
                if (_healingBeaconLoops.Remove(cts))
                {
                    cts.Dispose();
                }
            }
        }
    }

    internal async Task SendGameDamageHitAsync(PracticeRoomManager.GameDamageAction damage)
    {
        await SendGameDamagePacketAsync(damage);
        if (damage.KillScore is { } score) await SendPacket165TeamScoreAsync(score.Teams);
        if (damage.KillScore is { Revenge: true } && damage.AttackerUid == _localGameUid)
            await SendPacket189RevengeAsync(damage.VictimUid);
    }

    private Task SendGameDamagePacketAsync(PracticeRoomManager.GameDamageAction damage)
    {
        if (damage.Explosion is { } blast) return SendWeaponExplosionImpactAsync(damage, blast);
        if (damage.DirectImpact is { } direct) return SendPacket121DirectWeaponImpactAsync(damage, direct);
        if (damage.WeaponHit is { } weapon)
        {
            Log.Information(
                "Channel weapon hit -> {Remote}: attackerUid={AttackerUid} victimUid={VictimUid} slot={Slot} projectile={Projectile} health={Health} killed={Killed}",
                _remoteLabel, damage.AttackerUid, damage.VictimUid, weapon.Shot.SlotOneBased,
                weapon.Projectile, damage.VictimHealth, damage.Killed);
            return weapon.Projectile
                ? SendPacket121WeaponImpactAsync(damage, weapon.Shot)
                : SendPacket113RemoteShootAsync(weapon.Shot, damage, weapon.PlayShot);
        }
        using var writer = new PacketWriter();

        writer.WriteShort(GameRemoteDamageHitPacketId);
        WriteGameObjectDeltaFlags(writer, GameRemoteDamageHitObjectDeltaFlags |
            (damage.KillScore.HasValue ? 0x00001E00 : 0)); // 184: kills/deaths 9/10, streak/best 11/12.
        writer.WriteByte(damage.AttackerUid);
        writer.WriteByte(damage.VictimUid);
        if (damage.KillScore is { } score)
        {
            WriteGameKillScore(writer, score);
            WriteGameKillStreak(writer, score);
        }
        writer.WriteInt(damage.VictimHealth);

        if (damage.Killed)
        {
            Log.Information(
                "Channel packet184 -> {Remote}: fatal-hit attackerUid={AttackerUid} victimUid={VictimUid} damage={Damage} health={Health}/{MaxHealth}",
                _remoteLabel,
                damage.AttackerUid,
                damage.VictimUid,
                damage.Damage,
                damage.VictimHealth,
                damage.VictimMaxHealth);
        }
        else
        {
            Log.Information(
                "Channel packet184 -> {Remote}: damage-hit attackerUid={AttackerUid} victimUid={VictimUid} damage={Damage} health={Health}/{MaxHealth}",
                _remoteLabel,
                damage.AttackerUid,
                damage.VictimUid,
                damage.Damage,
                damage.VictimHealth,
                damage.VictimMaxHealth);
        }

        return SendPacketAsync(writer);
    }

    private Task SendPacket121DirectWeaponImpactAsync(PracticeRoomManager.GameDamageAction damage,
        PracticeRoomManager.GameDirectWeaponImpact impact)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(121);
        // 9511 capture: SC121 00 10 7e 0f, 28 bytes through the remaining HP field.
        WriteGameObjectDeltaFlags(writer, 0x00107E0F);
        writer.WriteByte(damage.AttackerUid);
        writer.WriteByte(damage.VictimUid);
        writer.WriteByte(impact.Slot);
        writer.WriteByte(0);
        writer.WriteShort(ToGameShieldWord(impact.Shield));
        writer.WriteShort(GameScoreShort(impact.AttackerScore.Kills));
        writer.WriteShort(GameScoreShort(impact.VictimDeaths));
        writer.WriteShort(GameScoreShort(impact.AttackerScore.Streak));
        writer.WriteShort(GameScoreShort(impact.AttackerScore.BestStreak));
        writer.WriteInt(impact.AttackerDamageDealt);
        writer.WriteInt(damage.VictimHealth);
        return SendPacketAsync(writer);
    }

    private Task SendPacket121WeaponImpactAsync(PracticeRoomManager.GameDamageAction damage,
        PracticeRoomManager.GameShootAction shot)
    {
        // A projectile can land after its owner switches weapons. The impact parser resolves
        // the original slot directly and does not launch another projectile or switch guns.
        using var writer = new PacketWriter();
        writer.WriteShort(121);
        WriteGameObjectDeltaFlags(writer, GameObjectDeltaActorUidFlag | GameObjectDeltaTargetUidFlag |
            GameObjectDeltaWeaponSlotFlag | GameObjectDeltaWeaponVictimHealthFlag |
            GameObjectDeltaOriginFlag | GameObjectDeltaVectorFlag |
            (damage.KillScore.HasValue ? 0x00003C00 : 0)); // 121: kills/deaths 10/11, streak/best 12/13.
        writer.WriteByte(damage.AttackerUid);
        writer.WriteByte(damage.VictimUid);
        writer.WriteByte(shot.SlotOneBased);
        if (damage.KillScore is { } score)
        {
            WriteGameKillScore(writer, score);
            WriteGameKillStreak(writer, score);
        }
        writer.WriteInt(damage.VictimHealth);
        WriteCompressedVector3Raw(writer, shot.OriginXRaw, shot.OriginYRaw, shot.OriginZRaw);
        var vector = ResolveRemoteShootVector(shot);
        WriteCompressedVector3(writer, vector.X, vector.Y, vector.Z);
        return SendPacketAsync(writer);
    }

    /// <summary>Packet 158 synchronizes health and shield without invoking the hit reaction.</summary>
    internal Task SendGameActorVitalsAsync(byte uid, PracticeRoomManager.GameActorVitals vitals) =>
        SendPayloadAsync(BuildGameActorVitalsPayload(uid, vitals), encrypt: true);

    private static byte[] BuildGameActorVitalsPayload(byte uid, PracticeRoomManager.GameActorVitals vitals)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(158);
        writer.WriteByte(uid);
        writer.WriteByte(0);
        writer.WriteInt(vitals.MaxHealth);
        writer.WriteInt(vitals.Health);
        // Capture #1224 has 4c 02 | 06 02 after a 0x024c shield was partially consumed.
        writer.WriteShort(ToGameShieldWord(vitals.MaxShield));
        writer.WriteShort(ToGameShieldWord(vitals.Shield));
        return writer.ToBuffer();
    }

    internal Task SendProfessionShieldEffectAsync(byte casterUid, byte targetUid, float seconds)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(162);
        WriteGameObjectDeltaFlags(writer, 0x01008003);
        writer.WriteByte(casterUid);
        writer.WriteByte(targetUid);
        writer.WriteByte(8);
        writer.WriteByte(0);
        writer.WriteFloat(seconds);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket162RemoteKnockbackAsync(
        PracticeRoomManager.GameDamageAction damage,
        PracticeRoomManager.GameKnockbackAction knockback)
    {
        return SendPacket162RemoteKnockbackAsync(
            damage.AttackerUid,
            damage.VictimUid,
            knockback,
            "damage-knockback");
    }

    /// <summary>
    /// Packet 162 knockback frame (the delta family sibling of the ability frame): the victim uid
    /// pair plus the ability subtype and the push vector. Subtype 4 is the shock ability, so the
    /// pushed client plays the shock reaction.
    /// </summary>
    internal Task SendPacket162RemoteKnockbackAsync(
        byte attackerUid,
        byte victimUid,
        PracticeRoomManager.GameKnockbackAction knockback,
        string trigger)
    {
        using var writer = new PacketWriter();

        writer.WriteShort(GameRemoteBuffOpenPacketId);
        WriteGameObjectDeltaFlags(writer, GameRemoteKnockbackObjectDeltaFlags);
        writer.WriteByte(attackerUid);
        writer.WriteByte(victimUid);
        writer.WriteShort(knockback.BuffType);
        WriteCompressedVector3(writer, knockback.X, knockback.Y, knockback.Z);

        Log.Information(
            "Channel packet162 -> {Remote}: knockback attackerUid={AttackerUid} victimUid={VictimUid} buffType={BuffType} vector={Vector} trigger={Trigger}",
            _remoteLabel,
            attackerUid,
            victimUid,
            knockback.BuffType,
            FormatGameVector3(knockback.X, knockback.Y, knockback.Z),
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Packet 162 ability-open frame addressed to another player: `<flags> <actor uid> <target uid>
    /// <parameter> <ability> 00`. It is the exact shape of the retail Battlefield Heal frame (11
    /// bytes, flags 0x0B000001 = actor uid + target uid + action + subtype), the only ability-open
    /// family this client is known to apply, so it is what publishes the Shockwave reaction: the
    /// pushed client opens ability 4 (`AvatarStar_cache/buff/4.lua` = `s_shock_receive`, the receive
    /// effect the client plays when it is thrown back) while the rest of the room sees the same
    /// reaction on the victim. The parameter byte is the quick slot the cast came from, exactly like
    /// the captured Battlefield Heal frame carries its slot in that position.
    /// </summary>
    internal Task SendPacket162RemoteAbilityOpenAsync(
        byte actorUid,
        byte targetUid,
        byte parameter,
        byte abilityId,
        string trigger)
    {
        using var writer = new PacketWriter();

        writer.WriteShort(GameRemoteBuffOpenPacketId);
        WriteGameObjectDeltaFlags(writer, GameRemoteAbilityOpenObjectDeltaFlags);
        writer.WriteByte(actorUid);
        writer.WriteByte(targetUid);
        writer.WriteByte(parameter);
        writer.WriteByte(abilityId);
        writer.WriteByte(0);

        Log.Information(
            "Channel packet162 -> {Remote}: remote ability open actorUid={ActorUid} targetUid={TargetUid} parameter={Parameter} abilityId={AbilityId} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            targetUid,
            parameter,
            abilityId,
            trigger);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket114GameActionScalarAckAsync(int rawValue, string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(114);
        writer.WriteInt(rawValue);

        Log.Verbose(
            "Channel packet114 -> {Remote}: action scalar ack raw=0x{RawValue:X8} scalar={Scalar} trigger={Trigger}",
            _remoteLabel,
            rawValue,
            BitConverter.Int32BitsToSingle(rawValue),
            trigger);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket175GameReloadReadyAsync(byte slotOneBased, string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(175);
        writer.WriteByte(slotOneBased);

        Log.Verbose(
            "Channel packet175 -> {Remote}: reload-ready slot={Slot} trigger={Trigger}",
            _remoteLabel,
            slotOneBased,
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// boss 图的 156 回包：packet157（short + int32 0，官方 `9d00 00000000`）+ 一条 packet112。
    /// 练习房没有这两条，所以只在 boss 房间发。
    /// </summary>
    private async Task SendBossOverlayInfoAsync(string trigger)
    {
        using (var writer = new PacketWriter())
        {
            writer.WriteShort(157);
            writer.WriteInt(0);
            await SendPacketAsync(writer);
        }

        var payload = BossCombatCatalog.GameInitPlayerStatePacket(_localGameUid);
        if (payload.Length > 0)
        {
            await SendPayloadAsync(payload, encrypt: true);
        }

        Log.Information(
            "Channel packet157 -> {Remote}: boss overlay info + player state bytes={Bytes} uid={Uid} trigger={Trigger}",
            _remoteLabel,
            payload.Length,
            _localGameUid,
            trigger);
    }

    private Task SendPacket194GameInfoOverlayShowAckAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(194);

        Log.Verbose(
            "Channel packet194 -> {Remote}: game-info overlay show ack",
            _remoteLabel);
        return SendPacketAsync(writer);
    }

    private Task SendPacket106GameInitAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        var member = GetLocalGameMember(room);
        var playerState = GetLocalPlayerState(room);
        var character = playerState?.Character;
        var career = (byte)(character?.Occupation ?? member?.Career ?? 0);
        var loadoutSource = playerState?.GetGameLoadoutSource() ?? "empty";
        var loadoutItems = playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        // Skills travel inside the character equipment block (packet103); the hotbar groups stay weapon-only.
        var loadoutGroups = BuildGameLoadoutGroups(
            loadoutItems.Where(IsSupportedGameEquipmentItem).ToArray());
        var playerHealth = ResolveLocalRuntimeMaxHealth(room);
        var teamId = ResolveGameTeamId(member);
        var packet106HeaderByte = UseLegacyHotbarBootstrapSequence ? career : teamId;
        var gamePlayers = ResolveGamePlayersForPacket(room);

        writer.WriteShort(106);
        writer.WriteByte(_localGameUid);
        writer.WriteByte(packet106HeaderByte);
        writer.WriteByte(0);
        writer.WriteByte(room.GameType);
        var playerEntryCount = UseLegacyMinimalPacket106PlayerList ? 0 : gamePlayers.Count;
        var packet106PlayerHealth = UseLegacyMinimalPacket106PlayerList ? 0 : playerHealth;
        var packet106EquipmentBlockCount = UseLegacyMinimalPacket106PlayerList ? 0 : CountGamePlayerEquipmentEntries(gamePlayers);
        if (UseLegacyMinimalPacket106PlayerList)
        {
            writer.WriteByte(GamePlayerListTerminator);
        }
        else
        {
            WriteGamePlayerList(writer, room, gamePlayers);
        }

        _knownGamePlayerUids.Clear();
        foreach (var player in gamePlayers)
        {
            _knownGamePlayerUids.Add(player.Uid);
        }

        _knownGamePlayerUids.Add(_localGameUid);

        writer.WriteByte(0);
        writer.WriteInt(0);
        writer.WriteByte(1);
        writer.WriteShort(0);
        writer.WriteShort(0);
        writer.WriteShort(0);
        WriteGameLoadoutGroups(writer, loadoutGroups);

        Log.Information(
            "Channel packet106 -> {Remote}: localUid={LocalUid} teamId={TeamId} career={Career} headerByte={HeaderByte} gameType={GameType} playerEntries={PlayerEntries} playerHealthField={PlayerHealthField} playerTail={PlayerTail} equipmentBlockCount={EquipmentBlockCount} loadoutCount={LoadoutCount} loadoutGroups={LoadoutGroups} loadoutSource={LoadoutSource} backpackStats=True loadout={Loadout}",
            _remoteLabel,
            _localGameUid,
            teamId,
            career,
            packet106HeaderByte,
            room.GameType,
            playerEntryCount,
            packet106PlayerHealth,
            UseLegacyMinimalPacket106PlayerList ? "legacy-empty" : FormatGamePlayerTailSummary(),
            packet106EquipmentBlockCount,
            loadoutItems.Count,
            FormatGameLoadoutGroupCounts(loadoutGroups),
            loadoutSource,
            FormatGameLoadoutSummary(loadoutItems));

        return SendPacketAsync(writer);
    }

    private async Task SendLocalPlayerEnteredOnceAsync()
    {
        if (_localPlayerEnterPacketSent || _currentGameRoom is null)
        {
            return;
        }

        _localPlayerEnterPacketSent = true;
        var member = GetLocalGameMember(_currentGameRoom);
        var teamId = ResolveGameTeamId(member);
        await SendPacket107GamePlayerEnterAsync(_localGameUid, teamId, "local-player-enter");
        await BroadcastLocalPlayerEnteredOnceAsync("local-player-enter");
    }

    private async Task BroadcastLocalPlayerEnteredOnceAsync(string trigger)
    {
        if (_localPlayerEnterBroadcastSent || _currentGameRoom is null)
        {
            return;
        }

        _localPlayerEnterBroadcastSent = true;
        var member = GetLocalGameMember(_currentGameRoom);
        var teamId = ResolveGameTeamId(member);
        var broadcastCount = await _practiceRoomManager.BroadcastGamePlayerEnteredAsync(
            _currentGameRoom.RoomId,
            this,
            _localGameUid,
            teamId);
        Log.Information(
            "Channel packet107 broadcast from {Remote}: trigger={Trigger} localUid={LocalUid} teamId={TeamId} broadcastCount={BroadcastCount}",
            _remoteLabel,
            trigger,
            _localGameUid,
            teamId,
            broadcastCount);
    }

    internal Task SendPacket107GamePlayerEnterAsync(byte actorUid, byte teamId, string trigger)
    {
        using var writer = new PacketWriter();

        writer.WriteShort(107);
        writer.WriteByte(actorUid);
        writer.WriteByte(teamId);

        Log.Information(
            "Channel packet107 -> {Remote}: uid={Uid} teamId={TeamId} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            teamId,
            trigger);
        _knownGamePlayerUids.Add(actorUid);
        return SendPacketAsync(writer);
    }

    internal Task SendPacket108GamePlayerLeaveAsync(byte actorUid, string trigger)
    {
        using var writer = new PacketWriter();

        writer.WriteShort(108);
        writer.WriteByte(actorUid);

        Log.Information(
            "Channel packet108 -> {Remote}: uid={Uid} trigger={Trigger}",
            _remoteLabel,
            actorUid,
            trigger);
        _knownGamePlayerUids.Remove(actorUid);
        return SendPacketAsync(writer);
    }

    internal async Task SendRemoteGamePlayerEnteredAsync(
        PracticeRoomManager.PracticeRoomSession room,
        long characterId,
        byte actorUid,
        byte teamId,
        string trigger)
    {
        if (_knownGamePlayerUids.Count == 0)
        {
            Log.Information(
                "Channel remote player-enter skipped for {Remote}: uid={Uid} teamId={TeamId} trigger={Trigger} reason=target-game-init-not-sent",
                _remoteLabel,
                actorUid,
                teamId,
                trigger);
            return;
        }

        if (_knownGamePlayerUids.Contains(actorUid))
        {
            Log.Information(
                "Channel remote player-enter skipped for {Remote}: uid={Uid} teamId={TeamId} trigger={Trigger} reason=already-known",
                _remoteLabel,
                actorUid,
                teamId,
                trigger);
            return;
        }

        var member = room.Members.FirstOrDefault(candidate => candidate.CharacterId == characterId);
        var player = CreateGamePacketPlayer(
            room,
            new PracticeRoomManager.GamePlayerSnapshot(
                actorUid,
                characterId,
                member?.CharacterName ?? string.Empty,
                null));

        await SendPacket103GameCharacterCreateAsync(player);
        await SendPacket111GameSpawnAsync(room, player, trigger);
        await SendPacket107GamePlayerEnterAsync(actorUid, teamId, trigger);
        await SendPacket112GameScoreAsync(actorUid, _practiceRoomManager.GetGamePlayerScore(room.RoomId, characterId));
    }

    internal async Task SendRemoteGamePlayerRespawnAsync(
        PracticeRoomManager.PracticeRoomSession room,
        long characterId,
        byte actorUid,
        string trigger,
        bool refreshProfessionPassives = false)
    {
        var member = room.Members.FirstOrDefault(candidate => candidate.CharacterId == characterId);
        var player = CreateGamePacketPlayer(
            room,
            new PracticeRoomManager.GamePlayerSnapshot(
                actorUid,
                characterId,
                member?.CharacterName ?? string.Empty,
                _practiceRoomManager.ListGamePlayers(room.RoomId).FirstOrDefault(p => p.Uid == actorUid).LastPosition));

        _knownGamePlayerUids.Add(actorUid);
        await SendPacket111GameSpawnAsync(room, player, trigger);
        if (refreshProfessionPassives) await SendRespawnProfessionPassivesAsync(player);
    }

    internal async Task SendLocalGamePlayerRespawnAsync(
        PracticeRoomManager.PracticeRoomSession room,
        long characterId,
        string trigger)
    {
        _professionSkillCasts.Clear();
        lock (_explosionLock) _arrowShower = null;
        await CloseOpenSkillAbilitiesAsync(trigger);
        ClearWeaponReloads();
        UpdateLocalGameSpawnPosition(room, overwriteExisting: true, trigger);
        await SendRemoteGamePlayerRespawnAsync(room, characterId, _localGameUid, trigger, refreshProfessionPassives: true);
    }

    private async Task SendRespawnProfessionPassivesAsync(GamePacketPlayer player)
    {
        // 9511 #2004/#2444–2446/#4824/#6847 refresh the learned passive icon after the actor spawns.
        foreach (var item in player.LoadoutItems)
        {
            if (item.ItemType != 1 || item.SkillLevel <= 0 || SkillCatalog.FindSkill(item.SkillId) is not { IsActive: false } skill)
                continue;
            if (skill.Id is 5 or 6 or 7 or 8 or 12 or 39 or 40 or 41)
                await SendStatusEffectAsync(new(player.Uid, player.Uid, (byte)skill.BuffId, true));
            else if (skill.Id == 10)
            {
                // 9511 #85 includes the machine gun spread and fire rate modifiers with the icon.
                var (rateBonus, spreadPenalty) = ProfessionCombatState.MachineGunBonuses(item.SkillLevel);
                using var writer = new PacketWriter();
                writer.WriteShort(162);
                WriteGameObjectDeltaFlags(writer, 0x01030003);
                writer.WriteByte(player.Uid);
                writer.WriteByte(player.Uid);
                writer.WriteShort((short)skill.BuffId);
                writer.WriteFloat(spreadPenalty);
                writer.WriteFloat(rateBonus);
                await SendPacketAsync(writer);
            }
        }
    }

    /// <summary>
    /// Packet 146: empty in-game battle state frame the retail server sends right after packet 106.
    /// </summary>
    private Task SendPacket146GameBattleStateAsync(string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(146);
        writer.WriteShort(0);
        writer.WriteShort(0);

        Log.Debug(
            "Channel packet146 -> {Remote}: battle state trigger={Trigger}",
            _remoteLabel,
            trigger);
        return SendPacketAsync(writer);
    }

    /// <summary>
    /// Packet 231: in-game match timer (&lt;float elapsed seconds&gt;). The retail server sends it once per
    /// second for the whole match and the client renders it as the in-game clock.
    /// </summary>
    private Task SendPacket231GameTimerAsync(string trigger)
    {
        using var writer = new PacketWriter();
        var elapsedSeconds = ResolveGameMatchElapsedSeconds();
        writer.WriteShort(231);
        writer.WriteFloat(elapsedSeconds);

        Log.Verbose(
            "Channel packet231 -> {Remote}: match timer seconds={Seconds} trigger={Trigger}",
            _remoteLabel,
            elapsedSeconds,
            trigger);
        return SendPacketAsync(writer);
    }

    private float ResolveGameMatchElapsedSeconds()
    {
        var startedAt = _gameMatchStartedAt;
        if (startedAt is null)
        {
            return 0f;
        }

        return (float)Math.Max(0d, (DateTimeOffset.UtcNow - startedAt.Value).TotalSeconds);
    }

    private void StartGameMatchTimerLoop()
    {
        if (_gameMatchTimerCts is not null)
        {
            return;
        }

        _gameMatchStartedAt = DateTimeOffset.UtcNow;
        var cts = new CancellationTokenSource();
        _gameMatchTimerCts = cts;
        _ = RunGameMatchTimerLoopAsync(cts.Token);

        Log.Information("Channel match timer loop started -> {Remote}", _remoteLabel);
    }

    private void StopGameMatchTimerLoop()
    {
        var cts = _gameMatchTimerCts;
        if (cts is null)
        {
            return;
        }

        _gameMatchTimerCts = null;
        _gameMatchStartedAt = null;
        cts.Cancel();
    }

    private async Task RunGameMatchTimerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The retail server starts the match clock one second after the local player enters.
            await Task.Delay(GameMatchTimerIntervalMilliseconds, cancellationToken);
            while (!cancellationToken.IsCancellationRequested &&
                   _state == ChannelState.InGame &&
                   _currentGameRoom is not null)
            {
                await SendPacket231GameTimerAsync("match-timer");
                await Task.Delay(GameMatchTimerIntervalMilliseconds, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Channel match timer loop stopped -> {Remote}", _remoteLabel);
        }
    }

    private Task SendPacket151PlayerEnteringCompleteAsync(string trigger, int retriesRemaining)
    {
        // 冒险远征（boss 图）在加载倒计时期间不能清「进入遮罩」：官方是 151(10.0) 之后等 10 秒才 151(0.0)，
        // 提前清会让客户端在 boss 场景没加载完时就进局内（表现为进房后「网络异常」掉线）。
        if (_currentGameRoom is not null && IsBossGameRoom(_currentGameRoom) && !_bossPlayerSpawned)
        {
            Log.Information(
                "Channel packet151 -> {Remote}: player-entering overlay clear deferred trigger={Trigger} retriesRemaining={RetriesRemaining} reason=boss-countdown",
                _remoteLabel,
                trigger,
                retriesRemaining);
            return Task.CompletedTask;
        }

        return SendPacket151Async(0f, trigger, retriesRemaining);
    }

    private Task SendPacket151Async(float value, string trigger, int retriesRemaining)
    {
        using var writer = new PacketWriter();
        // Client dispatch uses packetId - 2; opcode 151 is the one-float player-entering overlay frame.
        writer.WriteShort(151);
        writer.WriteFloat(value);

        Log.Information(
            "Channel packet151 -> {Remote}: player-entering overlay clear trigger={Trigger} value={Value} retriesRemaining={RetriesRemaining}",
            _remoteLabel,
            trigger,
            FormatProtocolFloat(value),
            retriesRemaining);
        return SendPacketAsync(writer);
    }

    private async Task SendPacket143SilentGameLoadoutHudRefreshAsync(
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> loadoutItems,
        string trigger,
        int retriesRemaining)
    {
        var sentCount = 0;
        foreach (var item in loadoutItems.Where(IsSupportedGameEquipmentItem).OrderBy(item => item.Slot))
        {
            // Entering/HUD retries can run on CS120. Once a weapon has fired, these
            // retries must never overwrite its clip with a full magazine.
            if (!CanRefreshInitialAmmo(item) || IsGrenadeRearming(item)) continue;
            await SendPacket143GameLoadoutItemRefreshAsync(item, trigger);
            sentCount++;
        }

        Log.Information(
            "Channel packet143 -> {Remote}: silent in-game hotbar refresh trigger={Trigger} state={State} property={Property} itemCount={ItemCount} retriesRemaining={RetriesRemaining}",
            _remoteLabel,
            trigger,
            GameLoadoutHudReadyState,
            GameLoadoutHudRefreshPropertyName,
            sentCount,
            retriesRemaining);
    }

    private Task SendPacket143GameLoadoutItemRefreshAsync(
        PlayerStore.PlayerState.GameLoadoutItem item,
        string trigger)
    {
        return SendPacket143GameLoadoutItemPropertyRefreshAsync(
            item,
            GameLoadoutHudRefreshPropertyName,
            ResolveAmmoOneClipForClient(item),
            trigger);
    }

    private Task SendPacket143GameLoadoutItemPropertyRefreshAsync(
        PlayerStore.PlayerState.GameLoadoutItem item,
        string propertyName,
        int value,
        string trigger)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(143);
        writer.WriteLong(item.ItemId);
        writer.WriteString(propertyName);
        writer.WriteInt(value);
        writer.WriteByte(GameLoadoutHudReadyState);

        Log.Verbose(
            "Channel packet143 -> {Remote}: loadout item refresh trigger={Trigger} slot={Slot} itemId={ItemId} resource={Resource} state={State} property={Property} value={Value}",
            _remoteLabel,
            trigger,
            item.Slot,
            item.ItemId,
            item.Resource,
            GameLoadoutHudReadyState,
            propertyName,
            value);
        return SendPacketAsync(writer);
    }

    private void WriteGamePlayerList(
        PacketWriter writer,
        PracticeRoomManager.PracticeRoomSession room,
        IReadOnlyList<GamePacketPlayer> gamePlayers)
    {
        foreach (var player in gamePlayers)
        {
            writer.WriteByte(player.Uid);
            writer.WriteString(TrimProtocolString(player.CharacterName, 63));
            writer.WriteByte(0);
            writer.WriteByte(player.TeamId);
            writer.WriteByte(1);
            writer.WriteShort(0);
            writer.WriteInt(player.MaxHealth);
            writer.WriteShort(InitialGamePlayerActionStateFlags);
            var score = _practiceRoomManager.GetGamePlayerScore(room.RoomId, player.CharacterId);
            writer.WriteShort(GameScoreShort(score.Kills));
            writer.WriteShort(GameScoreShort(score.Deaths));
            WriteGamePlayerTransform(writer, room, player.LastPosition);
            // The captured packet106 player list omits medicine. The character-create block supplies it.
            WriteGameEquipmentBlock(writer, player.EquipmentItems.Where(item => !IsBattleMedicineEntry(item)).ToArray());
            writer.WriteByte(InitialGamePlayerActive);
            writer.WriteByte(InitialGamePlayerNotEntering);
            writer.WriteByte(InitialGamePlayerTransformReady);
        }

        writer.WriteByte(GamePlayerListTerminator);
    }

    private static int CountGamePlayerEquipmentEntries(IReadOnlyList<GamePacketPlayer> gamePlayers)
    {
        return gamePlayers.Sum(player => player.EquipmentItems.Count(item => !IsBattleMedicineEntry(item)));
    }

    private static string FormatGamePlayerTailSummary()
    {
        return $"{InitialGamePlayerActive}/{InitialGamePlayerNotEntering}/{InitialGamePlayerTransformReady}";
    }

    private static int ResolveGamePlayerMaxHealth(PlayerStore.PlayerState? player) => player?.GetBattleMaxHealth() ?? DefaultSpawnHealth;

    private int ResolveLocalRuntimeHealth(PracticeRoomManager.PracticeRoomSession room)
    {
        if (_practiceRoomManager.TryGetGamePlayerHealth(
                room.RoomId,
                _localGameUid,
                out var currentHealth,
                out _))
        {
            return Math.Max(1, currentHealth);
        }

        return _setCurrentHealthOverride ?? ResolveGamePlayerMaxHealth(GetLocalPlayerState(room));
    }

    private int ResolveLocalRuntimeMaxHealth(PracticeRoomManager.PracticeRoomSession room)
    {
        if (_practiceRoomManager.TryGetGamePlayerHealth(
                room.RoomId,
                _localGameUid,
                out _,
                out var maxHealth))
        {
            return Math.Max(1, maxHealth);
        }

        return ResolveGamePlayerMaxHealth(GetLocalPlayerState(room));
    }

    private static byte ResolveGameTeamId(PracticeRoomManager.PracticeRoomMember? member)
    {
        return member?.SlotIndex switch
        {
            >= 9 and <= 16 => GameTeamBlue,
            >= 17 and <= 24 => GameTeamSpectator,
            _ => GameTeamRed
        };
    }

    private static void WriteGamePlayerTransform(
        PacketWriter writer,
        PracticeRoomManager.PracticeRoomSession room,
        PracticeRoomManager.GamePosition? position)
    {
        if (position.HasValue)
        {
            writer.WriteFloat(RawToWorldCoordinate(position.Value.XRaw));
            writer.WriteFloat(RawToWorldCoordinate(position.Value.YRaw));
            writer.WriteFloat(RawToWorldCoordinate(position.Value.ZRaw));
        }
        else
        {
            var (spawnX, spawnY, spawnZ, _) = ResolveSpawnPoint(room);
            writer.WriteFloat(spawnX);
            writer.WriteFloat(spawnY);
            writer.WriteFloat(spawnZ);
        }

        writer.WriteFloat(0f);
        writer.WriteFloat(0f);
        writer.WriteFloat(0f);
        writer.WriteFloat(1f);
    }

    private static string ResolveBattleLevelCode(PracticeRoomManager.PracticeRoomSession room)
    {
        // 关卡码以官方关卡表为准：远征 boss 关的 id 与关卡码不是简单拼接
        // （10001 和 20001 都是 LEVEL10001，难度 0/1 共用同一张图）。
        if (LobbyLevelCatalog.ResolveLevelCode(room.LevelId) is { } catalogLevelCode)
        {
            return catalogLevelCode;
        }

        if (room.LevelId > 0)
        {
            return $"LEVEL{room.LevelId}";
        }

        return room.GameType switch
        {
            4 => $"LEVEL{FallbackBattleMapId}",
            _ => $"LEVEL{FallbackBattleMapId}"
        };
    }

    private static int ResolveBattleMapId(string levelCode)
    {
        var digits = new string(levelCode.Where(char.IsDigit).ToArray());
        return int.TryParse(digits, out var mapId) && mapId > 0
            ? mapId
            : FallbackBattleMapId;
    }

    private static long ResolveCandidateCharacterId(long helloLong, int helloInt)
    {
        if (helloLong is > 0 and <= int.MaxValue)
        {
            return helloLong;
        }

        return helloInt > 0 ? helloInt : 0;
    }

    private PracticeRoomManager.PracticeRoomEnterRequest ResolveEnteringPlayer(
        AvatarStarClientProtocol.ChannelRoomEnterPayload enterRoom,
        PracticeRoomManager.PracticeRoomSession room)
    {
        if (_practiceRoomManager.TryConsumePendingChannelJoin(
                room.ChannelToken,
                _remoteAddress,
                room.RoomId,
                out var pendingRequest))
        {
            Log.Information(
                "Channel enter identity resolved from lobby request: remote={Remote} roomId={RoomId} characterId={CharacterId}",
                _remoteLabel,
                room.RoomId,
                pendingRequest.CharacterId);
            return pendingRequest;
        }

        var hasRoomChannel = _practiceRoomManager.HasRoomChannel(room.RoomId);
        var characterId = enterRoom.Token > 0 ? enterRoom.Token : 0;

        if (characterId == 0 &&
            _candidateCharacterId > 0 &&
            (!hasRoomChannel || _candidateCharacterId != room.HostCharacterId))
        {
            characterId = (int)Math.Min(_candidateCharacterId, int.MaxValue);
        }

        if (characterId == 0 && !hasRoomChannel && room.HostCharacterId is > 0 and <= int.MaxValue)
        {
            characterId = (int)room.HostCharacterId;
        }

        if (characterId == 0)
        {
            characterId = _practiceRoomManager.AllocateTransientCharacterId();
        }

        var player = _playerStore.GetOrCreate(characterId);
        return CreateEnterRequest(player);
    }

    private static PracticeRoomManager.PracticeRoomEnterRequest CreateEnterRequest(PlayerStore.PlayerState player)
    {
        var character = player.Character;
        return new PracticeRoomManager.PracticeRoomEnterRequest(
            CharacterId: character.Id,
            CharacterName: character.Name,
            Level: character.Level,
            Occupation: character.Occupation,
            RankType: 0,
            RankLevel: 0,
            VipLevel: 0);
    }

    private PlayerStore.PlayerState? GetLocalPlayerState(PracticeRoomManager.PracticeRoomSession room)
    {
        return GetLocalGameMember(room) is { } member ? ResolvePlayerState(member.CharacterId) : null;
    }

    private IReadOnlyList<GamePacketPlayer> ResolveGamePlayersForPacket(PracticeRoomManager.PracticeRoomSession room)
    {
        var snapshots = _practiceRoomManager.ListGamePlayers(room.RoomId);
        if (snapshots.Count == 0)
        {
            var localMember = GetLocalGameMember(room);
            snapshots =
            [
                new PracticeRoomManager.GamePlayerSnapshot(
                    _localGameUid,
                    localMember?.CharacterId ?? room.HostCharacterId,
                    localMember?.CharacterName ?? room.HostName,
                    null)
            ];
        }

        return snapshots
            .OrderBy(snapshot => snapshot.Uid)
            .Select(snapshot => CreateGamePacketPlayer(room, snapshot))
            .ToArray();
    }

    private GamePacketPlayer CreateGamePacketPlayer(
        PracticeRoomManager.PracticeRoomSession room,
        PracticeRoomManager.GamePlayerSnapshot snapshot)
    {
        var member = room.Members.FirstOrDefault(candidate => candidate.CharacterId == snapshot.CharacterId);
        var playerState = ResolvePlayerState(snapshot.CharacterId);
        var character = playerState?.Character;
        var characterName = FirstNonEmpty(member?.CharacterName, snapshot.CharacterName, character?.Name, room.HostName);
        var characterId = character?.Id ?? member?.CharacterId ?? snapshot.CharacterId;
        var career = (byte)(character?.Occupation ?? member?.Career ?? 0);
        var level = Math.Max(1, character?.Level ?? member?.Level ?? 1);
        var rankType = PlayerDisplayRank.Gold;
        var rankLevel = PlayerDisplayRank.HighestMilitaryRank;
        var loadoutItems = playerState?.GetGameLoadoutItems() ?? Array.Empty<PlayerStore.PlayerState.GameLoadoutItem>();
        var equipmentItems = GetSupportedGameEquipmentBlockItems(loadoutItems);
        var independentTrinketItems = playerState?.GetGameIndependentTrinketItems() ??
            Array.Empty<PlayerStore.PlayerState.GameIndependentTrinketItem>();

        return new GamePacketPlayer(
            snapshot.Uid,
            characterId,
            characterName,
            ResolveGameTeamId(member),
            career,
            level,
            rankType,
            rankLevel,
            _practiceRoomManager.GetInitializedGamePlayerMaxHealth(room.RoomId, snapshot.Uid, snapshot.CharacterId)
                ?? ResolveGamePlayerMaxHealth(playerState),
            playerState,
            character,
            loadoutItems,
            equipmentItems,
            independentTrinketItems,
            snapshot.LastPosition ?? _practiceRoomManager.GetBattleRoomSpawn(room.RoomId, characterId));
    }

    private PlayerStore.PlayerState? ResolvePlayerState(long characterId)
    {
        if (_practiceRoomManager.GetBotPlayer(characterId) is { } bot) return bot;
        if (characterId <= 0 || characterId > int.MaxValue)
        {
            return null;
        }

        return _playerStore.GetOrCreate((int)characterId);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return string.Empty;
    }

    private void WriteGameLoadoutGroups(
        PacketWriter writer,
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem[]> loadoutGroups)
    {
        foreach (var groupItems in loadoutGroups)
        {
            if (groupItems.Length == 0)
            {
                writer.WriteInt(0);
                continue;
            }

            writer.WriteInt(groupItems.Length);
            foreach (var item in groupItems)
            {
                WriteGameLoadoutItem(writer, item);
            }
        }
    }

    private static PlayerStore.PlayerState.GameLoadoutItem[][] BuildGameLoadoutGroups(
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> loadoutItems)
    {
        if (MirrorLoadoutAcrossGameGroups)
        {
            var mirroredItems = loadoutItems
                .OrderBy(item => item.Slot)
                .Take(GameLoadoutGroupSize)
                .ToArray();

            return Enumerable
                .Range(0, GameLoadoutGroupCount)
                .Select(_ => mirroredItems)
                .ToArray();
        }

        return Enumerable
            .Range(0, GameLoadoutGroupCount)
            .Select(groupIndex =>
            {
                var groupStart = groupIndex * GameLoadoutGroupSize + 1;
                var groupEnd = groupStart + GameLoadoutGroupSize - 1;
                return loadoutItems
                    .Where(item => item.Slot >= groupStart && item.Slot <= groupEnd)
                    .OrderBy(item => item.Slot)
                    .ToArray();
            })
            .ToArray();
    }

    private static void WriteEmptyGameEquipmentBlock(PacketWriter writer)
    {
        writer.WriteInt(0);
    }

    private static IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> GetSupportedGameEquipmentItems(
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> loadoutItems)
    {
        return loadoutItems
            .Where(IsSupportedGameEquipmentItem)
            .OrderBy(item => item.Slot)
            .Take(EquipmentBlockMaxEntries)
            .ToArray();
    }

    private static IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> GetSupportedGameEquipmentBlockItems(
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> loadoutItems)
    {
        // The character equipment block carries weapons (type 2) as well as the profession skills
        // the player placed on the hotbar (type 1). The client builds the in-game skill bar from
        // those type-1 entries, so they must not be filtered out here.
        return loadoutItems
            .Where(item => IsSupportedGameEquipmentItem(item) || IsSkillGameEquipmentItem(item) || IsBattleMedicineEntry(item))
            .OrderBy(item => item.Slot)
            .Take(EquipmentBlockMaxEntries)
            .ToArray();
    }

    private string FormatGameLoadoutSummary(IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> loadoutItems)
    {
        if (loadoutItems.Count == 0)
        {
            return "(empty)";
        }

        return string.Join(
            "; ",
            loadoutItems.Select(item =>
            {
                if (item.ItemType == (byte)ShopItemDatabase.ItemType.Skill)
                {
                    var skillDefinition = SkillCatalog.FindSkill(item.SkillId);
                    return $"slot={item.Slot},type={item.ItemType},skillId={item.SkillId},res={item.Resource},level={item.SkillLevel},display={item.DisplayName},cool_down:{FormatProtocolFloat(skillDefinition?.ResolveCooldown(item.SkillLevel) ?? 0f)},range:{FormatProtocolFloat(skillDefinition?.ResolveDistance(item.SkillLevel) ?? 0f)}";
                }

                var stats = ResolveGameWeaponRuntimeStatsForClient(item);
                var properties = ResolveGameLoadoutPropertiesForClient(item);
                var propertyText = properties.Count == 0
                    ? "props=0"
                    : string.Join(",", properties.Select(property => $"{property.Name}:{property.Value}/{property.MaxValue}"));
                var explosionText = stats.HasExplosionRadius
                    ? $",explosion_radius:{FormatProtocolFloat(stats.Range)},explode_time:{FormatProtocolFloat(stats.ExplodeTime)}"
                    : string.Empty;
                return $"slot={item.Slot},type={item.ItemType},pid={item.ItemId},res={item.Resource},sub={NormalizeGameEquipmentSubtype(item.Subtype)},packet106Byte=subtype,packet106Props=0,packet143State={GameLoadoutHudReadyState},cool_down:{FormatProtocolFloat(stats.CoolDown)},fire_time:{FormatProtocolFloat(stats.FireTime)},range:{FormatProtocolFloat(stats.Range)}{explosionText},runtime_{propertyText}";
            }));
    }

    private static string FormatGameLoadoutGroupCounts(
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem[]> loadoutGroups)
    {
        return string.Join("/", loadoutGroups.Select(group => group.Length));
    }

    private static bool IsSupportedGameEquipmentItem(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (item.ItemType != 2 || string.IsNullOrWhiteSpace(item.Resource))
        {
            return false;
        }

        if (item.Resource.Contains("wing", StringComparison.OrdinalIgnoreCase) ||
            item.Resource.StartsWith("badge", StringComparison.OrdinalIgnoreCase) ||
            item.Resource.StartsWith("ring", StringComparison.OrdinalIgnoreCase) ||
            item.Resource.StartsWith("deco_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsSupportedGameEquipmentSubtype(NormalizeGameEquipmentSubtype(item.Subtype));
    }

    private static bool IsSkillGameEquipmentItem(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        // The retail character equipment block lists every profession skill placed on the quick bar,
        // including skills with no invested points yet (level 0); the client needs those type-1
        // entries to build the in-game skill bar. Skill id 0 is the guardian's Battlefield Heal, so
        // the definition lookup (not a positive-id test) decides whether the entry is a skill.
        return item.ItemType == (byte)ShopItemDatabase.ItemType.Skill &&
               SkillCatalog.FindSkill(item.SkillId) is not null &&
               !string.IsNullOrWhiteSpace(item.Resource);
    }

    private static bool IsKnifeRearmGameEquipmentItem(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (!IsSupportedGameEquipmentItem(item))
        {
            return false;
        }

        var subtype = NormalizeGameEquipmentSubtype(item.Subtype);
        return subtype is 6 or 13 ||
               item.Resource.StartsWith("knives_", StringComparison.OrdinalIgnoreCase) ||
               item.Resource.Contains("knife", StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan ResolveSpecialWeaponRearmInterval(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStats(item);
        var seconds = Math.Max(stats.CoolDown, Math.Max(stats.FireTime, Math.Max(stats.ReadyTime, stats.ThrowOutTime)));
        seconds = Math.Clamp(seconds, (float)SpecialWeaponRearmMinSeconds, (float)SpecialWeaponRearmMaxSeconds);
        return TimeSpan.FromSeconds(seconds);
    }

    private void WriteGameEquipmentBlock(
        PacketWriter writer,
        IReadOnlyList<PlayerStore.PlayerState.GameLoadoutItem> equipmentItems)
    {
        writer.WriteInt(equipmentItems.Count);
        foreach (var item in equipmentItems)
        {
            WriteGameEquipmentEntry(writer, item);
        }
    }

    private static bool IsSupportedGameEquipmentSubtype(byte subtype)
    {
        return subtype is 1 or 2 or 3 or 4 or 5 or 6 or 10 or 11 or 12 or 13 or 14 or 15 or 16;
    }

    private static byte NormalizeGameEquipmentSubtype(byte subtype)
    {
        return subtype == 0 ? (byte)1 : subtype;
    }

    private void WriteGameEquipmentEntry(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (IsBattleMedicineEntry(item) && BattleMedicine.Find(item.Resource) is { } medicine)
        {
            WriteBattleMedicineEntry(writer, item, medicine);
            return;
        }

        if (item.ItemType == (byte)ShopItemDatabase.ItemType.Skill)
        {
            WriteGameSkillEquipmentEntry(writer, item);
            return;
        }

        var slot = (byte)Math.Clamp((int)item.Slot, 1, EquipmentBlockMaxEntries);
        var subtype = NormalizeGameEquipmentSubtype(item.Subtype);

        writer.WriteByte(slot);
        writer.WriteByte(2);
        writer.WriteByte(subtype);

        switch (subtype)
        {
            case 2:
                WriteSniperWeaponEquipmentPayload(writer, item);
                break;
            case 4:
                WriteBasicWeaponEquipmentPayload(writer, item);
                writer.WriteInt(ResolveShootBulletCount(item));
                break;
            case 6:
            case 13:
                WriteCompactGameEquipmentPayload(writer, item);
                break;
            case 10:
                WriteThrowableExplosiveEquipmentPayload(writer, item);
                break;
            case 11:
                WriteExplosiveProjectileEquipmentPayload(writer, item);
                break;
            case 12:
                WriteBowEquipmentPayload(writer, item);
                break;
            case 14:
                WriteGrenadeLauncherEquipmentPayload(writer, item);
                break;
            case 16:
                WriteCrossbowEquipmentPayload(writer, item);
                break;
            default:
                WriteBasicWeaponEquipmentPayload(writer, item);
                break;
        }
    }

    /// <summary>
    /// Writes one profession skill entry of the character equipment block. Layout mirrors the
    /// retail server: slot, type=1, skill id, then the shared resource/display payload followed
    /// by the "usable in game" flag byte.
    /// </summary>
    private void WriteGameSkillEquipmentEntry(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var slot = (byte)Math.Clamp((int)item.Slot, 1, EquipmentBlockMaxEntries);
        var skillId = (byte)Math.Clamp(item.SkillId, 0, byte.MaxValue);
        var definition = SkillCatalog.FindSkill(item.SkillId);
        var battleLevel = item.SkillLevel;
        var resource = string.IsNullOrWhiteSpace(item.Resource)
            ? definition?.Resource ?? string.Empty
            : item.Resource;
        var display = string.IsNullOrWhiteSpace(item.DisplayName)
            ? definition?.ResolveDisplay(item.SkillLevel) ?? resource
            : item.DisplayName;

        writer.WriteByte(slot);
        writer.WriteByte((byte)ShopItemDatabase.ItemType.Skill);
        writer.WriteByte(skillId);
        writer.WriteString(TrimProtocolString(resource, 63));
        writer.WriteString(TrimProtocolString(display, 255));
        writer.WriteFloat(definition?.ResolveCooldown(battleLevel) ?? 0f);
        // The block ships the skill's own effect radius, exactly like the retail server: the
        // 2026-10-14 Guardian session reports 8.0 / 6.0 / 0.0 / 5.0 / 0.0 for Battlefield Heal,
        // Shockwave, Arrow Shower, Healing Beacon and Achilles Heel, while the Assault session
        // reports 0.0 for Stealth, Deadly Sprint and Trap (those tables carry no radius, so the
        // field stays 0.0 for them). Writing a constant 0.0 here dropped the guardian radii the
        // client needs to resolve those cast ranges, which is why the table value is shipped.
        writer.WriteFloat(definition?.ResolveDistance(battleLevel) ?? 0f);
        // The retail equipment block reports 1 only for skills the player can really cast and 0 for
        // passive ones, so mirror the skill's active flag instead of always writing the usable flag.
        writer.WriteByte(definition is { IsActive: true } && battleLevel > 0
            ? GameSkillEquipmentUsableFlag
            : (byte)0);
    }

    private void WriteGameEquipmentCommonPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        writer.WriteString(TrimProtocolString(item.Resource, 63));
        writer.WriteString(TrimProtocolString(ResolveGameEquipmentDisplayName(item), 255));
        writer.WriteFloat(stats.CoolDown);
        writer.WriteFloat(stats.Range);
    }

    private void WriteBasicWeaponEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteGameEquipmentCommonPayload(writer, item);

        writer.WriteFloat(stats.FireTime);
        writer.WriteInt(stats.AmmoOneClip);
        writer.WriteFloat(stats.ShotSpread);
        writer.WriteByte(0);
        writer.WriteInt(0);
        writer.WriteInt(0);
        writer.WriteFloat(0f);
        // 官方装备块尾部这两个字节依次是「强化等级」与「品质」：抓包 2026-10-14 局内 103 里
        // 未强化的 3 级狙击枪 = 00 03，同一把强化到 +1 的 = 01 03，1 级 AK74 = 00 01。
        // 少了它们，客户端在局内就不知道武器已经强化过，等级角标（强化等级 + 品质）就画不出来。
        writer.WriteByte((byte)Math.Clamp(item.RefitLevel, 0, byte.MaxValue));
        writer.WriteByte(item.Grade);
    }

    private void WriteSniperWeaponEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteBasicWeaponEquipmentPayload(writer, item);
        writer.WriteFloat(stats.SightMouseSensitivity);
        writer.WriteFloat(stats.SightMoveSpeedOffset);
    }

    private void WriteExplosiveProjectileEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteBasicWeaponEquipmentPayload(writer, item);
        writer.WriteFloat(stats.ExplodeTime);
        writer.WriteFloat(stats.OwnerType);
        writer.WriteFloat(stats.TrajectoryValue);
        writer.WriteFloat(stats.ExplodeParticleHasBuff);
    }

    private void WriteBowEquipmentPayload(PacketWriter writer, PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);
        WriteGameEquipmentCommonPayload(writer, item);
        writer.WriteFloat(stats.FireTime);
        writer.WriteInt(stats.AmmoOneClip);
        writer.WriteFloat(stats.ShotSpread);
        // SC103 bow_01 uses three ints and a byte before the upgrade and grade bytes.
        writer.WriteInt(stats.ShootBulletCount);
        writer.WriteInt(0);
        writer.WriteInt(0);
        writer.WriteByte(0);
        writer.WriteByte((byte)Math.Clamp(item.RefitLevel, 0, byte.MaxValue));
        writer.WriteByte(item.Grade);

        // Projectile parameters from the retail bow equipment entry.
        writer.WriteFloat(stats.ExplodeTime);
        writer.WriteFloat(-45f);
        writer.WriteFloat(90f);
        writer.WriteFloat(13.8f);
    }

    private void WriteThrowableExplosiveEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteBasicWeaponEquipmentPayload(writer, item);
        writer.WriteFloat(stats.ExplodeTime);
        writer.WriteFloat(stats.Gravity);
        writer.WriteFloat(stats.ReadyTime);
        writer.WriteFloat(stats.ExtraProjectileValue0);
        writer.WriteFloat(stats.ExtraProjectileValue1);
        writer.WriteFloat(stats.TrajectoryValue);
    }

    private void WriteGrenadeLauncherEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteExplosiveProjectileEquipmentPayload(writer, item);
        writer.WriteFloat(stats.ExtraProjectileValue0);
        writer.WriteFloat(stats.ExtraProjectileValue1);
        writer.WriteFloat(stats.ExtraProjectileValue2);
    }

    private void WriteCrossbowEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteExplosiveProjectileEquipmentPayload(writer, item);
        writer.WriteFloat(stats.ExtraProjectileValue0);
        writer.WriteFloat(stats.ExtraProjectileValue1);
    }

    private void WriteCompactGameEquipmentPayload(
        PacketWriter writer,
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStatsForClient(item);

        WriteGameEquipmentCommonPayload(writer, item);
        writer.WriteFloat(stats.FireTime);
        writer.WriteInt(DefaultAccuracyDivisor);
        // 近战/紧凑武器（subtype 6/13）的尾部同样是「强化等级 + 品质」（抓包：knives_05
        // 强化等级 0、品质 3 → 00 03）。
        writer.WriteByte((byte)Math.Clamp(item.RefitLevel, 0, byte.MaxValue));
        writer.WriteByte(item.Grade);
    }

    private static void WriteZeroInts(PacketWriter writer, int count)
    {
        for (var index = 0; index < count; index++)
        {
            writer.WriteInt(0);
        }
    }

    private readonly ProfessionSkillCasts _professionSkillCasts = new();
    private readonly ConcurrentDictionary<byte, PlacedProfessionDevice> _pendingProfessionDevices = [];

    private static ShopItemDatabase.ShopItem? ResolveWeaponDefinition(PlayerStore.PlayerState.GameLoadoutItem item) =>
        ShopItemDatabase.MatchWeapon(item.Sid, item.Resource, NormalizeGameEquipmentSubtype(item.Subtype));

    private static string ResolveGameEquipmentDisplayName(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (ResolveWeaponDefinition(item) is { } shopItem &&
            !string.IsNullOrWhiteSpace(shopItem.Display))
        {
            return shopItem.Display;
        }

        return string.IsNullOrWhiteSpace(item.DisplayName)
            ? item.Resource
            : item.DisplayName;
    }

    internal static GameWeaponRuntimeStats ResolveGameWeaponRuntimeStats(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var ammoOneClip = ResolveAmmoOneClip(item);
        var shootBulletCount = ResolveShootBulletCount(item);
        var fireTime = ResolveDefaultFireTime(item);
        var hasConfiguredFireTime = false;
        var coolDown = ResolveDefaultCoolDown(item);
        var range = ResolveDefaultRange(item);
        var shotSpread = ResolveDefaultShotSpread(item);
        var explodeTime = ResolveDefaultExplodeTime(item);
        var readyTime = 0f;
        var throwOutTime = 0f;
        var gravity = ResolveDefaultGravity(item);
        var ownerType = -5f;
        var trajectoryValue = 28f;
        var explodeParticleHasBuff = 12.6f;
        var extraProjectileValue0 = 0f;
        var extraProjectileValue1 = 0f;
        var extraProjectileValue2 = 0f;
        var sightMouseSensitivity = 1f;
        var sightMoveSpeedOffset = 0f;

        if (ResolveWeaponDefinition(item) is { } shopItem)
        {
            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredFireTime,
                    "fireSpeed",
                    "fireTime",
                    "fire_time"))
            {
                hasConfiguredFireTime = double.IsFinite(configuredFireTime) && configuredFireTime > 0;
                fireTime = ClampPositiveFloat(configuredFireTime, fireTime);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredCoolDown,
                    "coolDown",
                    "cool_down"))
            {
                coolDown = ClampPositiveFloat(configuredCoolDown, fireTime);
            }
            else
            {
                coolDown = ResolveDefaultCoolDown(item);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredRange,
                    "range",
                    "distance"))
            {
                range = ClampPositiveFloat(configuredRange, range);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredShotSpread,
                    "shootSpread",
                    "shotSpread",
                    "shot_spread"))
            {
                shotSpread = ClampNonNegativeFloat(configuredShotSpread, shotSpread);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredExplodeTime,
                    "explodeTime",
                    "explode_time",
                    "fuseTime",
                    "fuse_time"))
            {
                explodeTime = ClampPositiveFloat(configuredExplodeTime, explodeTime);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredReadyTime,
                    "readyTime",
                    "ready_time"))
            {
                readyTime = ClampNonNegativeFloat(configuredReadyTime, readyTime);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredThrowOutTime,
                    "throwOutTime",
                    "throw_out_time"))
            {
                throwOutTime = ClampNonNegativeFloat(configuredThrowOutTime, throwOutTime);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredGravity,
                    "gravity"))
            {
                gravity = ClampFiniteFloat(configuredGravity, gravity);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredOwnerType,
                    "ownerType",
                    "owner_type"))
            {
                ownerType = ClampFiniteFloat(configuredOwnerType, ownerType);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredTrajectoryValue,
                    "trajectoryValue",
                    "trajectory_value",
                    "trajectory"))
            {
                trajectoryValue = ClampFiniteFloat(configuredTrajectoryValue, trajectoryValue);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredParticleBuff,
                    "explodeParticleHasBuff",
                    "explode_particle_has_buff"))
            {
                explodeParticleHasBuff = ClampFiniteFloat(configuredParticleBuff, explodeParticleHasBuff);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredSightMouseSensitivity,
                    "xMouseSensitivity",
                    "mouse_sensitivity",
                    "mouseSensitivity"))
            {
                sightMouseSensitivity = ClampPositiveFloat(configuredSightMouseSensitivity, sightMouseSensitivity);
            }

            if (TryGetTipFirstNumberAny(
                    shopItem.Tip,
                    out var configuredSightMoveSpeedOffset,
                    "xMoveSpeedOffset",
                    "move_speed_offset",
                    "moveSpeedOffset"))
            {
                sightMoveSpeedOffset = ClampFiniteFloat(configuredSightMoveSpeedOffset, sightMoveSpeedOffset);
            }
        }

        var normalizedSubtype = NormalizeGameEquipmentSubtype(item.Subtype);
        if (!hasConfiguredFireTime) fireTime = ResolveTunedWeaponFireTime(normalizedSubtype, fireTime);
        var addition = ResolveWeaponAddition(item);
        fireTime = Math.Max(0.01f, fireTime - (float)WeaponUpgrades.Value(addition, WeaponUpgrades.FireSpeed));
        coolDown = Math.Max(0f, coolDown - (float)WeaponUpgrades.Value(addition, WeaponUpgrades.Cooldown));
        shotSpread = Math.Max(0f, shotSpread - (float)WeaponUpgrades.Value(addition, WeaponUpgrades.Spread));
        range += (float)(WeaponUpgrades.Value(addition, WeaponUpgrades.Range) + WeaponUpgrades.Value(addition, WeaponUpgrades.BlastRadius));
        if (normalizedSubtype == 3 && item.MachineGunSkillLevel > 0)
            (fireTime, shotSpread) = ProfessionCombatState.TuneMachineGun(fireTime, shotSpread, item.MachineGunSkillLevel);

        var hasExplosionRadius = IsExplosiveProjectileSubtype(normalizedSubtype) && range > 0f;

        return new GameWeaponRuntimeStats(
            CoolDown: coolDown,
            FireTime: fireTime,
            Range: range,
            AmmoOneClip: ammoOneClip,
            ShotSpread: shotSpread,
            ShootBulletCount: shootBulletCount,
            HasExplosionRadius: hasExplosionRadius,
            ExplodeTime: explodeTime,
            ReadyTime: readyTime,
            ThrowOutTime: throwOutTime,
            Gravity: gravity,
            OwnerType: ownerType,
            TrajectoryValue: trajectoryValue,
            ExplodeParticleHasBuff: explodeParticleHasBuff,
            ExtraProjectileValue0: extraProjectileValue0,
            ExtraProjectileValue1: extraProjectileValue1,
            ExtraProjectileValue2: extraProjectileValue2,
            SightMouseSensitivity: sightMouseSensitivity,
            SightMoveSpeedOffset: sightMoveSpeedOffset);
    }

    private void WriteGameLoadoutItem(PacketWriter writer, PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var subtype = NormalizeGameEquipmentSubtype(item.Subtype);

        writer.WriteByte(item.Slot);
        writer.WriteByte(item.ItemType);
        writer.WriteLong(item.ItemId);
        writer.WriteString(TrimProtocolString(item.Resource, 63));
        writer.WriteByte(item.Grade);
        writer.WriteString(TrimProtocolString(item.ItemType == (byte)ShopItemDatabase.ItemType.Equipment
            ? ResolveGameEquipmentDisplayName(item) : item.DisplayName, 255));
        writer.WriteByte(subtype);
        WriteGameLoadoutProperties(writer, item);
    }

    private void WriteGameLoadoutProperties(PacketWriter writer, PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var properties = ResolveGameLoadoutPropertiesForPacket106(item);
        writer.WriteInt(properties.Count);
        foreach (var property in properties)
        {
            writer.WriteString(TrimProtocolString(property.Name, 31));
            writer.WriteInt(property.Value);
            writer.WriteInt(property.MaxValue);
        }
    }

    private IReadOnlyList<GameLoadoutProperty> ResolveGameLoadoutPropertiesForPacket106(
        PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (!_setBulletAmmoOneClipOverridesByItemId.TryGetValue(item.ItemId, out var ammoOneClip))
        {
            return Array.Empty<GameLoadoutProperty>();
        }

        return
        [
            new GameLoadoutProperty(GameLoadoutAmmoOneClipPropertyName, ammoOneClip, ammoOneClip),
            new GameLoadoutProperty(GameLoadoutHudRefreshPropertyName, ammoOneClip, ammoOneClip),
        ];
    }

    private static IReadOnlyList<GameLoadoutProperty> ResolveGameLoadoutProperties(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (item.ItemType != 2 || string.IsNullOrWhiteSpace(item.Resource))
        {
            return Array.Empty<GameLoadoutProperty>();
        }

        var properties = new List<GameLoadoutProperty>(3);
        var ammoOneClip = ResolveAmmoOneClip(item);
        if (ammoOneClip > 0)
        {
            properties.Add(new GameLoadoutProperty(GameLoadoutAmmoOneClipPropertyName, ammoOneClip, ammoOneClip));
            properties.Add(new GameLoadoutProperty(GameLoadoutHudRefreshPropertyName, ammoOneClip, ammoOneClip));
        }

        var shootBulletCount = ResolveShootBulletCount(item);
        if (shootBulletCount > 0)
        {
            properties.Add(new GameLoadoutProperty("shoot_bullet_count", shootBulletCount, shootBulletCount));
        }

        return properties;
    }

    private IReadOnlyList<GameLoadoutProperty> ResolveGameLoadoutPropertiesForClient(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (item.ItemType != 2 || string.IsNullOrWhiteSpace(item.Resource))
        {
            return Array.Empty<GameLoadoutProperty>();
        }

        var properties = new List<GameLoadoutProperty>(3);
        var ammoOneClip = ResolveAmmoOneClipForClient(item);
        if (ammoOneClip > 0)
        {
            properties.Add(new GameLoadoutProperty(GameLoadoutAmmoOneClipPropertyName, ammoOneClip, ammoOneClip));
            properties.Add(new GameLoadoutProperty(GameLoadoutHudRefreshPropertyName, ammoOneClip, ammoOneClip));
        }

        var shootBulletCount = ResolveShootBulletCount(item);
        if (shootBulletCount > 0)
        {
            properties.Add(new GameLoadoutProperty("shoot_bullet_count", shootBulletCount, shootBulletCount));
        }

        return properties;
    }

    private GameWeaponRuntimeStats ResolveGameWeaponRuntimeStatsForClient(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var stats = ResolveGameWeaponRuntimeStats(item);
        var ammoOneClip = ResolveAmmoOneClipForClient(item);
        // A sub-frame interval keeps the first shot immediate. In the legacy native
        // weapon code a literal zero can leave timers that tick only when positive stuck.
        if (NormalizeGameEquipmentSubtype(item.Subtype) is 11 or 12)
            stats = stats with { FireTime = .001f };

        // 应用射速覆盖
        if (_setWeaponFireTimeOverridesByItemId.TryGetValue(item.ItemId, out var overriddenFireTime))
        {
            stats = stats with { FireTime = overriddenFireTime };
            Log.Verbose("Applied fire time override for item {ItemId}: {FireTime}", item.ItemId, overriddenFireTime);
        }

        return ammoOneClip == stats.AmmoOneClip
            ? stats
            : stats with { AmmoOneClip = ammoOneClip };
    }

    private int ResolveAmmoOneClipForClient(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        var ammoOneClip = ResolveAmmoOneClip(item);
        return _setBulletAmmoOneClipOverridesByItemId.TryGetValue(item.ItemId, out var overrideValue)
            ? overrideValue
            : ammoOneClip;
    }

    private static int ResolveAmmoOneClip(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (ResolveWeaponDefinition(item) is { } shopItem &&
            TryGetTipFirstNumber(shopItem.Tip, "ammoOneClip", out var configuredClip))
        {
            return ClampPositivePropertyValue(configuredClip) + (int)WeaponUpgrades.Value(ResolveWeaponAddition(item), WeaponUpgrades.Ammo);
        }

        return item.Subtype switch
        {
            6 or 13 => 0,
            10 or 11 or 12 or 16 => 1,
            14 => 6,
            _ => 30
        };
    }

    private static int ResolveShootBulletCount(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        if (ResolveWeaponDefinition(item) is { } shopItem)
        {
            if (TryGetTipFirstNumber(shopItem.Tip, "shootBulletCount", out var camelValue))
            {
                return ClampPositivePropertyValue(camelValue);
            }

            if (TryGetTipFirstNumber(shopItem.Tip, "shoot_bullet_count", out var snakeValue))
            {
                return ClampPositivePropertyValue(snakeValue);
            }
        }

        return item.Subtype == 4 ||
            item.Resource.Contains("shotgun", StringComparison.OrdinalIgnoreCase)
            ? 8
            : 1;
    }

    private static float ResolveDefaultFireTime(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return item.Subtype switch
        {
            2 => 1.85f,
            4 => 1.4f,
            5 => 1.0f,
            11 or 12 => 1.6f,
            14 or 16 => 1.55f,
            _ => 1.15f
        };
    }

    private static float ResolveDefaultCoolDown(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return item.Subtype switch
        {
            2 => 1.1f,
            3 => 0.85f,
            4 => 0.75f,
            10 => 1.0f,
            11 or 12 => 1.6f,
            14 or 16 => 1.2f,
            _ => 0.65f
        };
    }

    private static float ResolveDefaultRange(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return item.Subtype switch
        {
            6 or 13 => 2.2f,
            11 or 12 => 5f,
            10 => 3.5f,
            14 => 3.8f,
            16 => 5f,
            4 => 20f,
            _ => 30f
        };
    }

    private static float ResolveDefaultShotSpread(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return item.Subtype switch
        {
            2 => 2.2f,
            4 => 4.2f,
            6 or 13 => 0f,
            10 or 11 or 12 or 14 or 16 => 1f,
            _ => 3.2f
        };
    }

    private static bool IsExplosiveProjectileSubtype(byte subtype)
    {
        return subtype is 10 or 11 or 12 or 14;
    }

    private static float ResolveDefaultExplodeTime(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return NormalizeGameEquipmentSubtype(item.Subtype) switch
        {
            10 => 2.5f,
            11 or 12 or 14 or 16 => 10f,
            _ => 0f
        };
    }

    private static float ResolveDefaultGravity(PlayerStore.PlayerState.GameLoadoutItem item)
    {
        return NormalizeGameEquipmentSubtype(item.Subtype) switch
        {
            10 => -9.8f,
            _ => 0f
        };
    }

    private static string FormatProtocolFloat(float value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // 射速最后一道缩放：fire_time 越大射速越慢。手枪（subtype 5）单独走快速参数；
    // 其余武器走整体调慢参数，下限同样拉高，避免所有快枪都被压到同一个下限值。
    private static float ResolveTunedWeaponFireTime(byte subtype, float fireTime)
    {
        var isPistol = subtype == PistolWeaponSubtype;
        var scale = isPistol ? PistolFireTimeScale : WeaponFireTimeScale;
        var minimum = isPistol ? PistolFireTimeMinimum : WeaponFireTimeMinimum;

        if (float.IsNaN(fireTime) || float.IsInfinity(fireTime) || fireTime <= 0f)
        {
            return minimum;
        }

        return MathF.Max(minimum, fireTime * scale);
    }

    private static string FormatGameVector3(float x, float y, float z)
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"({FormatProtocolFloat(x)},{FormatProtocolFloat(y)},{FormatProtocolFloat(z)})");
    }

    private static string FormatGameHitScore(float value)
    {
        return float.IsFinite(value) && value < float.MaxValue
            ? FormatProtocolFloat(value)
            : "-";
    }

    private static bool TryGetTipFirstNumberAny(object? tip, out double value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetTipFirstNumber(tip, key, out value))
            {
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryGetTipFirstNumber(object? tip, string key, out double value)
    {
        value = 0;
        if (!TryGetTipValue(tip, key, out var rawValue))
        {
            return false;
        }

        return TryReadFirstNumber(rawValue, out value);
    }

    private static bool TryGetTipValue(object? tip, string key, out object? value)
    {
        value = null;
        if (tip is IReadOnlyDictionary<string, object?> tipMap)
        {
            if (tipMap.TryGetValue(key, out value))
            {
                return true;
            }

            foreach (var pair in tipMap)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }

            return false;
        }

        if (tip is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadFirstNumber(object? rawValue, out double value)
    {
        switch (rawValue)
        {
            case null:
                value = 0;
                return false;
            case byte byteValue:
                value = byteValue;
                return true;
            case sbyte sbyteValue:
                value = sbyteValue;
                return true;
            case short shortValue:
                value = shortValue;
                return true;
            case ushort ushortValue:
                value = ushortValue;
                return true;
            case int intValue:
                value = intValue;
                return true;
            case uint uintValue:
                value = uintValue;
                return true;
            case long longValue:
                value = longValue;
                return true;
            case ulong ulongValue:
                value = ulongValue;
                return true;
            case float floatValue:
                value = floatValue;
                return true;
            case double doubleValue:
                value = doubleValue;
                return true;
            case decimal decimalValue:
                value = (double)decimalValue;
                return true;
            case string stringValue:
                return double.TryParse(stringValue, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            case JsonElement element:
                return TryReadJsonNumber(element, out value);
            case IEnumerable sequence:
                foreach (var item in sequence)
                {
                    if (TryReadFirstNumber(item, out value))
                    {
                        return true;
                    }
                }

                value = 0;
                return false;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadJsonNumber(JsonElement element, out double value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                return element.TryGetDouble(out value);
            case JsonValueKind.String:
                return double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
            case JsonValueKind.Array:
                foreach (var child in element.EnumerateArray())
                {
                    if (TryReadJsonNumber(child, out value))
                    {
                        return true;
                    }
                }

                break;
        }

        value = 0;
        return false;
    }

    private static int ClampPositivePropertyValue(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            return 0;
        }

        return value >= int.MaxValue
            ? int.MaxValue
            : (int)Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static float ClampPositiveFloat(double value, float fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            return fallback;
        }

        return value >= float.MaxValue
            ? float.MaxValue
            : (float)value;
    }

    private static float ClampNonNegativeFloat(double value, float fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value < 0)
        {
            return fallback;
        }

        return value >= float.MaxValue
            ? float.MaxValue
            : (float)value;
    }

    private static float ClampFiniteFloat(double value, float fallback)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return fallback;
        }

        if (value >= float.MaxValue)
        {
            return float.MaxValue;
        }

        return value <= -float.MaxValue
            ? -float.MaxValue
            : (float)value;
    }

    private static string TrimProtocolString(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        var byteLength = 0;
        foreach (var ch in value)
        {
            var charLength = Encoding.UTF8.GetByteCount(ch.ToString());
            if (byteLength + charLength > maxBytes)
            {
                break;
            }

            builder.Append(ch);
            byteLength += charLength;
        }

        return builder.ToString();
    }

    private async Task SendPacket103GameCharacterCreateListAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        var gamePlayers = ResolveGamePlayersForPacket(room);
        foreach (var player in gamePlayers)
        {
            await SendPacket103GameCharacterCreateAsync(player);
        }
    }

    private Task SendPacket103GameCharacterCreateAsync(
        GamePacketPlayer player,
        short packetId = GameCharacterInfoPacketId)
    {
        using var writer = new PacketWriter();
        var playerState = player.PlayerState;
        var character = player.Character;
        var characterId = player.CharacterId;
        var characterName = player.CharacterName;
        var career = player.Career;
        var level = player.Level;
        var rankType = player.RankType;
        var rankLevel = player.RankLevel;
        var maxHealth = player.MaxHealth;
        var avatarParts = GetAvatarBlobParts(character?.EquipAvatar);
        var independentTrinketItems = player.IndependentTrinketItems;
        var independentTrinketResources = independentTrinketItems.Select(item => item.Resource).ToArray();
        var isLocalPlayer = player.Uid == _localGameUid;
        var walkSpeed = isLocalPlayer ? _setWalkSpeedOverride ?? CharacterWalkSpeed : CharacterWalkSpeed;
        var rollSlideScale = isLocalPlayer && _setWalkSpeedOverride.HasValue
            ? CharacterRollSlideScale * (walkSpeed / CharacterWalkSpeed)
            : CharacterRollSlideScale;
        var jumpAirSpeed = isLocalPlayer ? _setJumpAirSpeedOverride ?? CharacterJumpAirSpeed : CharacterJumpAirSpeed;
        var flyMotionProfile = ResolveCharacterFlyMotionProfile(independentTrinketItems);
        if (isLocalPlayer && _setJump2EndHeightOverride is { } jump2EndHeight)
        {
            var jump2InitialVelocityY = ResolveJump2InitialVelocityY(
                jump2EndHeight,
                flyMotionProfile.RiseAccelerationY,
                flyMotionProfile.RiseTotalTime);
            flyMotionProfile = flyMotionProfile with
            {
                RiseInitialVelocityY = jump2InitialVelocityY
            };
        }

        var characterMoveInfo = CreateCharacterMoveInfo(flyMotionProfile);
        if (UseLegacyMinimalPacket103CharacterCreate)
        {
            writer.WriteShort(packetId);
            writer.WriteByte(player.Uid);
            writer.WriteByte(1);
            writer.WriteLong(characterId);
            writer.WriteString(characterName);
            writer.WriteInt(maxHealth);
            writer.WriteInt(0);
            writer.WriteByte(career);
            writer.WriteLong(characterId);
            writer.WriteString(string.Empty);
            writer.WriteByte(0);
            writer.WriteByte(0);
            writer.WriteInt(0);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);
            writer.WriteInt(0);

            foreach (var part in avatarParts)
            {
                writer.WriteBytes(Encoding.UTF8.GetBytes(part));
            }

            WriteGameIndependentTrinketResourceBlock(writer, independentTrinketResources);

            WriteCharacterGestures(writer, playerState);

            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteByte(0);
            writer.WriteByte(0);

            Log.Information(
                "Channel packet{PacketId} -> {Remote}: uid={Uid} characterId={CharacterId} career={Career} maxHealth={MaxHealth} legacyMinimal=True avatarBlobCount={AvatarBlobCount} independentTrinketCount={IndependentTrinketCount} independentTrinkets={IndependentTrinkets}",
                packetId,
                _remoteLabel,
                player.Uid,
                characterId,
                career,
                maxHealth,
                avatarParts.Count(part => !string.IsNullOrWhiteSpace(part) && part != "{}"),
                CountIndependentTrinketResources(independentTrinketResources),
                FormatIndependentTrinketResourceSummary(independentTrinketResources));

            return SendPacketAsync(writer);
        }

        var loadoutSource = playerState?.GetGameLoadoutSource() ?? "empty";
        var loadoutItems = player.LoadoutItems;
        var equipmentItems = player.EquipmentItems;
        var teamId = player.TeamId;

        writer.WriteShort(packetId);
        writer.WriteByte(player.Uid);
        writer.WriteByte(teamId);
        writer.WriteLong(characterId);
        writer.WriteString(TrimProtocolString(characterName, 63));
        writer.WriteInt(level);
        writer.WriteInt(rankType);
        writer.WriteByte((byte)Math.Clamp(rankLevel, 0, byte.MaxValue));
        writer.WriteLong(0);
        writer.WriteString(string.Empty);
        writer.WriteByte(career);
        writer.WriteByte(0);
        writer.WriteInt(maxHealth);
        writer.WriteFloat(walkSpeed);
        writer.WriteFloat(rollSlideScale);
        writer.WriteFloat(jumpAirSpeed);
        writer.WriteFloat(CharacterGravityScale);
        WriteGameEquipmentBlock(writer, equipmentItems);

        foreach (var part in avatarParts)
        {
            writer.WriteBytes(Encoding.UTF8.GetBytes(part));
        }

        WriteGameIndependentTrinketResourceBlock(writer, independentTrinketResources);

        WriteCharacterGestures(writer, playerState);

        writer.WriteInt(0);
        writer.WriteInt(0);
        writer.WriteInt(0);
        writer.WriteInt(0);
        WriteCharacterMoveInfo(writer, characterMoveInfo);
        writer.WriteByte(GameCharacterTrailingReservedFlag);
        writer.WriteByte(GameCharacterModelReadyFlag);
        var equippedPet = playerState?.GetEquippedPet();
        if (equippedPet is not null && PetCatalogue.Find(equippedPet.Sid) is { } petSpecies)
        {
            WriteGamePetBlock(writer, equippedPet, petSpecies);
        }
        else
        {
            writer.WriteString(DefaultModelReadyResource);
            writer.WriteString(DefaultModelReadyResource);
            writer.WriteInt(DefaultModelReadyLevel);
            WriteGameEquipmentBlock(writer, equipmentItems);
            writer.WriteInt(0);
        }

        Log.Information(
            "Channel packet{PacketId} -> {Remote}: uid={Uid} teamId={TeamId} characterId={CharacterId} level={Level} rankType={RankType} rankLevel={RankLevel} career={Career} maxHealth={MaxHealth} movementScalars=({WalkSpeed},{RollSlide},{JumpAir},{Gravity}) movementTuning={MovementTuning} equipmentBlockCount={EquipmentBlockCount} avatarBlobCount={AvatarBlobCount} independentTrinketCount={IndependentTrinketCount} moveInfoCount={MoveInfoCount} modelReady={ModelReady} modelReadyResource={ModelReadyResource} modelReadyLevel={ModelReadyLevel} loadoutSource={LoadoutSource} backpackStats=True independentTrinkets={IndependentTrinkets} loadout={Loadout}",
            packetId,
            _remoteLabel,
            player.Uid,
            teamId,
            characterId,
            level,
            rankType,
            rankLevel,
            career,
            maxHealth,
            FormatProtocolFloat(walkSpeed),
            FormatProtocolFloat(rollSlideScale),
            FormatProtocolFloat(jumpAirSpeed),
            FormatProtocolFloat(CharacterGravityScale),
            FormatCharacterMovementTuningSummary(flyMotionProfile),
            equipmentItems.Count,
            avatarParts.Count(part => !string.IsNullOrWhiteSpace(part) && part != "{}"),
            CountIndependentTrinketResources(independentTrinketResources),
            characterMoveInfo.Length,
            GameCharacterModelReadyFlag,
            PetCatalogue.Find(equippedPet?.Sid ?? 0)?.Resource ?? DefaultModelReadyResource,
            equippedPet?.Grade ?? DefaultModelReadyLevel,
            loadoutSource,
            FormatIndependentTrinketResourceSummary(independentTrinketResources),
            FormatGameLoadoutSummary(loadoutItems));

        return SendPacketAsync(writer);
    }

    private static void WriteCharacterGestures(PacketWriter writer, PlayerStore.PlayerState? player)
    {
        // SC103 has six ordered gesture resources immediately after the independent trinkets.
        var resources = player?.GetGestureResources();
        for (var index = 0; index < PlayerStore.PlayerState.GestureSlotCount; index++)
            writer.WriteString(resources?[index] ?? string.Empty);
    }

    private static void WriteGameIndependentTrinketResourceBlock(
        PacketWriter writer,
        IReadOnlyList<string> resources)
    {
        const int independentTrinketSlotCount = 5;
        for (var index = 0; index < independentTrinketSlotCount; index++)
        {
            var resource = index < resources.Count ? resources[index] : string.Empty;
            writer.WriteString(resource ?? string.Empty);
        }
    }

    private static int CountIndependentTrinketResources(IReadOnlyList<string> resources)
    {
        return resources.Count(resource => !string.IsNullOrWhiteSpace(resource));
    }

    private static string FormatIndependentTrinketResourceSummary(IReadOnlyList<string> resources)
    {
        var populated = resources
            .Select((resource, index) => new { Slot = index + 1, Resource = resource })
            .Where(item => !string.IsNullOrWhiteSpace(item.Resource))
            .Select(item => $"slot={item.Slot},res={item.Resource}")
            .ToArray();

        return populated.Length == 0 ? "none" : string.Join("; ", populated);
    }

    private static string FormatCharacterMovementTuningSummary(CharacterFlyMotionProfile flyProfile)
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "motion=({0},{1},{2},{3}) jump2=(endHeight:{4};v0:{5},{6};a0:{7},{8};aa:{9},{10};time:{11}) flyMode={12} flyPlan=(glideSpeed:{13};fallSpeed:{14};duration:{15};flightSpeed:{16};finalY:{17};cooldown:{18}) fly=(v0:{19},{20};a0:{21},{22};aa:{23},{24};time:{25}) actions=(fly:{26};takeoff:{27}) native=(extra:{28};flyAnim:{29};takeoff:{30})",
            CharacterWalkSpeed,
            CharacterRollSlideScale,
            CharacterJumpAirSpeed,
            CharacterGravityScale,
            EstimateRiseEndHeight(flyProfile),
            flyProfile.RiseInitialVelocityX,
            flyProfile.RiseInitialVelocityY,
            flyProfile.RiseAccelerationX,
            flyProfile.RiseAccelerationY,
            flyProfile.RiseExtraAccelerationX,
            flyProfile.RiseExtraAccelerationY,
            flyProfile.RiseTotalTime,
            flyProfile.Name,
            flyProfile.InitialVelocityX,
            Math.Max(0f, -flyProfile.InitialVelocityY),
            flyProfile.TotalTime,
            EstimateFinalHorizontalSpeed(flyProfile),
            EstimateFinalVerticalSpeed(flyProfile),
            flyProfile.Cooldown,
            flyProfile.InitialVelocityX,
            flyProfile.InitialVelocityY,
            flyProfile.AccelerationX,
            flyProfile.AccelerationY,
            flyProfile.ExtraAccelerationX,
            flyProfile.ExtraAccelerationY,
            flyProfile.TotalTime,
            FormatCharacterFlyAnimationName(flyProfile.AnimationVariant),
            FormatCharacterTakeoffAnimationName(flyProfile.TakeoffAnimationEnabled),
            CharacterMoveInfoNativeExtra,
            flyProfile.AnimationVariant,
            flyProfile.TakeoffAnimationEnabled);
    }

    private static float EstimateRiseEndHeight(CharacterFlyMotionProfile flyProfile)
    {
        return (flyProfile.RiseInitialVelocityY * flyProfile.RiseTotalTime) +
            (0.5f * flyProfile.RiseAccelerationY * flyProfile.RiseTotalTime * flyProfile.RiseTotalTime);
    }

    private static float ResolveJump2InitialVelocityY(float targetEndHeight, float accelerationY, float totalTime)
    {
        var time = totalTime <= 0.01f ? CharacterJump2TotalTime : totalTime;
        return (targetEndHeight - (0.5f * accelerationY * time * time)) / time;
    }

    private static float EstimateFinalHorizontalSpeed(CharacterFlyMotionProfile flyProfile)
    {
        return flyProfile.InitialVelocityX + (flyProfile.ExtraAccelerationX * flyProfile.TotalTime);
    }

    private static float EstimateFinalVerticalSpeed(CharacterFlyMotionProfile flyProfile)
    {
        return flyProfile.InitialVelocityY + (flyProfile.ExtraAccelerationY * flyProfile.TotalTime);
    }

    private static string FormatCharacterFlyAnimationName(float animationVariant)
    {
        var index = (int)Math.Round(animationVariant);
        return index <= 0 ? "fly" : string.Format(CultureInfo.InvariantCulture, "fly{0:00}", index);
    }

    private static string FormatCharacterTakeoffAnimationName(float takeoffAnimationEnabled)
    {
        return takeoffAnimationEnabled == 0f ? "stdjumpup" : "takeoff";
    }

    private static float[] CreateCharacterMoveInfo(CharacterFlyMotionProfile flyProfile)
    {
        return
        [
            flyProfile.RiseInitialVelocityX,
            flyProfile.RiseInitialVelocityY,
            flyProfile.RiseAccelerationX,
            flyProfile.RiseAccelerationY,
            flyProfile.RiseExtraAccelerationX,
            flyProfile.RiseExtraAccelerationY,
            flyProfile.RiseTotalTime,
            flyProfile.InitialVelocityX,
            flyProfile.InitialVelocityY,
            flyProfile.AccelerationX,
            flyProfile.AccelerationY,
            flyProfile.ExtraAccelerationX,
            flyProfile.ExtraAccelerationY,
            flyProfile.TotalTime,
            CharacterMoveInfoNativeExtra,
            flyProfile.AnimationVariant,
            flyProfile.TakeoffAnimationEnabled
        ];
    }

    private static void WriteCharacterMoveInfo(PacketWriter writer, IReadOnlyList<float> moveInfo)
    {
        writer.WriteInt(moveInfo.Count);
        foreach (var value in moveInfo)
        {
            writer.WriteFloat(value);
        }
    }

    private static CharacterFlyMotionProfile ResolveCharacterFlyMotionProfile(IReadOnlyList<PlayerStore.PlayerState.GameIndependentTrinketItem> independentTrinkets)
    {
        var wing = independentTrinkets.Count > 0 ? independentTrinkets[0] : null;
        var wingResource = wing?.Resource ?? string.Empty;
        var tokens = EnumerateClientResourceTokens(wingResource).ToArray();
        var profile = CharacterWingFlightRules.Value.Resolve(tokens);
        return ApplyCharacterFlyTimeAttribute(profile, wing?.BackpackItem);
    }

    private static CharacterFlyMotionProfile ApplyCharacterFlyTimeAttribute(
        CharacterFlyMotionProfile profile,
        InventoryItem? backpackItem)
    {
        if (backpackItem?.Attributes is null)
        {
            return profile;
        }

        var resolvedProfile = profile;
        if (!string.IsNullOrWhiteSpace(profile.TimeAttribute))
        {
            var keys = profile.TimeAttribute.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length > 0 &&
                TryGetInventoryAttributeFirstNumberAny(backpackItem.Attributes, out var configuredTime, keys))
            {
                var resolvedTime = ClampPositiveFloat(configuredTime * profile.TimeAttributeScale, profile.TotalTime);
                if (profile.MinimumTime is { } minimumTime)
                {
                    resolvedTime = MathF.Max(minimumTime, resolvedTime);
                }

                if (profile.MaximumTime is { } maximumTime)
                {
                    resolvedTime = MathF.Min(maximumTime, resolvedTime);
                }

                resolvedProfile = resolvedProfile with { TotalTime = resolvedTime };
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.CooldownAttribute))
        {
            var keys = profile.CooldownAttribute.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length > 0 &&
                TryGetInventoryAttributeFirstNumberAny(backpackItem.Attributes, out var configuredCooldown, keys))
            {
                var resolvedCooldown = ClampNonNegativeFloat(configuredCooldown * profile.CooldownAttributeScale, profile.Cooldown);
                if (profile.MinimumCooldown is { } minimumCooldown)
                {
                    resolvedCooldown = MathF.Max(minimumCooldown, resolvedCooldown);
                }

                if (profile.MaximumCooldown is { } maximumCooldown)
                {
                    resolvedCooldown = MathF.Min(maximumCooldown, resolvedCooldown);
                }

                resolvedProfile = resolvedProfile with { Cooldown = resolvedCooldown };
            }
        }

        return resolvedProfile;
    }

    private static bool TryGetInventoryAttributeFirstNumberAny(
        IReadOnlyDictionary<string, double> attributes,
        out double value,
        params string[] keys)
    {
        foreach (var key in keys)
        {
            if (attributes.TryGetValue(key, out value))
            {
                return true;
            }

            foreach (var pair in attributes)
            {
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }
        }

        value = 0;
        return false;
    }

    private static IEnumerable<string> EnumerateClientResourceTokens(string clientResource)
    {
        if (string.IsNullOrWhiteSpace(clientResource))
        {
            yield break;
        }

        foreach (var rawPart in clientResource.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var token = rawPart.Trim().Trim('\'', '"');
            if (token.Length == 0)
            {
                continue;
            }

            yield return token;

            const string indieSuffix = "_indie";
            if (token.EndsWith(indieSuffix, StringComparison.OrdinalIgnoreCase))
            {
                yield return token[..^indieSuffix.Length];
            }
        }
    }

    private static IReadOnlyList<string> GetAvatarBlobParts(object? equipAvatar)
    {
        return AvatarBlobKeys
            .Select(key => GetAvatarPart(equipAvatar, key))
            .ToArray();
    }

    private static string GetAvatarPart(object? equipAvatar, string key)
    {
        if (equipAvatar is null)
        {
            return "{}";
        }

        if (equipAvatar is JsonElement jsonElement)
        {
            if (jsonElement.ValueKind == JsonValueKind.Object &&
                jsonElement.TryGetProperty(key, out var property))
            {
                return property.ValueKind == JsonValueKind.String
                    ? NormalizeAvatarPart(property.GetString())
                    : NormalizeAvatarPart(property.ToString());
            }

            return "{}";
        }

        if (equipAvatar is IReadOnlyDictionary<string, string> stringMap &&
            stringMap.TryGetValue(key, out var stringValue))
        {
            return NormalizeAvatarPart(stringValue);
        }

        if (equipAvatar is IReadOnlyDictionary<string, object?> objectMap &&
            objectMap.TryGetValue(key, out var objectValue))
        {
            return NormalizeAvatarPart(objectValue?.ToString());
        }

        var propertyInfo = equipAvatar.GetType().GetProperty(key);
        return propertyInfo is null
            ? "{}"
            : NormalizeAvatarPart(propertyInfo.GetValue(equipAvatar)?.ToString());
    }

    private static string NormalizeAvatarPart(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? "{}" : value!;
    }

    /// <summary>
    /// Packet111 is the local spawn/teleport frame. Its health word is the actor's full HP - the retail
    /// spawn frame ships the maximum (`6F 00 40 FC 08 00 00` = 2300) - and the client adopts that word
    /// as the actor's health, so the value written here is always the maximum. Turning it into a health
    /// update is what made the heals teleport (the frame also carries the position) and rewrote the
    /// client's max health (the bar read 1400/1400 after a heal). Use SendGameActorVitalsAsync to heal.
    /// </summary>
    private Task SendPacket111GameTeleportAsync(
        float x,
        float y,
        float z,
        float yaw,
        string source)
    {
        if (_currentGameRoom is null)
        {
            return Task.CompletedTask;
        }

        using var writer = new PacketWriter();
        _practiceRoomManager.ResetGameFallTracking(_currentGameRoom.RoomId, _localGameUid);
        var runtimeHealth = ResolveLocalRuntimeHealth(_currentGameRoom);
        var maxHealth = ResolveLocalRuntimeMaxHealth(_currentGameRoom);
        var healthWord = Math.Max(1, maxHealth);
        const short actorState = InitialGamePlayerActionStateFlags;
        const float actorFloat = 0f;

        writer.WriteShort(111);
        writer.WriteByte(_localGameUid);
        writer.WriteInt(healthWord);
        writer.WriteShort(actorState);
        writer.WriteFloat(actorFloat);
        writer.WriteFloat(x);
        writer.WriteFloat(y);
        writer.WriteFloat(z);
        writer.WriteFloat(yaw);
        for (var index = 0; index < GameLocalStateTrailingBytes; index++)
        {
            writer.WriteByte(0);
        }

        Log.Information(
            "Channel packet111 -> {Remote}: local teleport source={Source} localUid={LocalUid} healthWord={HealthWord} maxHealth={MaxHealth} runtimeHealth={RuntimeHealth} actorState={ActorState} actorFloat={ActorFloat} position=({X}, {Y}, {Z}) yaw={Yaw}",
            _remoteLabel,
            source,
            _localGameUid,
            healthWord,
            maxHealth,
            runtimeHealth,
            actorState,
            actorFloat,
            FormatProtocolFloat(x),
            FormatProtocolFloat(y),
            FormatProtocolFloat(z),
            FormatProtocolFloat(yaw));

        return SendGameSpawnWithVitalsAsync(writer, _currentGameRoom.RoomId, _localGameUid, healthWord);
    }

    private Task SendPacket111GameSpawnAsync(
        PracticeRoomManager.PracticeRoomSession room,
        string trigger = "local-spawn")
    {
        var member = GetLocalGameMember(room);
        var player = CreateGamePacketPlayer(
            room,
            new PracticeRoomManager.GamePlayerSnapshot(
                _localGameUid,
                member?.CharacterId ?? room.HostCharacterId,
                member?.CharacterName ?? room.HostName,
                null));

        return SendPacket111GameSpawnAsync(room, player, trigger);
    }

    private Task SendPacket111GameSpawnAsync(
        PracticeRoomManager.PracticeRoomSession room,
        GamePacketPlayer player,
        string trigger)
    {
        using var writer = new PacketWriter();
        if (UseLegacyMinimalPacket111Spawn)
        {
            var actorType = (short)player.Career;
            var legacyHealth = player.MaxHealth;

            writer.WriteShort(111);
            writer.WriteByte(player.Uid);
            writer.WriteInt(legacyHealth);
            writer.WriteShort(actorType);
            writer.WriteFloat(1f);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);
            writer.WriteFloat(0f);

            Log.Information(
                "Channel packet111 -> {Remote}: trigger={Trigger} uid={Uid} health={Health} actorType={ActorType} legacyMinimal=True",
                _remoteLabel,
                trigger,
                player.Uid,
                legacyHealth,
                actorType);

            return SendGameSpawnWithVitalsAsync(writer, room.RoomId, player.Uid, legacyHealth);
        }

        var health = player.MaxHealth;
        // Retail spawn 111 uses 0 in the word after HP for both players and AI.
        const short actorState = 0;
        // 官方 boss 图的出生帧里第 5 个 float 是 5.0（练习房是 0）。
        var spawnActorFloat = room.GameType == LobbyLevelCatalog.BossGameType && BossCombatCatalog.HasData
            ? BossCombatCatalog.Spawn.ActorFloat
            : 0f;
        var (spawnPositionX, spawnPositionY, spawnPositionZ, spawnYaw) = ResolveGameSpawnTransform(room, player.LastPosition);

        writer.WriteShort(111);
        writer.WriteByte(player.Uid);
        writer.WriteInt(health);
        writer.WriteShort(actorState);
        writer.WriteFloat(spawnActorFloat);
        writer.WriteFloat(spawnPositionX);
        writer.WriteFloat(spawnPositionY);
        writer.WriteFloat(spawnPositionZ);
        writer.WriteFloat(spawnYaw);
        for (var index = 0; index < GameLocalStateTrailingBytes; index++)
        {
            writer.WriteByte(0);
        }

        Log.Information(
            "Channel packet111 -> {Remote}: trigger={Trigger} uid={Uid} health={Health} actorState={ActorState} spawnActorFloat={SpawnActorFloat} spawnPosition=({SpawnPositionX}, {SpawnPositionY}, {SpawnPositionZ}) spawnYaw={SpawnYaw}",
            _remoteLabel,
            trigger,
            player.Uid,
            health,
            actorState,
            spawnActorFloat,
            spawnPositionX,
            spawnPositionY,
            spawnPositionZ,
            spawnYaw);

        return SendGameSpawnWithVitalsAsync(writer, room.RoomId, player.Uid, health);
    }

    private Task SendGameSpawnWithVitalsAsync(PacketWriter spawn, int roomId, byte uid, int spawnHealth)
    {
        // 111 rebuilds the client actor's state. Follow it with authoritative HP and shield
        // on every spawn, including the AI's delayed spawn and automatic respawns.
        if (!_practiceRoomManager.TryGetGameActorVitals(roomId, uid, out var vitals))
            vitals = new(spawnHealth, spawnHealth, 0, 0, 0f);
        return SendPayloadAsync(spawn.ToBuffer(), encrypt: true, followingPayload: BuildGameActorVitalsPayload(uid, vitals));
    }

    private static (float X, float Y, float Z, float Yaw) ResolveGameSpawnTransform(
        PracticeRoomManager.PracticeRoomSession room,
        PracticeRoomManager.GamePosition? position)
    {
        if (position.HasValue)
        {
            return (
                RawToWorldCoordinate(position.Value.XRaw),
                RawToWorldCoordinate(position.Value.YRaw),
                RawToWorldCoordinate(position.Value.ZRaw),
                position.Value.YawRaw.HasValue
                    ? position.Value.YawRaw.Value / 8192f
                    : 0f);
        }

        return ResolveSpawnPoint(room);
    }

    private static (float X, float Y, float Z, float Yaw) ResolveSpawnPoint(
        PracticeRoomManager.PracticeRoomSession room)
    {
        // 冒险远征用官方 packet111 里的出生点（LEVEL10001，x/y/z/yaw 都是世界坐标）。
        if (room.GameType == LobbyLevelCatalog.BossGameType && BossCombatCatalog.HasData)
        {
            var bossSpawn = BossCombatCatalog.Spawn;
            return (bossSpawn.X, bossSpawn.Y, bossSpawn.Z, bossSpawn.Yaw);
        }

        if (LobbyLevelCatalog.IsImported(room.LevelId) && AiNavigation.ForLevel(room.LevelId) is { } navigation)
        {
            var point = navigation.Points[navigation.Spawn(0, 0)];
            return (point.X, point.Y, point.Z, 0f);
        }

        // The reference server avoids the origin because some maps place dead-space
        // volumes there. Keep the spawn explicit until per-map spawn tables are decoded.
        return (-22f, 2f, 15f, 0f);
    }

    private void UpdateLocalGameSpawnPosition(
        PracticeRoomManager.PracticeRoomSession room,
        bool overwriteExisting,
        string trigger)
    {
        if (!overwriteExisting &&
            _practiceRoomManager.HasGamePosition(room.RoomId, _localGameUid))
        {
            return;
        }

        var position = _practiceRoomManager.GetBattleRoomSpawn(room.RoomId, _currentCharacterId);
        if (position is null)
        {
            var (x, y, z, _) = ResolveSpawnPoint(room);
            position = new PracticeRoomManager.GamePosition(
                WorldToRawCoordinate(x), WorldToRawCoordinate(y), WorldToRawCoordinate(z),
                null, null, null, DateTimeOffset.UtcNow);
        }

        var spawn = position.Value;
        if (overwriteExisting)
        {
            _practiceRoomManager.ResetGameFallTracking(room.RoomId, _localGameUid);
            _practiceRoomManager.UpdateGamePosition(room.RoomId, _localGameUid, spawn);
        }
        else
        {
            _practiceRoomManager.UpdateGamePositionIfMissing(room.RoomId, _localGameUid, spawn);
        }

        Log.Verbose(
            "Channel game position seed: trigger={Trigger} uid={Uid} position=({X},{Y},{Z}) overwrite={Overwrite}",
            trigger,
            _localGameUid,
            FormatProtocolFloat(RawToWorldCoordinate(spawn.XRaw)),
            FormatProtocolFloat(RawToWorldCoordinate(spawn.YRaw)),
            FormatProtocolFloat(RawToWorldCoordinate(spawn.ZRaw)),
            overwriteExisting);
    }

    private void UpdateLocalGamePositionFromActionPose(
        float originX,
        float originY,
        float originZ,
        short facing0Raw,
        short facing1Raw)
    {
        if (_currentGameRoom is null || _practiceRoomManager.TryGetBlastMotionPosition(_currentGameRoom, _localGameUid, out _))
        {
            return;
        }

        _practiceRoomManager.UpdateGamePosition(
            _currentGameRoom.RoomId,
            _localGameUid,
            new PracticeRoomManager.GamePosition(
                WorldToRawCoordinate(originX),
                WorldToRawCoordinate(originY),
                WorldToRawCoordinate(originZ),
                null,
                facing0Raw,
                facing1Raw,
                DateTimeOffset.UtcNow));
    }

    private PracticeRoomManager.PracticeRoomMember? GetLocalGameMember(PracticeRoomManager.PracticeRoomSession room)
    {
        if (_currentCharacterId > 0)
        {
            return room.Members.FirstOrDefault(member => member.CharacterId == _currentCharacterId);
        }

        return room.Members.FirstOrDefault(member => member.Host) ??
            room.Members.FirstOrDefault(member => member.CharacterId != 0);
    }

    private Task SendPacket16RoomEnterResultAsync(PracticeRoomManager.PracticeRoomSession? room, int resultCode)
    {
        using var writer = new PacketWriter();
        AvatarStarClientProtocol.WriteChannelRoomEnterResult(writer, room, resultCode);

        Log.Information(
            "Channel packet16 -> {Remote}: resultCode={ResultCode} contextId={ContextId} roomId={RoomId}",
            _remoteLabel,
            resultCode,
            room?.ContextId ?? 0,
            room?.RoomId ?? 0);

        return SendPacketAsync(writer);
    }

    private Task SendPacket19RoomInfoSyncAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        AvatarStarClientProtocol.WriteChannelRoomInfoSync(writer, room);

        Log.Information(
            "Channel packet19 -> {Remote}: contextId={ContextId} roomId={RoomId} currentClientNum={CurrentClientNum}",
            _remoteLabel,
            room.ContextId,
            room.RoomId,
            room.CurrentClientNum);

        return SendPacketAsync(writer);
    }

    private Task SendPacket18RoomClientListSyncAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        var populatedSlotCount = AvatarStarClientProtocol.WriteChannelRoomClientListSync(writer, room);

        Log.Information(
            "Channel packet18 -> {Remote}: contextId={ContextId} roomId={RoomId} populatedSlots={PopulatedSlots}",
            _remoteLabel,
            room.ContextId,
            room.RoomId,
            populatedSlotCount);

        return SendPacketAsync(writer);
    }

    private Task SendPacket17LeaveRoomAsync()
    {
        using var writer = new PacketWriter();
        writer.WriteShort(17);

        Log.Information("Channel packet17 -> {Remote}: leave-room ack", _remoteLabel);
        return SendPacketAsync(writer);
    }

    private Task SendPacket20RoomOptionChangeResultAsync(int resultCode)
    {
        using var writer = new PacketWriter();
        writer.WriteShort(20);
        writer.WriteInt(resultCode);

        Log.Information(
            "Channel packet20 -> {Remote}: resultCode={ResultCode}",
            _remoteLabel,
            resultCode);

        return SendPacketAsync(writer);
    }

    private Task SendPacket2RoomInfoChangedAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        AvatarStarClientProtocol.WriteChannelRoomInfoChanged(writer, room);

        Log.Information(
            "Channel packet2 -> {Remote}: contextId={ContextId} roomId={RoomId} roomName={RoomName}",
            _remoteLabel,
            room.ContextId,
            room.RoomId,
            room.RoomName);

        return SendPacketAsync(writer);
    }

    private Task SendPacket4RoomOptionChangedAsync(PracticeRoomManager.PracticeRoomSession room)
    {
        using var writer = new PacketWriter();
        AvatarStarClientProtocol.WriteChannelRoomOptionChanged(writer, room);

        Log.Information(
            "Channel packet4 -> {Remote}: contextId={ContextId} roomId={RoomId} roomName={RoomName}",
            _remoteLabel,
            room.ContextId,
            room.RoomId,
            room.RoomName);

        return SendPacketAsync(writer);
    }

    private Task SendPacket26SlotChangedAsync(
        PracticeRoomManager.PracticeRoomSession room,
        long characterId,
        byte slotIndex)
    {
        using var writer = new PacketWriter();
        AvatarStarClientProtocol.WriteChannelSlotChanged(writer, characterId, slotIndex);

        Log.Information(
            "Channel packet26 -> {Remote}: roomId={RoomId} characterId={CharacterId} slotIndex={SlotIndex}",
            _remoteLabel,
            room.RoomId,
            characterId,
            slotIndex);

        return SendPacketAsync(writer);
    }

    private async Task SendPacketAsync(PacketWriter writer)
    {
        await SendPayloadAsync(writer.ToBuffer(), encrypt: true);
    }

    private async Task SendPayloadAsync(byte[] payload, bool encrypt, byte[]? followingPayload = null)
    {
        // Deferred work (ability opens, entering-overlay retries, HUD refreshes) can outlive the
        // socket; drop those writes instead of throwing ObjectDisposedException on a dead client.
        if (_clientDisconnected)
        {
            return;
        }

        await _sendLock.WaitAsync();
        try
        {
            // Re-check under the lock: a disconnect may have landed while this sender was queued.
            if (_clientDisconnected)
            {
                return;
            }

            if (encrypt)
            {
                XorNetworkCodec.EncodeInPlace(payload.AsSpan(), ref _xorOutState);
            }

            await _sendPayloadAsync(payload);
            if (followingPayload is not null && !_clientDisconnected)
            {
                if (encrypt) XorNetworkCodec.EncodeInPlace(followingPayload.AsSpan(), ref _xorOutState);
                await _sendPayloadAsync(followingPayload);
            }
        }
        catch (ObjectDisposedException)
        {
            // The socket can be torn down between the disconnect callback and a deferred send (the
            // packet155 ability state reply, the entering-overlay retries, a HUD refresh). Treat it as
            // a disconnect instead of letting the exception surface as a send warning.
            _clientDisconnected = true;
            Log.Debug("Channel send skipped from {Remote}: socket already closed", _remoteLabel);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private enum ChannelState
    {
        AwaitClientSeed = 0,
        AwaitClientHello = 1,
        AwaitRoomEnter = 2,
        InRoom = 3,
        InGame = 4
    }
}
