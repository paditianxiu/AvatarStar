using System.Collections.Generic;

namespace AvatarStar.Server.Game;

/// <summary>
/// 任务详情（sys_quest_info）静态数据。
/// 全部逐字符取自正式服明文 lobby_151500.txt 的 SC #334/#336/#338/#340/#342，
/// 客户端点任务列表任意一条都会发 sys_quest_info id=xxx，之前本服没这个 handler，
/// 所以任务界面的条目点了像没反应。没有抓到的任务只回空 info，不编造描述和奖励。
/// </summary>
internal static class SysQuestData
{
    internal static readonly string SysQuestListPayload = "quests={{[\"id\"]=\"1002\",[\"name\"]=\"新兵上阵\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=1,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"1015\",[\"name\"]=\"卡片强化\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"1017\",[\"name\"]=\"宝石合成\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"1019\",[\"name\"]=\"化整为零\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3012\",[\"name\"]=\"包扎伤口\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=2,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3017\",[\"name\"]=\"努力奋战\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=2,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3022\",[\"name\"]=\"团战的真谛\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3023\",[\"name\"]=\"抢占山头\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3024\",[\"name\"]=\"先声夺人\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3025\",[\"name\"]=\"医术高超\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=4,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3055\",[\"name\"]=\"哇！原石！\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=1,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3056\",[\"name\"]=\"哇！强化材料！\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3147\",[\"name\"]=\"造型屋和造型卡\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=2,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3194\",[\"name\"]=\"收集与制造\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"N\"},{[\"id\"]=\"3212\",[\"name\"]=\"制造系统试试看\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3219\",[\"name\"]=\"幸存者就是胜利者\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=4,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3222\",[\"name\"]=\"歼灭他们\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=3,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3223\",[\"name\"]=\"一起打倒敌人\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=4,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"},{[\"id\"]=\"3226\",[\"name\"]=\"小心附近的狼人\",[\"resource\"]=\"null\",[\"type\"]=1,[\"minLevel\"]=4,[\"repeatDuration\"]=0,[\"coolDown\"]=0,[\"isAccepted\"]=\"N\",[\"canAccept\"]=\"Y\"}} t=\"1\"";

    internal static readonly Dictionary<string, string> Names = new()
    {
        ["1002"] = "新兵上阵",
        ["1015"] = "卡片强化",
        ["1017"] = "宝石合成",
        ["1019"] = "化整为零",
        ["3012"] = "包扎伤口",
        ["3017"] = "努力奋战",
        ["3022"] = "团战的真谛",
        ["3023"] = "抢占山头",
        ["3024"] = "先声夺人",
        ["3025"] = "医术高超",
        ["3055"] = "哇！原石！",
        ["3056"] = "哇！强化材料！",
        ["3147"] = "造型屋和造型卡",
        ["3194"] = "收集与制造",
        ["3212"] = "制造系统试试看",
        ["3219"] = "幸存者就是胜利者",
        ["3222"] = "歼灭他们",
        ["3223"] = "一起打倒敌人",
        ["3226"] = "小心附近的狼人",
    };

    internal static readonly Dictionary<string, string> CapturedInfo = new()
    {
        ["1002"] =
            @"id=""1002"" name=""新兵上阵"" resource=""null"" type=1 isAccepted=""N"" repeatDuration=0 objective={} info={{[""id""]=""2"",[""difficulty""]=1,[""description""]=""嘿,你！那个新兵蛋子……别四处看,就是你！拿着你的弹药包给我冲上阵去,点击\""开始游戏\"",选择\""战场\"",参加并完成一场战斗。去吧,别犹豫~"",[""objectiveDesc""]=""UI_mission_Quest_Objec_1002"",[""reward""]={{[""id""]=""2"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=7,[""unit""]=200,[""itemId""]=""1""},{[""id""]=""150"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""Y"",[""type""]=2,[""unit""]=100,[""itemId""]=""20"",[""unitType""]=2,[""resource""]=""smg_03"",[""occupation""]=1,[""grade""]=2},{[""id""]=""151"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""Y"",[""type""]=2,[""unit""]=100,[""itemId""]=""21"",[""unitType""]=2,[""resource""]=""machinegun_03"",[""occupation""]=2,[""grade""]=2},{[""id""]=""152"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""Y"",[""type""]=2,[""unit""]=100,[""itemId""]=""22"",[""unitType""]=2,[""resource""]=""sniperrifle_03"",[""occupation""]=4,[""grade""]=2},{[""id""]=""774"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""Y"",[""type""]=2,[""unit""]=100,[""itemId""]=""1017"",[""unitType""]=2,[""resource""]=""grenadelauncher_03"",[""occupation""]=8,[""grade""]=2}}}}",
        ["1015"] =
            @"id=""1015"" name=""卡片强化"" resource=""null"" type=1 isAccepted=""N"" repeatDuration=0 objective={} info={{[""id""]=""16"",[""difficulty""]=1,[""description""]=""每个造型卡上都有五个槽位,你可以在这些槽位上镶嵌宝石,来使自己获得更强的能力。在\""强化\""页签里的\""卡片镶嵌\""里,为你的造型卡镶嵌一颗宝石。注意,只有开过槽的位置上才能镶嵌宝石哦~"",[""objectiveDesc""]=""UI_mission_Quest_Objec_1015"",[""reward""]={{[""id""]=""238"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=3,[""unit""]=2,[""itemId""]=""56"",[""unitType""]=3,[""resource""]=""gem_01"",[""occupation""]=0,[""grade""]=1},{[""id""]=""267"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=3,[""unit""]=1,[""itemId""]=""55"",[""unitType""]=3,[""resource""]=""intensify_notch"",[""occupation""]=0,[""grade""]=3},{[""id""]=""296"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=7,[""unit""]=100,[""itemId""]=""1""}}}}",
        ["1017"] =
            @"id=""1017"" name=""宝石合成"" resource=""null"" type=1 isAccepted=""N"" repeatDuration=0 objective={} info={{[""id""]=""18"",[""difficulty""]=1,[""description""]=""颜色相同的宝石可以合成更高等级的宝石,在\""宝石合成\""页面中,合成出1枚宝石吧。注意,初始的宝石原石会随机合成出四种颜色宝石中的一种,此后相同色系的宝石可以合成出更高级别的同色系宝石。"",[""objectiveDesc""]=""UI_mission_Quest_Objec_1017"",[""reward""]={{[""id""]=""18"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=7,[""unit""]=1000,[""itemId""]=""1""},{[""id""]=""239"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=3,[""unit""]=2,[""itemId""]=""56"",[""unitType""]=3,[""resource""]=""gem_01"",[""occupation""]=0,[""grade""]=1}}}}",
        ["1019"] =
            @"id=""1019"" name=""化整为零"" resource=""null"" type=1 isAccepted=""N"" repeatDuration=0 objective={} info={{[""id""]=""20"",[""difficulty""]=1,[""description""]=""听说你很会整理背包？试试看把堆栈成组的东西拆分开来--在任何可以堆栈的物品上点击鼠标右键,选择\""拆分\"",看看有什么事情会发生。"",[""objectiveDesc""]=""UI_mission_Quest_Objec_1019"",[""reward""]={{[""id""]=""107"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=3,[""unit""]=10,[""itemId""]=""90"",[""unitType""]=3,[""resource""]=""bandage_02"",[""occupation""]=0,[""grade""]=2},{[""id""]=""123"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=7,[""unit""]=100,[""itemId""]=""1""}}}}",
        ["3012"] =
            @"id=""3012"" name=""包扎伤口"" resource=""null"" type=1 isAccepted=""N"" repeatDuration=0 objective={} info={{[""id""]=""91"",[""difficulty""]=1,[""description""]=""嘿！打起精神来,受点轻伤怕什么,赶紧用\""绷带\""包扎下。别小看了它的治疗效果,战斗中一点点生命值也可能影响整个战局。"",[""objectiveDesc""]=""UI_mission_Quest_Objec_3012"",[""reward""]={{[""id""]=""156"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=7,[""unit""]=100,[""itemId""]=""1""},{[""id""]=""261"",[""isVip""]=""N"",[""vipLevel""]=0,[""isElect""]=""N"",[""type""]=3,[""unit""]=10,[""itemId""]=""9"",[""unitType""]=3,[""resource""]=""bengdai"",[""occupation""]=0,[""grade""]=1}}}}",
    };
}
