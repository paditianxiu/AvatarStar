namespace AvatarStar.Server.Game;

// The request uses the learned skill ID. The tooltip payload uses the system skill ID
// and the client text uses Lua decimal escapes for line breaks.
internal partial class GameClient
{
    private const string BossTipIronWall = """sid="103" level=1 type=1 occupation=-1 skills={{["id"]="103",["display"]="超耐磨-铁壁防御",["resource"]="defenseup",["level"]=1,["coolDown"]=0.0,["output"]=nil,["moveSpeed"]=nil,["distance"]=0.0,["criticalRate"]=nil,["criticalDamage"]=nil,["chantTime"]=nil,["duration"]=nil,["breakdown"]=nil,["description"]="该技能会在\"重伤\"状态下触发，减少受到的所有伤害，直到脱离\"重伤\"状态。\010(任何角色在生命值低于30%情况下都会进入\"重伤\"状态，通常会受到额外伤害。)",["effect"]="受到伤害减少：25%\010该副本技能是职业通用技能，并且可以同时在战场模式和冒险远征模式下使用。",["upgradeCost"]=1,["isActive"]="N"}}""";

    private const string BossTipHellFire = """sid="104" level=1 type=1 occupation=-1 skills={{["id"]="104",["display"]="超耐热-炼狱燃烧",["resource"]="fire",["level"]=1,["coolDown"]=0.0,["output"]=nil,["moveSpeed"]=nil,["distance"]=0.0,["criticalRate"]=nil,["criticalDamage"]=nil,["chantTime"]=nil,["duration"]=nil,["breakdown"]=nil,["description"]="生命值低于30%情况下，所有武器伤害提升，直到生命值恢复至30%以上，该buff消失。触发时进入自身一定范围内的敌方玩家会被施加持续失血的效果，持续一定时间。",["effect"]="武器伤害提升：20%\010单次失血量：敌方生命上限5%\010失血效果持续时间：8秒\010该副本技能是职业通用技能，并且可以同时在战场模式和冒险远征模式下使用。",["upgradeCost"]=1,["isActive"]="N"}}""";

    private const string BossTipBolt = """sid="137" level=1 type=1 occupation=-1 skills={{["id"]="137",["display"]="闪电光速",["resource"]="bolt",["level"]=1,["coolDown"]=0.0,["output"]=nil,["moveSpeed"]=nil,["distance"]=0.0,["criticalRate"]=nil,["criticalDamage"]=nil,["chantTime"]=nil,["duration"]=nil,["breakdown"]=nil,["description"]="生命值低于30%时，移动速度和治疗效果提升，并且在一定范围内提升队友的速度和治疗效果，直到生命值高于30%后Buff消失。",["effect"]="速度提升：6%  影响范围： 3米\010治疗效果增加：15%\010队友速度提升：5% 持续时间：10秒\010治疗效果增加：10%",["upgradeCost"]=1,["isActive"]="N"}}""";

    private const string BossTipEnergyBarrier = """sid="139" level=1 type=1 occupation=-1 skills={{["id"]="139",["display"]="能源壁垒",["resource"]="energybarrier",["level"]=1,["coolDown"]=0.0,["output"]=nil,["moveSpeed"]=nil,["distance"]=0.0,["criticalRate"]=nil,["criticalDamage"]=nil,["chantTime"]=nil,["duration"]=nil,["breakdown"]=nil,["description"]="生命值低于30%时，自身生成一个护盾，护盾吸收一定伤害后，对自身周围的所有敌方玩家造成伤害。",["effect"]="护盾血量：400  影响范围： 4米\010伤害：400",["upgradeCost"]=1,["isActive"]="N"}}""";

    /// <summary>副本技能 id（skill_list bossList 的 id）→ 详情页回包；非副本技能返回 null。</summary>
    private static string? ResolveBossSkillTipPayload(int skillId) => skillId switch
    {
        35 => BossTipIronWall,
        36 => BossTipHellFire,
        57 => BossTipBolt,
        92 => BossTipEnergyBarrier,
        _ => null
    };
}
