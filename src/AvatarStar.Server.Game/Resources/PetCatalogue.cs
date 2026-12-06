namespace AvatarStar.Server.Game;

internal sealed record PetSpecies(int Sid, int PriceId, string Resource, string Name, string DisplayName,
    string Description, int Subtype, int Mood)
{
    internal const int InitialGrade = 4;
    internal const int GoldPrice = 1;
    internal string Icon(int grade) => $"{Resource}{grade:D2}";
}

internal static class PetCatalogue
{
    // The imported pet resources in the first page are registered by the client on its initial list request.
    internal static readonly PetSpecies[] Species =
    [
        new(23, 11, "dragon06", "{UI_datalist_timo}", "提利", "提利是阿瓦塔星球上善良可爱的居民，有着灵敏的嗅觉，尤其喜欢搜集稀有金属，并做成精美的饰品送给朋友和爱人。因此远征勇士们常常带着它寻找特殊的矿物，也可以在蓝魔机甲靠近时及时报警。虽然天生长得毛茸茸又憨厚可掬的样子，但其实小小的身体中蕴含着强大的本领。", 501, 100),
        new(31, 17, "dragon10", "{UI_datalist_banyunkuilei_cp10}", "搬运傀儡改装型CP10", "“范尼”教授真是个天才，远征军缴获的“搬运傀儡”竟然让他一改装就变得服服帖帖的了。看上去又乖巧又可爱，一点不像“巨颚奴役者”的帮凶。", 501, 100),
        new(106, 106, "dragon05", "{id_pet_breed_06}", "乔巴", "戴着粉色帽子的隐藏宠物，胆子小但很黏人。", 506, 78),
        new(107, 107, "dragon07", "{id_pet_breed_06}", "白帽", "戴白帽的魔法师宠物。", 506, 78),
        new(108, 108, "dragon09", "{id_pet_breed_06}", "驯鹿", "带鹿角的驯鹿宠物。", 506, 78),
        new(15, 5, "dragon02", "{id_pet_breed_dragon02}", "卡修斯", "卡修斯,战神联盟三巨头之一,代号\"诅咒之子\",它有着不平凡的身世、坚韧不屈的精神和强大无比的力量。", 501, 95),
        new(17, 7, "dragon03", "{id_pet_name_leixiaoyi_01}", "雷小伊", "在它可爱的外表下隐藏着惊人的实力。与电系守护神\"雷伊\"有着千丝万缕的联系。", 501, 100),
        new(37, 23, "dog01", "{id_pet_hashiqi}", "哈士奇", "我是个调皮蛋，每次我都就会趁主人不注意，偷溜出去，疯狂的跑，就连主人也抓不住我。我最喜欢主人摸我的肚皮，每次主人摸完我的肚皮，我都会舔一舔主人的手心，以示感谢。我是主人的好朋友，也是主人的好搭档，我能给主人带来无尽的快乐。", 506, 93),
        new(1, 1, "dragon", "{id_pet_breed_01}", "赤斑红龙", "传说在英格鲁-萨克逊文明时代有一种喜欢囤积和看守财宝的龙。\"赤斑红龙\"就是其中的一种。这可是个古老的物种,非常稀有。它的好奇心很重,容易冲动,能够飞行。如果你拥有了它,你便成为了它最珍贵的宝物,永远被它守护。", 501, 100),
        new(19, 9, "dragon04", "{id_pet_mika}", "咪卡", "米咔是来自外太空阿玛迪斯星球的神秘精灵，性格温和，是憨态可掬的光系精灵。通过精心培育后可超进化为米瑞斯。", 501, 100),
        new(27, 13, "dragon08", "{id_pet_dragon08}", "吉米啦", "几百年前，最后一个巫师吉米啦在配置毒药时不小心被猫抓伤，药粉见血封喉，巫师的英明从此画上句号，与世长辞。吉米啦不甘心就这样死去。尤其是不想放过那只该死的野猫。每到万圣节，她的鬼魂都会回到故居展开抓猫行动，抓到野猫后将魂魄附着在野猫体内，四处游荡庆祝胜利。", 501, 100),
        new(35, 21, "human01", "{id_pet_xiaohongmao}", "小红帽", "外婆给我织的红色帽子我最喜欢了！我一直戴着它，外婆生病了，我要去看她。“孩子，不要走小路，要沿着大路一直走。”这是妈妈对我的叮嘱。“小红帽”就是我，我是个听话懂事的好孩子。", 506, 100),
        new(3, 3, "bird", "{id_pet_breed_02}", "大嘴鸟", "请放心,这个\"大嘴鸟\"不会像鹦鹉那样多嘴,它是个爱慕虚荣小傻瓜。总希望有一天长出华丽的羽毛,挂上象征财富的宝石项链,戴上象征权势的金色王冠。希望你能让它梦想成真。", 502, 100),
        new(33, 19, "bird02", "{UI_abilities_baigeshangwei}", "白鸽上尉", "她就像一支白色的航标，在黑色的硝烟中闪耀。像纯洁的天使在战争的迷雾中穿行。让饱受战争创伤的人们找到和平的方向，让沐浴幸福阳光的人们随时警惕捍卫和平。", 502, 100),
        new(104, 104, "fish", "{id_pet_breed_03}", "花老虎鱼", "生活在阿瓦塔水域的花老虎鱼，性格温顺，喜欢跟着主人游动。", 501, 100),
        new(105, 105, "monster", "{id_pet_breed_04}", "小恶魔", "看起来凶巴巴的小恶魔，其实很黏人，喜欢跟在主人身后捣乱。", 501, 100),
    ];

    internal static PetSpecies? Find(int sid) => Array.Find(Species, pet => pet.Sid == sid);
}
