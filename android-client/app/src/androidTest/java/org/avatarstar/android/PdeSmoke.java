package org.avatarstar.android;

import android.app.Activity;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.MotionEvent;
import android.view.View;
import java.util.ArrayList;
import java.io.File;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.Map;
import android.util.Log;

public class PdeSmoke extends ResumeSmoke {
    // A starter appearance in the same format returned by the game server.
    private static final String APPEARANCE = """
            {skin="{'onecolor_skin',1,-1,1,206,165,135}",
             eye="{'seven_eye',2,0.149387,-0.154003,0,0.885843,0.885843,-0.149387,-0.154003,0,0.885843,0.885843,3,0,0,0,42,87,64,140,87,103}",
             mouth="{'seven_mouth',3,0.00136006,-0.0307693,0,2.01155,1.00577,2,0,0,2,180,55,54}",
             nose='{}',ear='{}',beard='{}',hair="{'jadesamurai01_hair_lod0',7,-1,3,32,52,42,24,28,26,210,176,92}",
             helmet='{}',underwear='{}',
             outerwear="{{'jadesamurai_outerwear',10,1,3,34,114,83,24,50,41,210,176,92}}",
             trousers="{{'jadesamurai_trousers',11,0,3,34,114,83,24,50,41,210,176,92}}",
             glove="{{'jadesamurai_glove',12,2,3,34,114,83,24,50,41,210,176,92}}",
             shoes="{{'jadesamurai_shoes',13,3,3,34,114,83,24,50,41,210,176,92}}",
             decal='{}',movable='{}',immobile='{}',immobileUp='{}',immobileDown='{}'}
            """;

    static final String PILOT = """
            {skin="{'onecolor_skin',1,-1,1,240,181,142}",
             eye="{'feixingyuan_eye',2,0.149387,-0.154003,0,1,1,-0.149387,-0.154003,0,1,1,0}",
             mouth="{'feixingyuan_mouth',3,0,0,0,2,1,2,0,0,0,180,55,54}",
             nose="{'feixingyuan_nose',4,0,0,0,2,2,1,53,30,22}",ear='{}',beard='{}',
             hair="{'airforce_hair_lod0',7,-1,2,255,196,20,193,64,82}",
             helmet="{'feixy_helmet_lod0',8,-1,3,132,49,41,20,18,19,197,48,8}",underwear='{}',
             outerwear="{{'airforce_outerwear',10,1,3,134,79,47,92,44,23,40,108,154}}",
             trousers="{{'airforce_trousers',11,0,3,210,147,54,201,60,39,40,108,154}}",glove='{}',
             shoes="{{'airforce_shoes',13,3,2,186,111,56,242,223,179}}",
             decal='{}',movable='{}',immobile='{}',immobileUp='{}',immobileDown='{}'}
            """;
    private static final String HANA = """
            {skin="{'custom_hana_hidden_skin',1,-1,0,255,255,255,0,0,0,0,0,0}",
             eye='',mouth='',nose='',ear='',beard='',
             hair="{'custom_hana_body_lod0',7,0,0,255,255,255,255,255,255,255,255,255}",
             helmet="{'custom_hana_head_lod0',8,0,0,255,255,255,255,255,255,255,255,255}",
             underwear='',outerwear='',trousers='',glove='',shoes='',decal='',movable='',
             immobile='',immobileUp='',immobileDown=''}
            """;

    private static final java.util.List<String> AVATAR_PARTS = java.util.List.of(
            "skin", "eye", "mouth", "nose", "ear", "beard", "hair", "helmet", "underwear", "outerwear",
            "trousers", "glove", "shoes", "decal", "movable", "immobile", "immobileUp", "immobileDown");
    private static final File PDE_DIRECTORY = new File("/storage/emulated/0/Download/AvatarStar-Android/");
    private static final String SHOP_PAGE = """
            t=2;st=0;modulus=0;page=%d;pages=2;items={
                {sid=110,display='测试商品 %d',resource='fca_ak47',type=2,subtype=1,grade=4,level=1,occupation=0,price={
                    {priceId=11,currency=1,unitType=2,unit=3,price=120,rebatePrice=0,sellState=2,isGive=false,isRenew=false},
                    {priceId=12,currency=2,unitType=2,unit=3,price=80,rebatePrice=0,sellState=2,isGive=true,isRenew=false}}},
                {sid=111,display='第二件商品',resource='fca_ak47',type=2,subtype=1,grade=2,level=99,occupation=0,price={
                    {priceId=13,currency=1,unitType=2,unit=1,price=50,rebatePrice=0,sellState=2,isGive=false,isRenew=false}}}}
            """;

    private boolean benchmarkCocos;

    @Override public void onCreate(Bundle arguments) {
        benchmarkCocos = "true".equals(arguments.getString("benchmark_cocos"));
        super.onCreate(arguments);
    }

    @Override public void onStart() {
        if (testResume) { super.onStart(); return; }
        Bundle result = new Bundle();
        try {
            var context = getTargetContext();
            byte[] compat;
            try (var asset = context.getAssets().open("ui_compat.lua")) { compat = MainActivity.readAsset(asset); }
            var rpcCalls = new ArrayList<String>();
            var createAttempts = new ArrayList<java.util.Map<String, String>>();
            boolean[] pushRoomUpdate = {false};
            int[] activeRole = {0};
            var movement = new ArrayList<BattleMotion.Sample>();
            var shots = new ArrayList<BattleScene.Shot>();
            var weaponAudio = new ArrayList<String>();
            var peerChannel = newPeerFixture();
            var loadouts = java.util.List.of(battleEquipment(1, 30), battleEquipment(6, 30),
                    battleEquipment(13, 30), battleEquipment(1, 0));
            int[] loadout = {0};
            var weapons = new ArrayList<Integer>();
            var reloadRequests = new ArrayList<Integer>();
            var quickUses = new ArrayList<Integer>();
            var placements = new ArrayList<byte[]>();
            float[] motion = {1, 3.3f, 0, 1, 0, 2, 1.2f, 8, 0, 0, 0, 2.4f, 0, 8, 1, 0, 0};
            var utility = battleUtilities("wing23_indie");
            check("wing23_indie".equals(utility.device().get("model")) && !utility.device().containsKey("motion"),
                    "SC103 can carry the equipped wing with no flight parameters");
            var invalidMotion = motion.clone();
            invalidMotion[1] = Float.NaN;
            check(utility.device().equals(battleUtilities("wing23_indie", invalidMotion).device()),
                    "an invalid SC103 flight block still keeps the equipped model");
            var sharedWing = battleUtilities("'wing30_indie','wing29','wing29'", motion);
            check(sharedWing.device().get("motion") instanceof java.util.Map<?, ?> values && values.size() == 17,
                    "SC103 reads the full flight profile");
            checkJumpFlightInput();
            check(sharedWing.device().get("model").equals("wing30_indie")
                    && sharedWing.device().get("animation").equals("wing29"), "wing model and animation are independent");
            var utilityEquipment = new java.util.LinkedHashMap<>(utility.equipment());
            var activations = new java.util.LinkedHashMap<Integer, Integer>();
            var effects = new java.util.LinkedHashMap<Integer, Object>();
            var placedSkills = new java.util.LinkedHashMap<Integer, Object>();
            boolean[] withUtilities = {false};
            int[] health = {2522};
            var clips = new java.util.LinkedHashMap<Integer, Object>();
            checkBattleClipPackets();
            var savedAppearances = new ArrayList<java.util.Map<String, String>>();
            int[] dialogId = {0};
            String[] dialogMessage = {""};
            var remembered = new RememberedLogin(context, "smoke-remembered-login");
            remembered.clear();
            remembered.save("saved-fixture", "fixture-only-测试");
            check(new RememberedLogin(context, "smoke-remembered-login").load().get("password")
                    .equals("fixture-only-测试"), "encrypted login restores in a new instance");
            var audioContext = new android.content.ContextWrapper(context) {
                @Override public android.content.SharedPreferences getSharedPreferences(String name, int mode) {
                    return super.getSharedPreferences("smoke-" + name, mode);
                }
            };
            var audio = new PdeAudio(audioContext, PDE_DIRECTORY);
            audio.muted("music", false);
            audio.muted("sound effect", false);
            audio.volume("music", 30);
            audio.volume("sound effect", 30);
            audio.foreground(true);
            try (var ui = new ScriptUi((command, args) -> switch (command) {
                case "audio_music" -> { audio.music(args.get(0)); yield true; }
                case "audio_effect" -> { audio.effect(args.get(0)); yield true; }
                case "audio_weapon" -> {
                    boolean play = Boolean.parseBoolean(args.get(1));
                    if (play) weaponAudio.add(args.get(0));
                    audio.weapon(args.get(0), play);
                    yield true;
                }
                case "audio_stop_effect" -> { audio.stopEffect(args.get(0)); yield true; }
                case "audio_get_volume" -> audio.volume(args.get(0));
                case "audio_get_mute" -> audio.muted(args.get(0));
                case "audio_volume" -> { audio.volume(args.get(0), (int) Double.parseDouble(args.get(1))); yield true; }
                case "audio_mute" -> { audio.muted(args.get(0), Boolean.parseBoolean(args.get(1))); yield true; }
                case "login_saved" -> remembered.load();
                case "login_forget" -> { remembered.clear(); yield true; }
                case "login" -> {
                    rpcCalls.add("login");
                    if (Boolean.parseBoolean(args.get(2))) remembered.save(args.get(0), args.get(1));
                    yield true;
                }
                case "logout", "close_dialog" -> true;
                case "dialog" -> { dialogId[0] = Integer.parseInt(args.get(0)); dialogMessage[0] = args.get(1); Log.i(ScriptUi.TAG, "Lua dialog: " + args.get(1)); yield true; }
                case "logout_character" -> {
                    rpcCalls.add(command);
                    activeRole[0] = 0;
                    yield true;
                }
                case "enter_lobby" -> {
                    activeRole[0] = Integer.parseInt(args.get(0));
                    rpcCalls.add("enter_lobby:" + activeRole[0]);
                    yield true;
                }
                case "room_list" -> {
                    rpcCalls.add("room_list");
                    yield roomListFixture(rpcCalls.stream().filter("room_list"::equals).count() <= 3);
                }
                case "room_create" -> {
                    rpcCalls.add("room_create");
                    check(!args.get(0).isBlank() && args.get(3).equals("kTeamDead"), "original modal submits room options: " + args);
                    if (activeRole[0] == 102) check(!args.get(4).equals("8"), "capacity dropdown made its selection: " + args);
                    yield practiceSnapshot(args.get(0), activeRole[0] == 101 ? "烟雾测试" : "原版测试", activeRole[0]);
                }
                case "room_enter" -> {
                    if (args.get(0).equals("65538")) {
                        check(args.get(1).equals("wrong"), "password reaches the room join request");
                        yield java.util.Map.of("result", 2);
                    }
                    check(args.equals(java.util.List.of("65537", "")), "join passes the selected UID and password: " + args);
                    rpcCalls.add("room_enter");
                    yield rpcCalls.stream().filter("room_enter"::equals).count() == 1
                            ? java.util.Map.of("result", 1) : practiceSnapshot("B 练习房");
                }
                case "room_leave" -> { rpcCalls.add(command); yield true; }
                case "room_game" -> {
                    rpcCalls.add("game_" + args.get(0));
                    if (args.get(0).equals("weapon")) weapons.add(Integer.parseInt(args.get(1)));
                    if (args.get(0).equals("reload")) reloadRequests.add(Integer.parseInt(args.get(1)));
                    if (args.get(0).equals("quick_slot")) quickUses.add(Integer.parseInt(args.get(1)));
                    yield true;
                }
                case "room_place_skill" -> {
                    placements.add(PracticeRoomChannel.placementPacket(Integer.parseInt(args.get(0)),
                            Float.parseFloat(args.get(1)), Float.parseFloat(args.get(2)), Float.parseFloat(args.get(3))));
                    yield true;
                }
                case "room_poll" -> {
                    if (rpcCalls.contains("game_leave")) {
                        var update = new java.util.LinkedHashMap<>(practiceSnapshot("B 练习房", "退局后的房间成员"));
                        update.put("replies", java.util.Map.of("leftGame", true));
                        yield update;
                    }
                    if (pushRoomUpdate[0]) {
                        pushRoomUpdate[0] = false;
                        yield practiceSnapshot("B 练习房", "战斗中的房间成员");
                    }
                    if (rpcCalls.contains("game_start")) {
                        var battle = new java.util.LinkedHashMap<String, Object>();
                        battle.put("level", "level17");
                        battle.put("mode", "kTeamDead");
                        battle.put("loadReady", true);
                        if (rpcCalls.contains("game_loaded")) {
                            battle.put("x", -12); battle.put("y", .199); battle.put("z", 15); battle.put("yaw", 1.57);
                            battle.put("equipment", loadouts.get(loadout[0]));
                            battle.put("reloadedClips", new java.util.LinkedHashMap<>(clips));
                            if (withUtilities[0]) {
                                battle.put("equipment", new java.util.LinkedHashMap<>(utilityEquipment));
                                battle.put("backDevice", utility.device());
                                battle.put("activations", new java.util.LinkedHashMap<>(activations));
                            }
                            battle.put("effects", new java.util.LinkedHashMap<>(effects));
                            battle.put("placedSkills", new java.util.LinkedHashMap<>(placedSkills));
                            battle.put("spawned", true); battle.put("spawnRevision", withUtilities[0] ? 2 : 1);
                            battle.put("health", health[0]);
                            battle.put("red", 1); battle.put("blue", 2); battle.put("time", 4);
                            battle.put("ping", 47);
                        }
                        var peerWeapons = peerChannel.poll().get("peerWeapons");
                        if (peerWeapons != null) yield java.util.Map.of("battle", battle, "peerWeapons", peerWeapons);
                        yield java.util.Map.of("battle", battle);
                    }
                    yield java.util.Map.of();
                }
                case "rpc" -> switch (args.get(0)) {
                    case "get_occupation_properties" -> LuaData.read("""
                            characterList={
                                {description='UI_profession_Guardian_desc'},
                                {description='UI_profession_Gunner_desc'},
                                {description='UI_profession_Assassin_desc'},
                                {description='UI_profession_Biochemical_desc'},
                                {description='UI_profession_Samurai_desc'}}
                            """);
                    case "sysavatar_list" -> {
                        check(param(args, "sysCharacterId", "").equals("5"), "creation requests the selected profession's presets");
                        try (var preset = getContext().getAssets().open("5_samurai.lua")) {
                            yield LuaData.read(new String(MainActivity.readAsset(preset), StandardCharsets.UTF_8));
                        }
                    }
                    case "player_create" -> {
                        createAttempts.add(ScriptUi.rpcArguments(args));
                        yield createAttempts.size() == 1
                                ? LuaData.read("ok=0;error='character name already exists'")
                                : LuaData.read("ok=1");
                    }
                    case "player_list" -> {
                        var roster = LuaData.read("""
                                lastPid=101;characters={
                                    {id=101,name='烟雾测试',occupation=0,level=12,freezeTime=-1,equipAvatar=%s},
                                    {id=102,name='原版测试',occupation=1,level=8,freezeTime=-1,equipAvatar=%s},
                                    {id=103,name='整身时装测试',occupation=2,level=8,freezeTime=-1,equipAvatar=%s}}
                                """.formatted(APPEARANCE, PILOT, HANA));
                        if (createAttempts.size() == 2) {
                            var created = createAttempts.get(1);
                            var appearance = new java.util.LinkedHashMap<String, String>();
                            for (String part : AVATAR_PARTS) appearance.put(part, created.get(part));
                            var characters = new java.util.LinkedHashMap<Object, Object>(
                                    (java.util.Map<?, ?>) roster.get("characters"));
                            characters.put(4L, java.util.Map.of("id", 104, "name", created.get("name"),
                                    "occupation", 4, "level", 1, "freezeTime", -1, "equipAvatar", appearance));
                            roster.put("characters", characters);
                        }
                        yield roster;
                    }
                    case "player_detail", "player_info" -> LuaData.read("""
                            player={id=%d,name='%s',occupation=%d,level=30,gp=100,mb=10,tb=10,tk=10,
                                tutorial=0,exp=0,expNextLevel=100,newMail=false,isOpenPet='N',isInGuild='N',
                                isAvoidDisturb='N',isCheckin=false,isNoSpeak=false,hookNum=0,halfQuitNum=0,
                                rankType=1,rankLevel=1,configList=false,inviteList={},inviteTeamMemberList={},
                                buffs={},vipLevel=0,isTrialedVip=false,isTrialingVip=false,isTrialedVipTip=false,
                                sysTimeNow=0,beginNoSpeakTime=0,endNoSpeakTime=0,silencedReason='',timeOnline=0,
                                isGetPrize=false,equips={{type=1,itemid=303,itemId=303,pid=303,
                                    resource='wing23_indie',grade=5,subtype=102,subType=102,unit=300,unitType=4,
                                    quantity=1,level=10,occupation=0}},equipAvatar=%s,avatarSkill={skillId=0,level=0,resource=''},
                                guildName='',winNum=0,killNum=0,maxCombo=0,mvpNum=0,totalNum=0,passNum=0,passPoint=0,
                                battlePoint=0,sword=0,mvp=0,rankPoint=0,expCurrentLevelOffset=0,expNextLevelOffset=100,
                                cureQuantity=0,cureQuantity_p=0,cureQuantity_v=0,recoveryCapacity=0,recoveryCapacity_p=0,
                                recoveryCapacity_v=0,armor=0,armor_p=0,armor_v=0,arp=0,arp_p=0,arp_v=0,
                                stamina=0,stamina_p=0,stamina_v=0,life=2000,avatarId=0,avatarPid=0,avatarSysId='0',
                                position=1,equipAvatarGrade=1,avatarSubType=1}
                            giveTime=0
                            """.formatted(activeRole[0], activeRole[0] == 101 ? "烟雾测试" : "原版测试",
                            activeRole[0] == 101 ? 0 : 1,
                            (activeRole[0] == 101 || param(args, "playerId", "102").equals("101")) ? APPEARANCE : PILOT));
                    case "player_ranking_list" -> LuaData.read("""
                            page=1;pageCount=1;rankingList={
                              {playerId=101,playerName='烟雾测试',playerLevel=12,occupation=0,rankType=1,rankLevel=1,vipLevel=0,ranking=1,battleForce=9,battlePoint=10,ventureForce=1},
                              {playerId=102,playerName='原版测试',playerLevel=30,occupation=1,rankType=1,rankLevel=1,vipLevel=0,ranking=2,battleForce=8,battlePoint=9,ventureForce=1}}
                            """);
                    case "item_info" -> LuaData.read("""
                            slots={{type=1},{type=2,{itemid='202',resource='fca_ak47',grade=1,subType=101,refitLevel=0}}};
                            equips={{type=1,itemid=303,itemId=303,pid=303,resource='wing23_indie',grade=5,subtype=102,subType=102,unit=300,unitType=4,quantity=1,level=10,occupation=0}}
                            """);
                    case "player_equip" -> { rpcCalls.add(args.get(0)); yield LuaData.read("ok=1"); }
                    case "slot_get" -> LuaData.read("slots={{slot=1,pid=202,type=2,subtype=101,grade=1,quantity=1,resource='fca_ak47'}}");
                    case "player_battle_force_get" -> LuaData.read("pf=0;wf=0;bwf=0;cv=0;ev=0;pv=0;wv=0;bf=0;abf=0;vf=0;vbf=0;petv=0;petforce=0");
                    case "storage_storage_list" -> {
                        int page = Integer.parseInt(param(args, "p", "1"));
                        String type = param(args, "t", "1");
                        rpcCalls.add("storage_storage_list:" + type + ":" + page);
                        if (type.equals("6")) yield LuaData.read("page=1;pages=1;items={}");
                        if (type.equals("5")) {
                            String metadata = "type=5,subType=1,grade=1,unitType=1,unit=1,level=1,isEquip='N',isLock=0,";
                            if (page == 2) yield LuaData.read("page=2;pages=2;items={{slot=1,pid=511,position=0,"
                                    + metadata + "avatar=" + APPEARANCE + "}}");
                            yield LuaData.read("page=1;pages=2;items={{slot=1,pid=501,position=1," + metadata
                                    + "avatar=" + PILOT + "},{slot=2,pid=502,position=2," + metadata
                                    + "avatar=" + PILOT + "},{slot=10,pid=510,position=0," + metadata + "avatar=" + HANA + "}}");
                        }
                        if (type.equals("3")) yield LuaData.read("page=1;pages=1;items={{slot=1,pid=401,type=3,subtype=400,category=4,resource='baoxiang_huwei',grade=1,quantity=1,unit=1,level=1,occupation=0,isEquip='N',isLock=0}}");
                        if (page == 2) yield LuaData.read("page=2;pages=2;items={}");
                        yield LuaData.read("page=1;pages=2;items={{slot=1,pid=201,type=2,subtype=101,resource='fca_ak47',grade=4,quantity=1,level=1,occupation=0,isEquip='N',isBind='N',canUnbind='N',isLock=false},{slot=2,pid=203,type=2,subtype=1,resource='fca_ak47',grade=4,quantity=1,level=99,occupation=0,isEquip='N',isNew=false,isLock=0}}");
                    }
                    case "sys_checkin_list" -> LuaData.read("sysItemDate=1796659200;isCheckin='N';days={};checkins={}");
                    case "sys_avatar_part_get" -> {
                        int page = Integer.parseInt(param(args, "p", "1"));
                        int part = Integer.parseInt(param(args, "partId", "1"));
                        String[] values = switch (part) {
                            case 2 -> new String[]{"'feixingyuan_eye',3,40,25,25,60,96,150,224,232,236"};
                            case 5 -> new String[]{"'avatar_ear',1,3,210,172,148,196,158,138,176,138,120"};
                            case 6 -> new String[]{"'dragon_beard',1,62,50,44"};
                            case 10 -> new String[]{"'airforce_outerwear',3,134,79,47,92,44,23,40,108,154",
                                    "'jadesamurai_outerwear',3,34,114,83,24,50,41,210,176,92"};
                            case 14 -> new String[]{"'aixin_decal',1,255,210,220"};
                            case 15 -> new String[]{"'cube01_trinket',1,250,100,30"};
                            default -> new String[0];
                        };
                        if (part != 1) {
                            int position = Integer.parseInt(param(args, "sysAvatarPartId", "0"));
                            var items = new java.util.StringJoiner(",");
                            for (int i = 0; i < values.length; i++)
                                items.add("{id=" + (i + 1) + ",value={" + values[i] + "}}");
                            yield LuaData.read("page=1;pages=1;position=" + position + ";list={" + items + "}");
                        }
                        String[] skins = {"avatar_skin", "bee_skin", "bingren_skin", "caizhi01_skin", "caizhi02_skin",
                                "caizhi03_skin", "chouxiang01_skin", "chouxiang02_skin", "chouxiang03_skin", "chouxiang04_skin",
                                "chouxiang05_skin", "chouxiang06_skin", "chouxiang07_skin", "chouxiang11_skin", "chouxiang12_skin"};
                        var items = new java.util.StringJoiner(",");
                        if (page == 1) {
                            for (int i = 0; i < skins.length; i++) {
                                items.add("{id=" + (i + 1) + ",value={'" + skins[i] + "',1,214,176,152}}");
                            }
                        } else items.add("{id=16,value={'huwen_skin',1,214,176,152}}");
                        yield LuaData.read("page=" + page + ";pages=3;position=0;list={" + items + "}");
                    }
                    case "sys_avatar_pose_list" -> LuaData.read("list={{position=1,poseId='2',resource='Custom_01'}};price={{currency=4,num=149}}");
                    case "player_avatar_save" -> {
                        savedAppearances.add(ScriptUi.rpcArguments(args));
                        yield LuaData.read("ok=1");
                    }
                    case "box_prize_list" -> LuaData.read("list={{type=2,subType=1,resource='fca_ak47',grade=4,unitType=3,unit=2,prizeId=501}}");
                    case "box_info" -> LuaData.read("boxResource='baoxiang_huwei';keyResource='tong';boxNum=1;keyNum=1;boxName='测试宝箱';keyName='测试钥匙';boxCategory=4;price=0;currentPoint=0;maxPoint=10;pointList={}");
                    case "box_open" -> {
                        rpcCalls.add("box_open:" + param(args, "playerItemId", ""));
                        yield LuaData.read("list={{type=2,subType=1,resource='fca_ak47',grade=4,quantity=2,prizeId=501},{type=7,id=1,quantity=100}}");
                    }
                    case "store_list", "player_item_list", "storage_list", "get_freshman_item_list" -> LuaData.read("page=1;pages=1;items={}");
                    case "shop_item_list" -> {
                        int number = 1;
                        for (int i = 1; i + 1 < args.size(); i += 2) {
                            if (args.get(i).equals("p")) number = Integer.parseInt(args.get(i + 1));
                        }
                        yield LuaData.read(SHOP_PAGE.formatted(number, number));
                    }
                    case "mail_list" -> LuaData.read("page=1;pages=1;list={emails={}};items={};total=0");
                    case "sys_quest_list", "player_quest_list" -> LuaData.read("quests={}");
                    default -> { Log.i(ScriptUi.TAG, "Unconfigured fixture RPC: " + args.get(0)); yield LuaData.read("ok=1"); }
                };
                case "load_action_profile" -> "list = {right = 'L', sensitivity = 1.1}";
                case "save_action_profile" -> true;
                default -> throw new IOException(command);
            }, movement::add, shots::add, false, peerChannel::remotePlayers)) {
                var frame = ui.open(PDE_DIRECTORY, compat);
                check(frame.phase().equals("login"), "login script");
                ScriptUi.Scene loginFrame = frame;
                check(widget(frame, "player").text().equals("saved-fixture"), "remembered account in PDE login");
                check(widget(frame, "password").password() && widget(frame, "password").text().equals("fixture-only-测试"),
                        "remembered password appears in the masked control");
                frame = tap(ui, frame, "remember_login");
                check(remembered.load().isEmpty(), "unchecking remember clears the saved credentials");
                frame = tap(ui, frame, "remember_login");
                ui.step("input", widget(frame, "player").id(), "fixture");
                ui.step("input", widget(frame, "password").id(), "fixture");
                ui.step("click", widget(frame, "btn_login").id(), null);
                frame = ui.step("frame", 0, null);
                check(remembered.load().get("account").equals("fixture"), "login stores opt-in credentials");
                remembered.clear();
                check(frame.phase().equals("state_select_character"), "character script");
                check(frame.backdrop() != null, "original character backdrop");
                check(frame.preview() != null, "GLES draw from original AvatarStar meshes");
                var preview = frame.preview();
                int opaque = 0;
                for (int y = 0; y < preview.getHeight(); y += 4) {
                    for (int x = 0; x < preview.getWidth(); x += 4) {
                        if ((preview.getPixel(x, y) >>> 24) != 0) opaque++;
                    }
                }
                check(opaque > 100, "preview has non-transparent geometry: " + opaque);
                android.os.SystemClock.sleep(240);
                frame = ui.step("timer", 0, Long.toString(android.os.SystemClock.uptimeMillis()));
                check(frame.preview() != null && !preview.sameAs(frame.preview()), "PDE animation deforms the original mesh");
                try (var png = context.openFileOutput("pde-preview-smoke.png", 0)) {
                    preview.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, png);
                }
                check(widget(frame, "name_1").text().equals("烟雾测试"), "original roster callback");
                frame = tap(ui, frame, "btn_create");
                var professionNames = new java.util.HashSet<String>();
                var professionPortraits = new java.util.HashSet<android.graphics.Bitmap>();
                long professionTime = SystemClock.uptimeMillis();
                for (int job = 1; job <= 5; job++) {
                    if (job != 1) frame = tap(ui, frame, "btn_job_" + job);
                    check(widget(frame, "btn_beginCreat").click(), "PDE enables creation for profession " + job);
                    for (int tick = 0; tick < 35; tick++) {
                        frame = ui.step("timer", 0, Long.toString(professionTime += 42));
                    }
                    var portrait = widget(frame, "jobPho");
                    var title = widget(frame, "jobTiao");
                    var name = widget(frame, "suit_job_name");
                    var description = widget(frame, "suit_job_exh");
                    check(portrait.bitmap() != null && professionPortraits.add(portrait.bitmap())
                                    && android.graphics.Color.alpha(portrait.background()) == 255,
                            "profession " + job + " shows its own fully faded-in PDE portrait");
                    check(title.bitmap() != null && title.h() > 0 && android.graphics.Color.alpha(title.background()) == 255,
                            "profession " + job + " renders its original animated title");
                    check(!name.text().isEmpty() && professionNames.add(name.text()) && !description.text().isEmpty()
                                    && !description.text().startsWith("UI_") && android.graphics.Color.alpha(description.textColor()) == 255,
                            "profession " + job + " displays its localized name and description");
                    check(widget(frame, "par_1_1").bitmap() != null, "profession attribute icons");
                    if (job == 1) capture(frame, "pde-profession-smoke.png");
                }
                frame = tap(ui, frame, "btn_beginCreat");
                frame = tap(ui, frame, "suit_sex_2");
                frame = tap(ui, frame, "suit_part_right_1");
                frame = tap(ui, frame, "suit_part_right_4");
                frame = ui.step("input", widget(frame, "suit_role_name").id(), "烟雾测试");
                frame = tap(ui, frame, "btn_finish");
                check(createAttempts.size() == 1 && dialogMessage[0].contains("character name already exists")
                                && widget(frame, "suit_role_name").text().equals("烟雾测试"),
                        "a duplicate name is reported without leaving the creator");
                frame = ui.step("dialog", dialogId[0], "1");
                frame = ui.step("input", widget(frame, "suit_role_name").id(), "新建测试");
                frame = tap(ui, frame, "btn_finish");
                check(createAttempts.size() == 2, "the original PDE submits the character after changing the name");
                var created = createAttempts.get(1);
                check(created.get("id").equals("5") && created.get("avatar_id").equals("100202"),
                        "the selected Samurai profession and female preset reach the server");
                check(AVATAR_PARTS.stream().allMatch(part -> created.containsKey(part)
                                && created.get(part).equals(createAttempts.get(0).get(part))),
                        "renaming preserves every appearance field in the submitted character");
                checkSavedPart(created, "skin", 1, 13);
                checkSavedPart(created, "eye", 2, 22);
                checkSavedPart(created, "hair", 7, 13);
                checkSavedPart(created, "outerwear", 10, 13);
                check(created.get("hair").contains("jadesamuraiw02_hair_lod0")
                                && created.get("immobileUp").contains("jadesamuraiw11_trinket_lod0")
                                && created.get("immobileDown").contains("jadesamuraiw25_trinket_lod0"),
                        "PDE serializes the selected hairstyle and both accessory layers");
                check(widget(frame, "name_4").text().equals("新建测试"), "creation refreshes the original roster");
                frame = tap(ui, frame, "role_4");
                check(widget(frame, "name_lf").text().equals("新建测试") && frame.preview() != null,
                        "the saved character can be selected and rendered from the roster");
                frame = ui.step("click", widget(frame, "role_3").id(), null);
                check(widget(frame, "name_lf").text().equals("整身时装测试"), "costume role selected");
                var costume = frame.preview();
                check(costume != null, "original Hana costume meshes rendered");
                int dark = 0, covered = 0;
                for (int y = 0; y < costume.getHeight(); y += 4) {
                    for (int x = 0; x < costume.getWidth(); x += 4) {
                        int color = costume.getPixel(x, y);
                        if ((color >>> 24) < 128) continue;
                        covered++;
                        if ((color & 0xffffff) == 0) dark++;
                    }
                }
                check(covered > 100 && dark < covered / 20, "transparent base skin hides no part of the costume");
                capture(frame, "pde-costume-smoke.png");
                frame = ui.step("click", widget(frame, "role_2").id(), null);
                check(widget(frame, "name_lf").text().equals("原版测试"), "original role selection callback");
                result.putString("stream", "\nPDE login, roster, role switch, all five profession animations and character creation passed.\n");
                capture(frame, "pde-selector-smoke.png");
                frame = ui.step("click", widget(frame, "btn_enter").id(), null);
                check(frame.phase().equals("state_lobby"), "original lobby script");
                check(frame.backdrop() != null, "original lobby backdrop");
                check(widget(frame, "role_name").text().equals("原版测试"), "original lobby player detail callback");
                frame = tap(ui, frame, "btn_m_2");
                check(widget(frame, "match_1").click() && widget(frame, "theme_1").bitmap() != null,
                        "Start Game renders the original PDE arena and its mode choices");
                frame = tap(ui, frame, "btn_m_1");
                frame = tap(ui, frame, "btn_m_2");
                check(widget(frame, "match_1").enabled(), "reopening the arena restores the solo matching controls");
                frame = ui.step("timer", 0, Long.toString(SystemClock.uptimeMillis()));
                capture(frame, "pde-start-game-smoke.png");
                frame = tap(ui, frame, "match_1");
                check(dialogMessage[0].contains("尚未接入快速匹配"),
                        "quick matching reports unavailable without a Lua error: " + dialogMessage[0]);
                frame = ui.step("dialog", dialogId[0], "1");
                frame = tap(ui, frame, "theme_1");
                check(rpcCalls.contains("room_list"), "practice sends the lobby room list request");
                check(widget(frame, "list_row_1_col_2").text().equals("B 练习房"), "original PDE renders a server room");
                check(widget(frame, "list_row_1_col_4").text().equals("测试地图"), "room uses the server map name");
                check(widget(frame, "list_row_1_col_7").text().equals("3/8"), "room player count renders");
                frame = tap(ui, frame, "list_header_2");
                check(widget(frame, "list_row_1_col_2").text().equals("A 练习房"), "room name column sorts actual rows");
                frame = tap(ui, frame, "list_header_2");
                check(widget(frame, "list_row_1_col_2").text().equals("B 练习房"), "second header tap reverses room order");
                frame = tap(ui, frame, "list_row_1");
                capture(frame, "pde-practice-room-list-smoke.png");
                check(widget(frame, "btn_mode_all").x() < widget(frame, "btn_mode_teamdead").x()
                                && widget(frame, "btn_mode_teamdead").x() < widget(frame, "btn_mode_blast").x(),
                        "PDE flow lays out the three mode buttons without overlap");
                check(widget(frame, "btn_create_room_lbl").icon() != null && widget(frame, "btn_enter_room_lbl").icon() != null,
                        "original operation labels keep their icons");
                var firstRoom = widget(frame, "list_row_1");
                check((firstRoom.pointer() & 16) != 0, "room row exposes the original double-click handler");
                frame = ui.step("pointer_double", firstRoom.id(), "0,0");
                check(rpcCalls.contains("room_enter") && frame.widgets().stream().noneMatch(w -> w.name().equals("b_back")),
                        "refused double-click closes the wait overlay and keeps the list");
                frame = ui.step("dialog", dialogId[0], "1");
                frame = tap(ui, frame, "btn_enter_room");
                check(widget(frame, "tb_room_name_title").text().equals("B 练习房"), "enter button opens original room UI");
                check(frame.widgets().stream().anyMatch(w -> w.name().equals("left_list_row_1_col_2")
                                && w.text().contains("原版测试")), "server player appears in the room list");
                capture(frame, "pde-practice-room-enter-smoke.png");
                float roomWidth = frame.width(), roomHeight = frame.height();
                frame = ui.step("viewport", 0, "1920,864");
                checkNear(frame.width(), roomWidth, "room keeps its original width on a wide display");
                frame = tap(ui, frame, "b_start");
                check(rpcCalls.contains("game_start"), "original practice start button sends the start request: " + dialogMessage[0]);
                long matchTime = SystemClock.uptimeMillis();
                frame = ui.step("timer", 0, Long.toString(matchTime));
                check(frame.phase().equals("state_game_loading"), "original PDE match loading state: " + dialogMessage[0]);
                check(widget(frame, "background").bitmap() != null, "original map loading image");
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("battle_stick")), "loading has no movement overlay");
                capture(frame, "pde-match-loading-smoke.png");
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                check(rpcCalls.contains("game_loaded"), "map loader acknowledges ready: " + dialogMessage[0]);
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                if (!rpcCalls.contains("game_spawned")) frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                check(frame.phase().equals("state_game_main") && rpcCalls.contains("game_spawned"), "match spawns: " + dialogMessage[0]);
                var battleField = ScriptUi.class.getDeclaredField("battle");
                battleField.setAccessible(true);
                var battle = (BattleScene) battleField.get(ui);
                if (CocosSurface.available()) {
                    if (benchmarkCocos) {
                        result.putString("stream", "\n" + CocosSmoke.benchmark(this, frame, battle, matchTime));
                        finish(Activity.RESULT_OK, result);
                        return;
                    }
                    matchTime = checkPeerRendering(ui, loginFrame, frame, battle, peerChannel, matchTime);
                }
                pushRoomUpdate[0] = true;
                int preUpdateDialog = dialogId[0];
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(!pushRoomUpdate[0] && frame.phase().equals("state_game_main") && dialogId[0] == preUpdateDialog,
                        "a room snapshot received in combat leaves the original battle HUD active");
                check(frame.backdrop() != null && widget(frame, "battle_health").text().equals("2522"), "map terrain and server HP appear");
                check(widget(frame, "battle_time").text().equals("00:04") && widget(frame, "battle_minimap").bitmap() != null,
                        "score clock and PDE minimap appear");
                check(widget(frame, "battle_slot_icon_1").bitmap() != null, "PDE equipped weapon icon");
                check(widget(frame, "battle_ammo").text().equals("30"), "equipped weapon ammo display");
                checkMatchHud(frame, 1920f / 864);
                capture(frame, "pde-match-wide-smoke.png", 1920, 864);
                var equipStart = frame.backdrop();
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                check(!equipStart.sameAs(frame.backdrop()), "PDE equip track animates before player movement");
                frame = ui.step("timer", 0, Long.toString(matchTime += 500));
                var beforeMove = frame.backdrop();
                var beforeMap = widget(frame, "battle_minimap").text();
                check(frame.battleKeys().get(android.view.KeyEvent.KEYCODE_SPACE) == BattleMotion.JUMP,
                        "the original settings script supplies SPACE for jump when the profile omits it");
                var actions = movementGestures(frame);
                check(actions.equals(java.util.List.of(
                        BattleMotion.FORWARD, BattleMotion.FORWARD | BattleMotion.JUMP, BattleMotion.FORWARD, 0,
                        BattleMotion.RIGHT, 0)), "stick, concurrent jump, release and keyboard produce the expected masks: " + actions);
                frame = ui.step("battle_input", actions.get(0), null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 45));
                check(!movement.isEmpty(), "holding the stick produces a movement packet");
                var walked = movement.get(movement.size() - 1);
                check((walked.buttons() & BattleMotion.FORWARD) != 0 && walked.x() > -11.95f,
                        "forward moves from the server spawn: " + walked);
                check(!beforeMove.sameAs(frame.backdrop()) && !beforeMap.equals(widget(frame, "battle_minimap").text()),
                        "camera and minimap follow movement in the original map");
                try (var packs = new ScriptUi.Archives()) {
                    packs.mount(new java.io.File(PDE_DIRECTORY, "AvatarStar.pde"));
                    var collision = new PdeCollision(packs.read("mesh/scene/level17/scene_ex01.physx"), 0, 0, 0, null);
                    float floor = 1 - 3 * collision.trace(walked.x(), 1, walked.z(), 0, -3, 0, 1);
                    check(Math.abs(walked.y() - floor) < .03f, "moving player stays on the PDE collision floor: " + walked + " vs " + floor);
                }
                frame = ui.step("timer", 0, Long.toString(matchTime += 85));
                walked = movement.get(movement.size() - 1);
                capture(frame, "pde-match-run-smoke.png", 1920, 864);
                ui.step("battle_input", actions.get(1), null);
                ui.step("battle_input", actions.get(2), null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 45));
                var jumped = movement.get(movement.size() - 1);
                check(jumped.x() > walked.x() && jumped.y() > walked.y() + .15f
                                && (jumped.buttons() & (BattleMotion.JUMP | BattleMotion.FORWARD)) == (BattleMotion.JUMP | BattleMotion.FORWARD),
                        "quick jump while holding the stick advances horizontally and rises: " + jumped);
                var wire = java.nio.ByteBuffer.wrap(PracticeRoomChannel.movementPacket(jumped)).order(java.nio.ByteOrder.LITTLE_ENDIAN);
                check(wire.getShort() == 105 && Byte.toUnsignedInt(wire.get()) == jumped.duration() && wire.get() == 7
                                && Byte.toUnsignedInt(wire.get()) == jumped.buttons() && wire.getShort() == Math.round(jumped.x() * 256),
                        "movement is encoded in the existing room packet format");
                ui.step("battle_input", actions.get(3), null);
                for (int i = 0; i < 10; i++) frame = ui.step("timer", 0, Long.toString(matchTime += 85));
                var landed = movement.get(movement.size() - 1);
                checkNear(landed.x(), jumped.x(), "releasing the stick stops horizontal movement");
                checkNear(landed.y(), walked.y(), "jump lands back on the PDE map");
                int atRest = movement.size();
                frame = ui.step("timer", 0, Long.toString(matchTime += 85));
                check(movement.size() == atRest, "no idle movement after release and landing");
                var restingActor = battle.renderOnGpu(frame.width() / frame.height()).actor();
                var fireMasks = fireGesture(frame);
                check(fireMasks.equals(java.util.List.of(BattleMotion.FIRE, 0)), "fire button sends press and release: " + fireMasks);
                for (int buttons : fireMasks) frame = ui.step("battle_input", buttons, null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 45));
                check(shots.size() == 1 && widget(frame, "battle_ammo").text().equals("29"), "one quick tap fires one round");
                check(weaponAudio.equals(java.util.List.of("smg_fire_mono_4")), "shot plays the original weapon bank sample");
                var shot = shots.get(0);
                var shotWire = java.nio.ByteBuffer.wrap(PracticeRoomChannel.shotPacket(shot)).order(java.nio.ByteOrder.LITTLE_ENDIAN);
                check(shotWire.getShort() == 106 && shotWire.get() == 1 && shotWire.getShort() == Math.round(shot.x() * 256),
                        "shot is encoded as the room's action-pose packet");
                shotWire.position(13);
                check(shotWire.get() == 1 && shotWire.getFloat() > .8f, "shot carries equipped slot and forward direction");
                var firingFrame = battle.renderOnGpu(frame.width() / frame.height());
                check(firingFrame.shotEffects().size() == 2, "the original gunshot and tracer textures are drawn");
                check(actorPoseChanged(restingActor, firingFrame.actor()), "local firearm recoil changes the character mesh on the shot frame");
                capture(frame, "pde-match-fire-smoke.png", 1920, 864);
                if (CocosSurface.available()) CocosSmoke.verify(this, loginFrame, frame, firingFrame);
                frame = ui.step("timer", 0, Long.toString(matchTime += 50));
                check(shots.size() == 1, "the released fire button stays idle");
                var heldFire = new BattleButtonTouch(frame, "battle_fire");
                for (int mask : heldFire.send(MotionEvent.ACTION_DOWN, frame, matchTime)) ui.updateBattleInput(mask, null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 35));
                check(shots.size() == 1, "fire respects weapon cooldown");
                frame = ui.step("timer", 0, Long.toString(matchTime += 25));
                check(shots.size() == 2, "the fire interval is 100 ms, independent of the 180 ms reload cooldown");
                check(heldFire.send(MotionEvent.ACTION_MOVE, frame, matchTime + 60).isEmpty(),
                        "HUD refresh and a held pointer preserve the original press");
                frame = ui.step("timer", 0, Long.toString(matchTime += 100));
                var releaseMasks = heldFire.send(MotionEvent.ACTION_UP, frame, matchTime);
                check(releaseMasks.equals(java.util.List.of(0)), "lifting the held finger stops fire after HUD refresh");
                for (int mask : releaseMasks) ui.updateBattleInput(mask, null);
                check(weaponAudio.size() == 3, "each emitted round requests one gunshot sound");
                check(shots.size() == 3 && widget(frame, "battle_ammo").text().equals("27"), "holding fire repeats at the weapon interval");
                frame = ui.step("timer", 0, Long.toString(matchTime += 160));
                check(shots.size() == 3 && battle.renderOnGpu(frame.width() / frame.height()).shotEffects().isEmpty(),
                        "releasing stops further shots and the last effect expires");
                result.putString("stream", result.getString("stream") + measureOrbit(ui, frame));
                var beforeOrbit = frame.backdrop();
                var cameraTouch = widget(frame, "battle_camera_touch");
                var dragPoints = cameraGesture(frame, cameraTouch.id());
                float headingBeforeDrag = minimapHeading(frame);
                ui.step("pointer_down", cameraTouch.id(), dragPoints.get(0));
                frame = ui.step("timer", cameraTouch.id(), (matchTime += 17) + "|" + dragPoints.get(1));
                check(frame.backdrop() != null && !beforeOrbit.sameAs(frame.backdrop()), "a batched move rotates the battle camera");
                float headingDuringDrag = minimapHeading(frame);
                checkNear(headingDuringDrag, headingBeforeDrag + 1.155f, "horizontal drag uses the sensitivity applied by the original settings");
                frame = ui.step("pointer_up", cameraTouch.id(), dragPoints.get(2));
                checkNear(minimapHeading(frame), headingDuringDrag + .154f, "camera uses the final touch position on release");
                frame = ui.step("timer", cameraTouch.id(), (matchTime += 17) + "|230,20");
                checkNear(minimapHeading(frame), headingDuringDrag + .154f, "release stops camera updates");
                for (int buttons : battleButtonGesture(frame, "battle_jump")) {
                    ui.updateBattleInput(buttons, Long.toString(matchTime));
                }
                frame = ui.step("timer", 0, Long.toString(matchTime += 42));
                checkNear(movement.get(movement.size() - 1).pitch(), .495f, "downward drag lowers the view at the configured sensitivity");
                for (int tick = 0; tick < 10; tick++) frame = ui.step("timer", 0, Long.toString(matchTime += 85));
                frame = tap(ui, frame, "battle_menu");
                var quitWide = widget(frame, "quit_combat");
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("battle_stick")), "menu hides the movement overlay");
                frame = ui.step("viewport", 0, "1440,1080");
                checkMatchHud(frame, 4f / 3);
                var quitStandard = widget(frame, "quit_combat");
                checkNear(centerX(quitStandard), centerX(quitWide), "open match menu stays centered on resize");
                capture(frame, "pde-match-menu-smoke.png");
                var resume = frame.widgets().stream().filter(w -> w.click() && w.text().equals("返回游戏"))
                        .findFirst().orElseThrow(() -> new AssertionError("original resume button"));
                frame = gesture(ui, frame, resume, resume, 0, false);
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("quit_combat")), "resume closes the match menu");
                check(widget(frame, "battle_stick").enabled(), "movement overlay returns with the match");
                capture(frame, "pde-match-spawn-smoke.png");
                frame = ui.step("viewport", 0, "1920,864");
                checkMatchHud(frame, 1920f / 864);
                for (int compact = 1; compact <= 2; compact++) {
                    loadout[0] = compact;
                    frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                    check(widget(frame, "battle_slot_icon_1").bitmap() != null && widget(frame, "battle_slot_icon_2").bitmap() != null,
                            "compact weapon and ranged backup are decoded from the same SC103 block");
                    check(frame.widgets().stream().noneMatch(w -> w.name().equals("battle_ammo_panel")),
                            "compact weapon hides magazine HUD without hiding the attack control");
                    check(widget(frame, "battle_fire").enabled(), "compact weapon can attack");
                    frame = ui.step("timer", 0, Long.toString(matchTime += 900));
                    var idle = battle.renderOnGpu(frame.width() / frame.height()).actor();
                    int priorShots = shots.size();
                    for (int buttons : fireGesture(frame)) ui.step("battle_input", buttons, null);
                    frame = ui.step("timer", 0, Long.toString(matchTime += 900));
                    check(shots.size() == priorShots + 1 && shots.get(priorShots).slot() == 1,
                            "compact weapon sends its equipped slot without consuming rounds");
                    frame = ui.step("timer", 0, Long.toString(matchTime += 105));
                    var attacking = battle.renderOnGpu(frame.width() / frame.height()).actor();
                    check(actorPoseChanged(idle, attacking), "compact weapon " + compact + " changes the local pose ["
                            + idle.size() + ", " + attacking.size() + "]");
                    if (compact == 1) capture(frame, "pde-match-melee-smoke.png", 1280, 575);
                }
                loadout[0] = 3;
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                check(widget(frame, "battle_ammo").text().equals("0"), "an empty magazine is distinct from ammunition-free equipment");
                int priorShots = shots.size();
                for (int buttons : fireGesture(frame)) ui.step("battle_input", buttons, null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 900));
                check(shots.size() == priorShots, "an empty firearm cannot attack");
                loadout[0] = 1;
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                check(!widget(frame, "battle_slot_3").click(), "empty hotbar slot has no weapon selection action");
                var beforeWeaponSwitch = frame.backdrop();
                frame = tap(ui, frame, "battle_slot_2");
                check(weapons.get(weapons.size() - 1) == 2 && widget(frame, "battle_slot_selected_2") != null
                        && widget(frame, "battle_ammo").text().equals("30"), "hotbar tap equips and highlights the second slot");
                check(!beforeWeaponSwitch.sameAs(frame.backdrop()), "weapon switch changes the attached model and equip pose");
                frame = ui.step("timer", 0, Long.toString(matchTime += 1200));
                for (int buttons : fireGesture(frame)) ui.step("battle_input", buttons, null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 50));
                check(shots.get(shots.size() - 1).slot() == 2 && widget(frame, "battle_ammo").text().equals("29"),
                        "switch changes the weapon slot for firing");
                frame = tap(ui, frame, "battle_slot_1");
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("battle_reload")), "melee has no reload button");
                frame = tap(ui, frame, "battle_slot_2");
                check(widget(frame, "battle_ammo").text().equals("29"), "switching away preserves remaining rounds");
                frame = ui.step("timer", 0, Long.toString(matchTime += 1200));
                var idleGun = frame.backdrop();
                frame = tap(ui, frame, "battle_reload");
                check(reloadRequests.equals(java.util.List.of(2)) && widget(frame, "battle_reload").text().equals("换弹中"),
                        "reload tap sends one request for the equipped slot and shows progress");
                var reloadStart = frame.backdrop();
                frame = ui.step("timer", 0, Long.toString(matchTime += 120));
                capture(frame, "pde-match-reload-smoke.png", 1280, 575);
                check(!idleGun.sameAs(frame.backdrop()) && !reloadStart.sameAs(frame.backdrop()),
                        "PDE reload track animates (first pose equals idle: " + idleGun.sameAs(reloadStart) + ")");
                frame = tap(ui, frame, "battle_reload");
                int shotsBeforeReload = shots.size();
                for (int buttons : fireGesture(frame)) ui.step("battle_input", buttons, null);
                frame = ui.step("timer", 0, Long.toString(matchTime += 2600));
                check(reloadRequests.size() == 1 && shots.size() == shotsBeforeReload && widget(frame, "battle_ammo").text().equals("29"),
                        "pending reload rejects duplicate requests and holds ammo until the server refresh");
                frame = tap(ui, frame, "battle_slot_1");
                clips.put(2, java.util.Map.of("ammo", 30, "revision", 1));
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                frame = tap(ui, frame, "battle_slot_2");
                check(widget(frame, "battle_ammo").text().equals("30") && widget(frame, "battle_reload").text().equals("换弹"),
                        "server refresh refills the original slot even after switching away");

                withUtilities[0] = true;
                health[0] = 1400;
                frame = ui.step("timer", 0, Long.toString(matchTime += 400));
                for (int slot : new int[]{4, 5, 6, 8, 10, 11, 13}) {
                    check(widget(frame, "battle_slot_icon_" + slot).bitmap() != null, "original PDE utility icon in slot " + slot);
                }
                check(!widget(frame, "battle_slot_10").click(), "passive skill cannot be tapped");
                check(widget(frame, "battle_slot_count_13").text().equals("2"), "medicine count comes from the equipment block");
                check(widget(frame, "battle_flight").click(), "PDE back device enables flight control");
                frame = tap(ui, frame, "battle_slot_8");
                frame = tap(ui, frame, "battle_slot_8");
                check(quickUses.equals(java.util.List.of(8)) && widget(frame, "battle_slot_cooldown_8").text().equals("…"),
                        "active skill sends its equipped slot and blocks duplicate taps while pending");
                activations.put(8, 1);
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(widget(frame, "battle_slot_cooldown_8").text().equals("22"), "active skill starts cooldown on acknowledgement");
                for (int slot : new int[]{6, 11}) {
                    frame = tap(ui, frame, "battle_slot_" + slot);
                    check(quickUses.get(quickUses.size() - 1) == slot, "placement skill requests its equipped slot");
                    activations.put(slot, slot);
                    frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                    var release = ByteBuffer.wrap(placements.get(placements.size() - 1)).order(ByteOrder.LITTLE_ENDIAN);
                    check(release.getShort() == 152 && release.get() == 1 && release.get() == slot,
                            "placement skill releases at traced position with the original packet layout");
                    check(release.getShort() > -12 * 256 && Math.abs(release.getShort() / 256f - .199) < 1f,
                            "placement is ahead of the avatar and on the original map floor");
                }
                check(placements.size() == 2, "acknowledgements do not replay placed skills");
                frame = ui.step("timer", 0, Long.toString(matchTime += 700));
                var withoutDevice = frame.backdrop();
                var trap = ByteBuffer.allocate(17).order(ByteOrder.LITTLE_ENDIAN);
                trap.put((byte) 7).put((byte) 1).put(placements.get(0), 2, 8).putInt(0).put(new byte[3]).flip();
                var trapDevice = PracticeRoomChannel.readPlacedSkill(trap);
                check(trapDevice != null && trapDevice.get("kind").equals(1), "SC185 decodes the trap's original placement");
                var beacon = ByteBuffer.allocate(17).order(ByteOrder.LITTLE_ENDIAN);
                beacon.put((byte) 7).put((byte) 2).put(placements.get(1), 2, 8).putInt(3000).put(new byte[3]).flip();
                var beaconDevice = PracticeRoomChannel.readPlacedSkill(beacon);
                check(beaconDevice != null && beaconDevice.get("parameter").equals(3000), "SC185 separates trap and beacon");
                placedSkills.put(1, trapDevice);
                placedSkills.put(2, beaconDevice);
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(!withoutDevice.sameAs(frame.backdrop()), "SC185 draws placed skill meshes in the original map");
                capture(frame, "pde-match-skill-devices-smoke.png", 1280, 575);
                var visibleAvatar = frame.backdrop();
                frame = tap(ui, frame, "battle_slot_5");
                check(quickUses.get(quickUses.size() - 1) == 5, "the equipped stealth button sends its slot");
                activations.put(5, 15);
                var stealth = effectPacket("0101800B0707050F000000A0410000C040");
                check(stealth != null && stealth.id() == 15 && stealth.seconds() == 20f, "SC162 decodes stealth duration");
                effects.put(stealth.id(), java.util.Map.of("revision", 1, "seconds", stealth.seconds(), "speed", stealth.speed()));
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(!visibleAvatar.sameAs(frame.backdrop()), "stealth affects the avatar render after server confirmation");
                capture(frame, "pde-match-stealth-smoke.png", 1280, 575);
                effects.clear();
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(visibleAvatar.sameAs(frame.backdrop()), "closing stealth restores the visible avatar");
                frame = tap(ui, frame, "battle_slot_13");
                check(quickUses.equals(java.util.List.of(8, 6, 11, 5, 13))
                        && widget(frame, "battle_slot_count_13").text().equals("2"), "medicine awaits acknowledgement before consuming");
                var usedMedicine = new java.util.LinkedHashMap<Object, Object>((java.util.Map<?, ?>) utilityEquipment.get(13));
                usedMedicine.put("ammo", 1);
                utilityEquipment.put(13, usedMedicine);
                activations.put(13, 13);
                health[0] = 1900;
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                check(widget(frame, "battle_slot_count_13").text().equals("1")
                        && widget(frame, "battle_slot_cooldown_13").text().equals("15")
                        && widget(frame, "battle_health").text().equals("1900"), "confirmed medicine updates count, cooldown and HP");
                frame = tap(ui, frame, "battle_slot_13");
                check(quickUses.size() == 5, "cooldown blocks repeat medicine use");
                var groundFrame = frame.backdrop();
                var jumpTaps = doubleTapJumpWhileTouchingCamera(frame, matchTime);
                check(jumpTaps.stream().map(PointerAction::widget).toList().equals(
                                java.util.List.of(BattleMotion.JUMP, 0, BattleMotion.JUMP, 0)),
                        "both taps send a jump press and release while a second finger touches the camera");
                for (var input : jumpTaps.subList(0, 2)) ui.updateBattleInput(input.widget(), input.value());
                frame = ui.step("timer", 0, Long.toString(matchTime += 80));
                var firstJump = movement.get(movement.size() - 1);
                check(!firstJump.backDevice() && (firstJump.buttons() & BattleMotion.JUMP) != 0,
                        "first short tap is a regular jump: " + firstJump);
                for (var input : jumpTaps.subList(2, 4)) ui.updateBattleInput(input.widget(), input.value());
                for (int tick = 0; tick < 10; tick++) frame = ui.step("timer", 0, Long.toString(matchTime += 80));
                var afterDoubleTap = movement.get(movement.size() - 1);
                check(!afterDoubleTap.backDevice() && (afterDoubleTap.buttons() & BattleMotion.ON_GROUND) != 0
                        && widget(frame, "battle_flight").text().equals("飞行"), "double tapping jump returns to the floor");
                frame = tap(ui, frame, "battle_flight");
                for (int tick = 0; tick < 20; tick++) frame = ui.step("timer", 0, Long.toString(matchTime += 80));
                var airborne = movement.get(movement.size() - 1);
                check(airborne.backDevice() && airborne.y() > firstJump.y() + 1f && airborne.x() > -11f
                        && PracticeRoomChannel.movementPacket(airborne)[3] == 0x17,
                        "the flight button uses the equipped wing despite missing SC103 motion data: " + airborne);
                check(widget(frame, "battle_flight").text().equals("降落") && !groundFrame.sameAs(frame.backdrop()),
                        "PDE avatar and device animate in flight");
                capture(frame, "pde-match-flight-smoke.png", 1280, 575);
                frame = tap(ui, frame, "battle_flight");
                for (int tick = 0; tick < 15; tick++) frame = ui.step("timer", 0, Long.toString(matchTime += 80));
                var flightLanding = movement.get(movement.size() - 1);
                check(!flightLanding.backDevice() && (flightLanding.buttons() & BattleMotion.ON_GROUND) != 0
                        && PracticeRoomChannel.movementPacket(flightLanding)[3] == 0x07
                        && widget(frame, "battle_flight").text().equals("飞行"), "manual landing clears flight and reaches the map floor: " + flightLanding);
                frame = tap(ui, frame, "battle_slot_4");
                check(quickUses.get(quickUses.size() - 1) == 4, "the equipped sprint button sends its slot");
                activations.put(4, 14);
                var sprint = effectPacket("010080030707060000000040");
                check(sprint != null && sprint.id() == 6 && sprint.seconds() == 2f, "SC162 reads sprint parameters");
                effects.put(sprint.id(), java.util.Map.of("revision", 2, "seconds", sprint.seconds(), "speed", sprint.speed()));
                int beforeSprint = movement.size();
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                frame = ui.step("timer", 0, Long.toString(matchTime += 80));
                check(movement.size() > beforeSprint && (movement.get(movement.size() - 1).buttons() & BattleMotion.FORWARD) != 0,
                        "a confirmed sprint actually drives forward movement");
                effects.clear();
                frame = ui.step("timer", 0, Long.toString(matchTime += 300));
                frame = tap(ui, frame, "battle_menu");
                frame = tap(ui, frame, "quit_combat");
                frame = ui.step("dialog", dialogId[0], "1");
                frame = ui.step("timer", 0, Long.toString(matchTime + 400));
                check(rpcCalls.contains("game_leave") && frame.phase().equals("state_lobby")
                        && widget(frame, "tb_room_name_title").text().equals("B 练习房"), "leaving the match returns to the same room");
                check(widget(frame, "left_list_row_1_col_2").text().contains("退局后的房间成员"),
                        "a room snapshot arriving with the leave ACK refreshes the restored PDE room UI");
                checkNear(frame.width(), roomWidth, "room width restored after the match");
                checkNear(frame.height(), roomHeight, "room height restored after the match");

                frame = tap(ui, frame, "b_back");
                check(rpcCalls.contains("room_leave"), "back button leaves the channel");
                frame = tap(ui, frame, "list_row_2");
                frame = tap(ui, frame, "btn_enter_room");
                frame = ui.step("input", widget(frame, "input_tb").id(), "wrong");
                frame = tap(ui, frame, "ok_btn");
                check(dialogMessage[0].contains("密码错误"), "password rejection stays in the list");
                frame = ui.step("dialog", dialogId[0], "1");
                frame = tap(ui, frame, "btn_create_room");
                check(widget(frame, "tb_room_name").text().contains("原版测试"), "create modal uses the signed-in character's name");
                var field = widget(frame, "tb_room_name");
                check(Math.abs(field.x() + 730 / 2f - 100) <= 1, "create modal is centered: " + field.x() + " x " + field.y() + " on " + frame.width() + " x " + frame.height());
                capture(frame, "pde-practice-room-create-smoke.png");
                String widgetText = widget(frame, "cb_client_count").text();
                frame = tap(ui, frame, "cb_client_count");
                var capacity = frame.widgets().stream().filter(w -> w.name().startsWith("popup_menu_item_") && !w.text().equals(widgetText))
                        .findFirst().orElseThrow(() -> new AssertionError("capacity dropdown missing alternate option"));
                frame = tap(ui, frame, capacity.name());
                frame = tap(ui, frame, "btn_confirm");
                check(rpcCalls.contains("room_create") && widget(frame, "tb_room_name_title").text().contains("原版测试"),
                        "create confirmation enters the room");
                frame = tap(ui, frame, "b_back");
                frame = tap(ui, frame, "btn_backto_battle");
                frame = tap(ui, frame, "theme_1");
                check(widget(frame, "list_header_2").click()
                                && frame.widgets().stream().noneMatch(w -> w.name().equals("list_row_1_col_2")),
                        "empty server list clears the previous rows");
                frame = tap(ui, frame, "btn_m_1");
                check(frame.widgets().stream().filter(w -> w.bitmap() != null).count() > 100, "original lobby textures");
                check(frame.widgets().stream().noneMatch(w -> w.name().matches("weapon_(new|bs)_1")),
                        "missing inventory flags do not tint normal items or show NEW");
                check(android.graphics.Color.alpha(widget(frame, "weapon_c_2").background()) == 255,
                        "level-locked inventory item keeps its lock overlay");
                check(ui.hasPreviewBackDevice(), "equipped item from the original backpack Lua mounts its PDE wing");
                capture(frame, "pde-lobby-wing-smoke.png");
                capture(frame, "pde-lobby-smoke.png");
                frame = tap(ui, frame, "left_rotate");
                frame = tap(ui, frame, "weapon_b_1");
                frame = tap(ui, frame, "weapon_b_2");
                frame = tap(ui, frame, "hot_key_b_1");
                frame = tap(ui, frame, "hot_key_b_2");
                frame = gesture(ui, frame, "weapon_b_1", "equip_b_6", 0);
                check(rpcCalls.contains("player_equip"), "PDE inventory drag calls the original equip RPC");
                frame = gesture(ui, frame, "weapon_b_1", null, MotionEvent.BUTTON_SECONDARY);
                check(frame.widgets().stream().anyMatch(w -> w.name().startsWith("popup_menu_item_")), "PDE equipment menu");
                frame = tap(ui, frame, "popup_menu_backdrop");
                frame = tap(ui, frame, "pb_depot_page_2");
                check(rpcCalls.contains("storage_storage_list:2:2"), "backpack requests page 2");
                check(widget(frame, "weapon_b_1").bitmap() == null, "backpack replaces page-one equipment");
                frame = tap(ui, frame, "btn_depot_4");
                var firstCard = widget(frame, "person_card_s_1").staticPreview();
                var secondCard = widget(frame, "person_card_s_2").staticPreview();
                var costumeCard = widget(frame, "person_card_s_10").staticPreview();
                check(firstCard != null && secondCard != null && !firstCard.sameAs(secondCard)
                                && costumeCard != null && !firstCard.sameAs(costumeCard),
                        "backpack cards render their own PDE appearance and pose");
                check(frame.widgets().stream().anyMatch(w -> w.kind().equals("CharacterStaticCard")
                        && w.name().isEmpty() && w.staticPreview() != null), "the equipped card also renders");
                capture(frame, "pde-backpack-cards-smoke.png");
                frame = tap(ui, frame, "pb_depot_page_2");
                check(widget(frame, "person_card_s_1").staticPreview() != null
                                && widget(frame, "person_card_s_1").staticPreview() != firstCard
                                && frame.widgets().stream().noneMatch(w -> w.name().equals("person_card_s_2") && w.staticPreview() != null),
                        "changing pages replaces the models and clears old entries");
                frame = tap(ui, frame, "pb_depot_page_1");
                check(widget(frame, "person_card_s_1").staticPreview() == firstCard, "unchanged cards reuse their rendered thumbnail");
                frame = tap(ui, frame, "btn_m_4");
                check(frame.widgets().stream().anyMatch(w -> w.kind().equals("TabControl")), "original shop tabs");
                check(frame.widgets().stream().anyMatch(w -> "测试商品 1".equals(w.text())), "first shop product");
                check(frame.widgets().stream().anyMatch(w -> "第二件商品".equals(w.text())), "second shop product");
                check(widget(frame, "shop_item_icon").bitmap() != null, "original shop icon");
                check(widget(frame, "shop_item_frame").bitmap() != null, "original shop quality frame");
                check(widget(frame, "shop_item_lock").bitmap() != null, "original shop level lock");
                check(frame.widgets().stream().anyMatch(w -> w.preview().equals("shop") && w.bitmap() != null),
                        "original shop fitting-room background");
                frame = tap(ui, frame, "shop_item_icon");
                check(ui.hasAttachedWeapon(), "original weapon mesh attached in the fitting room");
                var raised = frame.preview();
                SystemClock.sleep(240);
                frame = ui.step("frame", 0, null);
                check(raised != null && frame.preview() != null && !raised.sameAs(frame.preview()), "original equip animation advances");
                capture(frame, "pde-shop-weapon-smoke.png");
                check(widget(frame, "shop_item_price").text().contains("120"), "PDE price callback");
                check(frame.widgets().stream().filter(w -> w.name().equals("shop_currency_2")).count() == 1, "multiple currencies");
                frame = tap(ui, frame, "shop_next");
                check(frame.widgets().stream().anyMatch(w -> "测试商品 2".equals(w.text())), "original shop page callback");
                frame = tap(ui, frame, "shop_cart");
                check(frame.widgets().stream().anyMatch(w -> "1. 测试商品 2".equals(w.text())), "original add to cart callback");
                capture(frame, "pde-shop-smoke.png");
                frame = tap(ui, frame, "btn_m_1");
                frame = ui.step("dialog", dialogId[0], "1");
                frame = tap(ui, frame, "btn_sign");
                var sign = frame.widgets().stream().filter(w -> w.name().equals("main") && w.w() == 1100).findFirst().orElseThrow();
                check(Math.abs(sign.x() + sign.w() / 2) <= 1 && Math.abs(sign.y() + sign.h() / 2) <= 1,
                        "PDE sign-in panel is centered");
                capture(frame, "pde-signin-smoke.png");
                var signClose = frame.widgets().stream().filter(w -> w.name().equals("close")
                        && Math.abs(w.x() - (sign.x() + 1068)) < 1).findFirst().orElseThrow();
                frame = gesture(ui, frame, signClose, signClose, 0, false);
                frame = tap(ui, frame, "btn_m_6");
                check(frame.phase().equals("state_avatar"), "enters original avatar room");
                check(widget(frame, "create_card").click(), "original avatar card creation is available");
                check(frame.workshopRoom() != null, "PDE avatar room scene and lightmap render");
                capture(frame, "pde-avatar-room-smoke.png");
                frame = tap(ui, frame, "create_card");
                check(widget(frame, "avatar_b_1").click(), "original skin category lists the server's avatar parts");
                var basePreview = frame.preview();
                frame = tap(ui, frame, "avatar_b_1");
                check(frame.preview() != null && !frame.preview().sameAs(basePreview), "original skin selection updates the workshop preview");
                check(widget(frame, "avatar_b_15_BriefControl_1").bitmap() != null, "fifteen original skin tiles are visible");
                var striped = frame.preview();
                capture(frame, "pde-avatar-edit-smoke.png");
                // A tiny diffuse map must not erase the narrow stripes from the higher-resolution skin mask.
                int stripeEdges = 0;
                for (int x = 245; x <= 395; x += 5) {
                    int columnEdges = 0;
                    boolean previousDark = false;
                    for (int y = 285; y < 505; y++) {
                        int pixel = striped.getPixel(x, y);
                        boolean darkStripe = android.graphics.Color.alpha(pixel) >= 250 && android.graphics.Color.red(pixel) < 90;
                        if (darkStripe != previousDark) columnEdges++;
                        previousDark = darkStripe;
                    }
                    stripeEdges = Math.max(stripeEdges, columnEdges);
                }
                check(stripeEdges >= 6, "workshop preview preserves the narrow stripes in the PDE skin mask: " + stripeEdges);
                int oldColor = widget(frame, "Colc_picker").background();
                frame = tap(ui, frame, "Colc_picker");
                check(widget(frame, "Colc_picker").background() != oldColor, "touching the color wheel updates the Lua skin color");
                frame = tap(ui, frame, "pageBar_next");
                check(widget(frame, "avatar_b_1_BriefControl_1").bitmap() != null, "original avatar edit pagination returns a new skin");
                frame = tap(ui, frame, "btn_main_2");
                checkWorkshopTabs(frame, "main_page_content");
                capture(frame, "pde-workshop-tabs-smoke.png");
                frame = pickWorkshopPart(ui, frame, "btn_head_1", "eyes");
                frame = pickWorkshopPart(ui, frame, "btn_head_4", "ears");
                frame = pickWorkshopPart(ui, frame, "btn_head_5", "beard");
                frame = tap(ui, frame, "btn_main_3");
                checkWorkshopTabs(frame, "main_layer_content");
                frame = pickWorkshopPart(ui, frame, "btn_layer_1_1_EditButton", "outerwear");
                frame = tap(ui, frame, "btn_next");
                frame = tap(ui, frame, "btn_layer_1_1_EditButton");
                frame = tap(ui, frame, "avatar_b_2");
                frame = tap(ui, frame, "btn_return_create");
                check(widget(frame, "btn_layer_1_1_IconShow").bitmap() != null, "cancel keeps the original dress layer");
                frame = tap(ui, frame, "btn_main_4");
                frame = pickWorkshopPart(ui, frame, "btn_layer_2_1_EditButton", "decal");
                frame = tap(ui, frame, "btn_next");
                frame = tap(ui, frame, "btn_main_5");
                frame = pickWorkshopPart(ui, frame, "btn_layer_3_1_EditButton", "moveable trinket");
                frame = tap(ui, frame, "btn_next");
                frame = tap(ui, frame, "btn_layer_3_1_DeleteButton");
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("btn_layer_3_1_DeleteButton")),
                        "original delete action clears the trinket layer");
                frame = pickWorkshopPart(ui, frame, "btn_layer_3_1_EditButton", "re-added trinket");
                frame = tap(ui, frame, "btn_next");
                capture(frame, "pde-avatar-parts-smoke.png");
                frame = tap(ui, frame, "btn_cre_sur");
                frame = tap(ui, frame, "buy_card_2");
                check(dialogMessage[0].contains("149") && savedAppearances.isEmpty(),
                        "original workshop asks for confirmation before purchasing");
                frame = ui.step("dialog", dialogId[0], "1");
                check(savedAppearances.size() == 1, "original workshop sends one save RPC");
                var saved = savedAppearances.get(0);
                check("4".equals(saved.get("currency")) && "2".equals(saved.get("poseId")), "save retains the selected price and pose");
                check(saved.get("eye").contains("feixingyuan_eye") && saved.get("ear").contains("avatar_ear")
                        && saved.get("beard").contains("dragon_beard"), "save contains original head parts");
                check(saved.get("outerwear").contains("airforce_outerwear") && !saved.get("outerwear").contains("jadesamurai_outerwear"),
                        "cancel restores the original dress tuple before save");
                check(saved.get("decal").contains("aixin_decal") && saved.get("movable").contains("cube01_trinket"),
                        "save contains decal and moveable trinket tuples");
                checkSavedPart(saved, "eye", 2, 22);
                checkSavedPart(saved, "ear", 5, 40);
                checkSavedPart(saved, "beard", 6, 13);
                checkSavedPart(saved, "outerwear", 10, 13);
                checkSavedPart(saved, "decal", 14, 29);
                checkSavedPart(saved, "movable", 15, 28);
                check(frame.phase().equals("state_lobby"), "returns to lobby from avatar room after save");
                var lobbyHead = frame.headPreview();
                frame = tap(ui, frame, "btn_m_10");
                check(frame.rankPreview() != null, "original ranking loads the first player's avatar");
                var firstRank = frame.rankPreview().copy(android.graphics.Bitmap.Config.ARGB_8888, false);
                frame = tap(ui, frame, "bar_2");
                check(frame.rankPreview() != null && !frame.rankPreview().sameAs(firstRank), "changing ranking row updates its independent avatar");
                firstRank.recycle();
                check(widget(frame, "left_info").text().contains("年") && !widget(frame, "left_info").text().contains("UI_social_"),
                        "the original ranking header localizes the year and month");
                capture(frame, "pde-ranking-smoke.png");
                frame = tap(ui, frame, "equip_1");
                check(ui.hasAttachedRankWeapon(), "original weapon mesh attaches to the ranked avatar");
                check(frame.headPreview() == lobbyHead, "rank equipment does not replace the lobby portrait");
                frame = tap(ui, frame, "btn_m_1");
                frame = tap(ui, frame, "btn_depot_2");
                frame = gesture(ui, frame, "weapon_b_1", null, MotionEvent.BUTTON_SECONDARY);
                frame = tap(ui, frame, "popup_menu_item_3");
                check(widget(frame, "bBox_open").click(), "original chest panel opens from the backpack menu");
                frame = tap(ui, frame, "look_good");
                check(widget(frame, "goods_1_res").bitmap() != null, "PDE chest prize icon appears");
                frame = tap(ui, frame, "bBox_open");
                check(rpcCalls.contains("box_open:401"), "original open call uses the inventory chest ID: " + rpcCalls);
                check(frame.widgets().stream().anyMatch(w -> w.name().equals("gain_1_res") && w.bitmap() != null),
                        "PDE gains render the awarded weapon");
                check(frame.widgets().stream().anyMatch(w -> w.name().equals("gain_2_res") && w.bitmap() != null),
                        "PDE gains render awarded currency");
                long now = SystemClock.uptimeMillis();
                for (int i = 0; i < 9; i++) frame = ui.step("timer", 0, Long.toString(now + i * 100L));
                capture(frame, "pde-box-smoke.png");
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("gain_3_res")), "unused reward slots stay hidden");
                for (int i = 9; i < 42; i++) frame = ui.step("timer", 0, Long.toString(now + i * 100L));
                check(frame.widgets().stream().noneMatch(w -> w.name().equals("gain_1_res")), "PDE reward display closes after its animation");
                var chestClose = frame.widgets().stream().filter(w -> w.name().equals("close")).reduce((a, b) -> b).orElseThrow();
                frame = gesture(ui, frame, chestClose, chestClose, 0, false);
                frame = tap(ui, frame, "btn_social");
                frame = tap(ui, frame, "btn_social");
                frame = tap(ui, frame, "btn_mail");
                frame = tap(ui, frame, "btn_mail");
                frame = tap(ui, frame, "btn_ESC");
                check(frame.widgets().stream().anyMatch(w -> w.name().equals("btn_7")), "original settings menu");
                var lobbyWidgets = new java.util.HashSet<Integer>();
                for (var widget : frame.widgets()) lobbyWidgets.add(widget.id());
                var settingsButton = frame.widgets().stream().filter(w -> w.name().equals("btn_2"))
                        .reduce((first, last) -> last).orElseThrow();
                frame = gesture(ui, frame, settingsButton, settingsButton, 0, false);
                var sliders = frame.widgets().stream().filter(w -> !lobbyWidgets.contains(w.id())
                        && w.kind().equals("Slider") && w.pointer() != 0).toList();
                var checkboxes = frame.widgets().stream().filter(w -> !lobbyWidgets.contains(w.id())
                        && w.kind().equals("CheckBox") && w.click()).toList();
                check(sliders.size() >= 3, "original audio sliders");
                check(checkboxes.size() >= 3, "original audio checkboxes");
                var musicSlider = sliders.get(0);
                frame = gesture(ui, frame, musicSlider, musicSlider, 0, false);
                check(Math.abs(audio.volume("music") - 50) <= 1, "music volume follows slider");
                var musicCheck = checkboxes.get(0);
                frame = gesture(ui, frame, musicCheck, musicCheck, 0, false);
                check(audio.muted("music"), "music checkbox mutes playback");
                var cancel = frame.widgets().stream().filter(w -> !lobbyWidgets.contains(w.id())
                        && "取消".equals(w.text()) && w.click()).findFirst().orElseThrow();
                frame = gesture(ui, frame, cancel, cancel, 0, false);
                check(!audio.muted("music") && audio.volume("music") == 30, "audio cancel restores saved settings");
                audio.foreground(false);
                SystemClock.sleep(300);
                audio.foreground(true);
                frame = tap(ui, frame, "btn_ESC");
                frame = tap(ui, frame, "btn_4");
                frame = ui.step("dialog", dialogId[0], "2");
                check(frame.phase().equals("state_lobby") && !rpcCalls.contains("logout_character"),
                        "cancelling the original reselect confirmation keeps the current character");
                frame = tap(ui, frame, "btn_ESC");
                frame = tap(ui, frame, "btn_4");
                frame = ui.step("dialog", dialogId[0], "1");
                check(frame.phase().equals("state_select_character") && rpcCalls.contains("logout_character"),
                        "confirming reselect logs out the role and opens the original roster");
                frame = tap(ui, frame, "role_1");
                check(widget(frame, "name_lf").text().equals("烟雾测试"), "the original roster selects the other character");
                frame = tap(ui, frame, "btn_enter");
                check(frame.phase().equals("state_lobby") && widget(frame, "role_name").text().equals("烟雾测试")
                                && rpcCalls.contains("enter_lobby:101") && java.util.Collections.frequency(rpcCalls, "login") == 1,
                        "a different character can enter the lobby without another account login");
                frame = tap(ui, frame, "look_info");
                check(frame.otherPreview() != null, "original character info preview");

                // Exercise the resume transition while the original match loader owns the UI.
                frame = ui.step("network_lobby", 0, "101");
                frame = tap(ui, frame, "btn_m_2");
                frame = tap(ui, frame, "theme_1");
                frame = tap(ui, frame, "btn_create_room");
                frame = tap(ui, frame, "btn_confirm");
                rpcCalls.removeIf(call -> call.equals("game_leave") || call.equals("game_loaded") || call.equals("game_start"));
                frame = tap(ui, frame, "b_start");
                check(rpcCalls.contains("game_start"), "new room can start after recovery: " + dialogMessage[0]);
                frame = ui.step("timer", 0, Long.toString(now + 4500));
                check(frame.phase().equals("state_game_loading"), "match loading before simulated room disconnect");
                int leaveMessages = java.util.Collections.frequency(rpcCalls, "room_leave");
                frame = ui.step("network_room_lost", 0, "101");
                check(frame.phase().equals("state_lobby") && widget(frame, "role_name").text().equals("烟雾测试")
                                && dialogMessage[0].contains("已返回大厅")
                                && java.util.Collections.frequency(rpcCalls, "room_leave") == leaveMessages,
                        "disconnected match restores the lobby without sending to the dead room channel");
                result.putString("stream", result.getString("stream") + "PDE lobby, Start Game, practice room list, channel entry and creation, PDE match load/spawn/equip/grounded movement/jump/fire/reload/skill/medicine/flight/orbit/exit, character reselect, backpack paging, centered sign-in, avatar workshop selection and save, leaderboard previews, chest rewards, shop, audio and room disconnect recovery passed. Cocos login, map and remote player pixels verified when built for ARM, including player list, late join, movement, respawn and leave packets.\n");
            } finally {
                audio.close();
                remembered.clear();
            }
            finish(Activity.RESULT_OK, result);
        } catch (Throwable error) {
            Log.e(ScriptUi.TAG, "Smoke failure", error);
            result.putString("stream", "\n" + error + "\n");
            finish(Activity.RESULT_CANCELED, result);
        }
    }
    private static Object roomListFixture(boolean populated) throws IOException {
        var levels = ByteBuffer.allocate(256).order(ByteOrder.LITTLE_ENDIAN);
        levels.putInt(2);
        putLobbyLevel(levels, 401, 4, "测试地图");
        putLobbyLevel(levels, 801, 8, "测试爆破地图");
        levels.flip();

        var rooms = ByteBuffer.allocate(512).order(ByteOrder.LITTLE_ENDIAN);
        if (populated) {
            putLobbyRoom(rooms, 65537, "B 练习房", 3);
            putLobbyRoom(rooms, 65538, "A 练习房", 1);
        }
        rooms.putInt(0).flip();
        return java.util.Map.of("levels", LobbyPackets.readLevels(levels), "levelRevision", 1,
                "rooms", LobbyPackets.readRooms(rooms));
    }

    private static void putLobbyLevel(ByteBuffer packet, int id, int mode, String name) {
        packet.putLong(id);
        putLobbyString(packet, id == 401 ? "level1" : "level8");
        packet.put((byte) mode);
        putLobbyString(packet, name);
        putLobbyString(packet, "");
        packet.putInt(0).putInt(0);
    }

    private static java.util.Map<String, Object> practiceSnapshot(String name) throws IOException {
        return practiceSnapshot(name, "原版测试");
    }

    private static java.util.Map<String, Object> practiceSnapshot(String name, String playerName) throws IOException {
        return practiceSnapshot(name, playerName, 102L);
    }

    private static java.util.Map<String, Object> practiceSnapshot(String name, String playerName, long host) throws IOException {
        var room = GameLogin.littleEndian(512);
        putLobbyRoom(room, 65537, name, 1);
        room.flip();
        var info = LobbyPackets.readRoom(room, room.getInt(), true);
        info.put("SpawnTime", 3);
        info.put("HostId", host);
        var slots = GameLogin.littleEndian(1024);
        for (int i = 1; i <= 24; i++) {
            slots.put((byte) i).putShort((short) 0).putLong(i == 1 ? host : 0L);
            if (i == 1) {
                slots.put((byte) 1);
                putLobbyString(slots, playerName);
                slots.put((byte) 0).put((byte) 0).put((byte) 1).putInt(8);
                slots.put((byte) 0).putInt(0).put((byte) 0).putLong(0);
            }
        }
        slots.flip();
        return java.util.Map.of("room", info, "slots", LobbyPackets.readSlots(slots));
    }

    private static void putLobbyRoom(ByteBuffer packet, int id, String name, int players) {
        packet.putInt(id).put((byte) 1);
        putLobbyString(packet, name);
        putLobbyString(packet, "level1");
        packet.put((byte) 4);
        putLobbyString(packet, "测试房主");
        packet.put((byte) (id == 65538 ? 1 : 0)).put((byte) 8).put((byte) players).putLong(401L);
        packet.put((byte) 1).put((byte) 0).put((byte) 0).put((byte) 0).put((byte) 0);
        putLobbyString(packet, "");
        packet.put((byte) 0);
    }

    private static void putLobbyString(ByteBuffer packet, String value) {
        byte[] text = value.getBytes(StandardCharsets.UTF_8);
        packet.putInt(text.length).put(text);
    }

    private static String param(java.util.List<String> args, String key, String fallback) {
        for (int i = 1; i + 1 < args.size(); i += 2) if (args.get(i).equals(key)) return args.get(i + 1);
        return fallback;
    }

    private static void checkSavedPart(java.util.Map<String, String> saved, String name, int partId, int fieldCount)
            throws IOException {
        var data = LuaData.read("part=" + saved.get(name));
        var tuple = (java.util.Map<?, ?>) data.get("part");
        if (partId > 8) {
            check(tuple.size() == 1, "save contains one " + name + " layer");
            tuple = (java.util.Map<?, ?>) tuple.get(1L);
        }
        check(tuple.size() == fieldCount && Long.valueOf(partId).equals(tuple.get(2L)),
                "save uses the server's " + name + " tuple layout");
    }

    private ScriptUi.Scene pickWorkshopPart(ScriptUi ui, ScriptUi.Scene frame, String tab, String part) throws IOException {
        frame = tap(ui, frame, tab);
        var before = frame.preview().copy(android.graphics.Bitmap.Config.ARGB_8888, false);
        try {
            frame = tap(ui, frame, "avatar_b_1");
            check(frame.preview() != null && !frame.preview().sameAs(before), "PDE workshop renders " + part);
            return frame;
        } finally {
            before.recycle();
        }
    }

    private java.util.List<Integer> fireGesture(ScriptUi.Scene frame) {
        return battleButtonGesture(frame, "battle_fire");
    }

    private java.util.List<Integer> battleButtonGesture(ScriptUi.Scene frame, String name) {
        var touch = new BattleButtonTouch(frame, name);
        long now = SystemClock.uptimeMillis();
        var masks = touch.send(MotionEvent.ACTION_DOWN, frame, now);
        masks.addAll(touch.send(MotionEvent.ACTION_UP, frame, now));
        return masks;
    }

    private final class BattleButtonTouch {
        private final ArrayList<Integer> input = new ArrayList<>();
        private final String name;
        private SceneView view;
        BattleButtonTouch(ScriptUi.Scene frame, String name) {
            this.name = name;
            runOnMainSync(() -> {
                view = new SceneView(getTargetContext(), (operation, value, text) -> {
                    if (operation.equals("battle_input")) input.add(value);
                });
                view.present(frame);
                int exactly = View.MeasureSpec.EXACTLY;
                view.measure(View.MeasureSpec.makeMeasureSpec(1920, exactly), View.MeasureSpec.makeMeasureSpec(864, exactly));
                view.layout(0, 0, 1920, 864);
            });
        }

        ArrayList<Integer> send(int action, ScriptUi.Scene frame, long now) {
            runOnMainSync(() -> {
                input.clear();
                view.present(frame);
                var button = widget(frame, name);
                float scale = 864 / frame.height();
                float x = 960f + centerX(button) * scale;
                float y = 432f + (button.y() + button.h() / 2f) * scale;
                sendTouch(view, action, now, x, y);
            });
            return new ArrayList<>(input);
        }
    }

    private static boolean actorPoseChanged(java.util.List<PreviewRenderer.Draw> before,
                                            java.util.List<PreviewRenderer.Draw> after) {
        if (before.isEmpty() || before.size() != after.size()) return false;
        for (int i = 0; i < before.size(); i++) {
            if (!before.get(i).vertices().equals(after.get(i).vertices())) return true;
        }
        return false;
    }

    private java.util.List<PointerAction> doubleTapJumpWhileTouchingCamera(ScriptUi.Scene frame, long now) {
        var inputs = new ArrayList<PointerAction>();
        runOnMainSync(() -> {
            var view = new SceneView(getTargetContext(), (operation, value, text) -> {
                if (operation.equals("battle_input")) inputs.add(new PointerAction(operation, value, text));
            });
            int width = 1920, height = 864, exactly = View.MeasureSpec.EXACTLY;
            view.present(frame);
            view.measure(View.MeasureSpec.makeMeasureSpec(width, exactly), View.MeasureSpec.makeMeasureSpec(height, exactly));
            view.layout(0, 0, width, height);
            var jump = widget(frame, "battle_jump");
            float scale = height / frame.height();
            float jumpX = width / 2f + centerX(jump) * scale;
            float jumpY = height / 2f + (jump.y() + jump.h() / 2f) * scale;
            float cameraX = 400 * scale, cameraY = 300 * scale;
            sendTouch(view, MotionEvent.ACTION_DOWN, now, cameraX, cameraY);
            int secondFinger = 1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT;
            for (long tap : new long[]{now + 10, now + 100}) {
                sendTouch(view, MotionEvent.ACTION_POINTER_DOWN | secondFinger, tap, cameraX, cameraY, jumpX, jumpY);
                sendTouch(view, MotionEvent.ACTION_POINTER_UP | secondFinger, tap + 30, cameraX, cameraY, jumpX, jumpY);
                view.present(frame);
            }
            sendTouch(view, MotionEvent.ACTION_UP, now + 140, cameraX, cameraY);
        });
        check(inputs.size() == 4 && Long.toString(now + 100).equals(inputs.get(2).value()),
                "jump preserves the second press timestamp across frames");
        return inputs;
    }

    private java.util.List<Integer> movementGestures(ScriptUi.Scene frame) {
        var masks = new ArrayList<Integer>();
        runOnMainSync(() -> {
            var view = new SceneView(getTargetContext(), (operation, value, text) -> {
                if (operation.equals("battle_input")) masks.add(value);
            });
            view.present(frame);
            int width = 1920, height = 864, exactly = View.MeasureSpec.EXACTLY;
            view.measure(View.MeasureSpec.makeMeasureSpec(width, exactly), View.MeasureSpec.makeMeasureSpec(height, exactly));
            view.layout(0, 0, width, height);
            var stick = widget(frame, "battle_stick");
            var jump = widget(frame, "battle_jump");
            float scale = height / frame.height();
            float stickX = width / 2f + centerX(stick) * scale;
            float stickY = height / 2f + (stick.y() + stick.h() * .25f) * scale;
            float jumpX = width / 2f + centerX(jump) * scale;
            float jumpY = height / 2f + (jump.y() + jump.h() / 2f) * scale;
            long now = SystemClock.uptimeMillis();
            sendTouch(view, MotionEvent.ACTION_DOWN, now, stickX, stickY);
            sendTouch(view, MotionEvent.ACTION_POINTER_DOWN | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT),
                    now, stickX, stickY, jumpX, jumpY);
            sendTouch(view, MotionEvent.ACTION_POINTER_UP | (1 << MotionEvent.ACTION_POINTER_INDEX_SHIFT),
                    now, stickX, stickY, jumpX, jumpY);
            sendTouch(view, MotionEvent.ACTION_CANCEL, now, stickX, stickY);
            check(!view.dispatchBattleKey(new android.view.KeyEvent(0, android.view.KeyEvent.KEYCODE_D)), "right is no longer bound to D");
            check(view.dispatchBattleKey(new android.view.KeyEvent(0, android.view.KeyEvent.KEYCODE_L)), "the original settings profile binds L to right");
            check(view.dispatchBattleKey(new android.view.KeyEvent(1, android.view.KeyEvent.KEYCODE_L)), "release follows the PDE binding");
        });
        return masks;
    }

    private java.util.List<String> cameraGesture(ScriptUi.Scene frame, int cameraId) {
        var operations = new ArrayList<String>();
        var positions = new ArrayList<String>();
        runOnMainSync(() -> {
            var view = new SceneView(getTargetContext(), (operation, id, position) -> {
                if (id == cameraId) {
                    operations.add(operation);
                    positions.add(position);
                }
            });
            int width = 1920, height = 864, exactly = View.MeasureSpec.EXACTLY;
            view.present(frame);
            view.measure(View.MeasureSpec.makeMeasureSpec(width, exactly), View.MeasureSpec.makeMeasureSpec(height, exactly));
            view.layout(0, 0, width, height);
            float scale = height / frame.height();
            long now = SystemClock.uptimeMillis();
            sendTouch(view, MotionEvent.ACTION_DOWN, now, 400 * scale, 300 * scale);
            sendTouch(view, MotionEvent.ACTION_MOVE, now, 550 * scale, 340 * scale);
            sendTouch(view, MotionEvent.ACTION_MOVE, now, 550 * scale, 340 * scale);
            sendTouch(view, MotionEvent.ACTION_UP, now, 570 * scale, 350 * scale);
        });
        check(operations.equals(java.util.List.of("pointer_down", "battle_camera_move", "pointer_up")),
                "camera sends the touch endpoints and routes changed positions through the batched move: " + operations);
        return positions;
    }

    private static void sendTouch(SceneView view, int action, long now, float... points) {
        int count = points.length / 2;
        var pointers = new MotionEvent.PointerProperties[count];
        var coords = new MotionEvent.PointerCoords[count];
        for (int i = 0; i < count; i++) {
            pointers[i] = new MotionEvent.PointerProperties();
            pointers[i].id = i;
            pointers[i].toolType = MotionEvent.TOOL_TYPE_FINGER;
            coords[i] = new MotionEvent.PointerCoords();
            coords[i].x = points[i * 2];
            coords[i].y = points[i * 2 + 1];
        }
        var event = MotionEvent.obtain(now, now, action, count, pointers, coords,
                0, 0, 1, 1, 0, 0, android.view.InputDevice.SOURCE_TOUCHSCREEN, 0);
        view.dispatchTouchEvent(event);
        event.recycle();
    }

    private record PointerAction(String operation, int widget, String value) {}

    private ScriptUi.Scene tap(ScriptUi ui, ScriptUi.Scene frame, String name) throws IOException {
        return gesture(ui, frame, name, null, 0);
    }

    private ScriptUi.Scene gesture(ScriptUi ui, ScriptUi.Scene frame, String name, String destination,
                                   int buttonState) throws IOException {
        ScriptUi.Widget target = widget(frame, name);
        ScriptUi.Widget drop = destination == null ? target : widget(frame, destination);
        return gesture(ui, frame, target, drop, buttonState, destination != null);
    }

    private ScriptUi.Scene gesture(ScriptUi ui, ScriptUi.Scene frame, ScriptUi.Widget target,
                                   ScriptUi.Widget drop, int buttonState, boolean drag) throws IOException {
        ArrayList<PointerAction> actions = new ArrayList<>();
        runOnMainSync(() -> {
            SceneView view = new SceneView(getTargetContext(), (op, id, value) -> {
                // The temporary view is sized in logical coordinates for hit testing.
                if (!op.equals("viewport")) actions.add(new PointerAction(op, id, value));
            });
            view.present(frame);
            int width = Math.round(frame.width()), height = Math.round(frame.height());
            view.measure(View.MeasureSpec.makeMeasureSpec(width, View.MeasureSpec.EXACTLY),
                    View.MeasureSpec.makeMeasureSpec(height, View.MeasureSpec.EXACTLY));
            view.layout(0, 0, width, height);
            long now = SystemClock.uptimeMillis();
            var pointer = new MotionEvent.PointerProperties();
            pointer.id = 0;
            pointer.toolType = buttonState == 0 ? MotionEvent.TOOL_TYPE_FINGER : MotionEvent.TOOL_TYPE_MOUSE;
            var coords = new MotionEvent.PointerCoords();
            var source = buttonState == 0 ? android.view.InputDevice.SOURCE_TOUCHSCREEN : android.view.InputDevice.SOURCE_MOUSE;
            int[] events = drag ? new int[]{MotionEvent.ACTION_DOWN, MotionEvent.ACTION_MOVE, MotionEvent.ACTION_UP}
                    : new int[]{MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP};
            for (int event : events) {
                ScriptUi.Widget hit = event == MotionEvent.ACTION_DOWN ? target : drop;
                coords.x = width / 2f + hit.x() + hit.w() / 2f;
                coords.y = height / 2f + hit.y() + hit.h() / 2f;
                MotionEvent motion = MotionEvent.obtain(now, now, event, 1,
                        new MotionEvent.PointerProperties[]{pointer}, new MotionEvent.PointerCoords[]{coords},
                        0, buttonState, 1, 1, 0, 0, source, 0);
                view.dispatchTouchEvent(motion);
                motion.recycle();
            }
        });
        check(actions.stream().anyMatch(action -> action.widget() == target.id()), "touch reaches PDE control " + target.name() + " (" + target.text() + ") got " + actions);
        ScriptUi.Scene next = frame;
        for (var action : actions) next = ui.step(action.operation(), action.widget(), action.value());
        return next;
    }

    private static float minimapHeading(ScriptUi.Scene frame) {
        return Float.parseFloat(widget(frame, "battle_minimap").text().split(",")[2]);
    }

    private static PracticeRoomChannel.BattleEffect effectPacket(String hex) {
        var packet = ByteBuffer.wrap(java.util.HexFormat.of().parseHex(hex)).order(ByteOrder.LITTLE_ENDIAN);
        return PracticeRoomChannel.readBattleEffect(packet, 7);
    }

    private static PracticeRoomChannel newPeerFixture() throws Exception {
        var constructor = PracticeRoomChannel.class.getDeclaredConstructor(java.net.Socket.class, int.class);
        constructor.setAccessible(true);
        return constructor.newInstance(new java.net.Socket() {
            @Override public java.io.InputStream getInputStream() {
                return new java.io.ByteArrayInputStream(new byte[0]);
            }
        }, 1);
    }

    private long checkPeerRendering(ScriptUi ui, ScriptUi.Scene login, ScriptUi.Scene frame, BattleScene battle,
                                    PracticeRoomChannel channel, long time) throws Exception {
        var apply = PracticeRoomChannel.class.getDeclaredMethod("apply", ByteBuffer.class);
        apply.setAccessible(true);
        ByteBuffer packet = ByteBuffer.allocate(4096).order(ByteOrder.LITTLE_ENDIAN);
        packet.putShort((short) 102);
        putLobbyString(packet, "level17");
        packet.put((byte) 1).put((byte) 1).putInt(17).flip();
        apply.invoke(channel, packet);

        // Server sends character data before the initial roster, using length-prefixed avatar slots.
        putPeerAppearance(packet, 2);
        apply.invoke(channel, packet);
        check(channel.remotePlayers().isEmpty(), "SC103 alone does not spawn a peer");
        packet.clear();
        packet.putShort((short) 106).put((byte) 1).put(new byte[3]).put((byte) 2);
        putLobbyString(packet, "Other player");
        packet.put((byte) 0).put((byte) 1).put((byte) 1).putShort((short) 0);
        packet.putInt(2500).putShort((short) 2).putInt(0);
        packet.putFloat(-10).putFloat(.199f).putFloat(14).putFloat(0).putFloat(0).putFloat(0).putFloat(1);
        packet.putInt(0).put((byte) 1).put((byte) 0).put((byte) 1);
        packet.put((byte) 0).put(new byte[12]).put(new byte[12]).flip();
        apply.invoke(channel, packet);
        var peer = channel.remotePlayers().get(0);
        check(peer.uid() == 2 && peer.appearance().contains("airforce_hair_lod0") && peer.pose().x() == -10
                        && peer.weapon().equals("fca_ak47") && peer.device().model().equals("wing23_indie"),
                "SC103 appearance and equipment pair with SC106 position");
        var shown = ui.step("frame", 0, null);
        check(!shown.backdrop().sameAs(frame.backdrop()), "the compatible renderer displays the peer");
        shown = ui.step("timer", 0, Long.toString(time += 300));
        var world = battle.renderOnGpu(frame.width() / frame.height());
        check(world.peers().size() == 1 && world.peers().get(0).uid() == 2, "initial roster peer reaches the Cocos renderer");
        check(world.peers().get(0).draws().stream().anyMatch(part -> part.primitive().colorMap() != null && part.primitive().colorMap().toLowerCase(java.util.Locale.ROOT).contains("ak47")),
                "remote weapon uses the original PDE weapon definition: "
                        + world.peers().get(0).draws().stream().map(part -> part.primitive().colorMap()).toList());
        CocosSmoke.verify(this, login, shown, world);

        packet.clear();
        packet.putShort((short) 110).put((byte) 2).put((byte) 25).put((byte) 0x0F)
                .put((byte) (BattleMotion.FORWARD | BattleMotion.ON_GROUND)).putShort((short) 49)
                .putShort((short) (-9 * 256)).putShort((short) 51).putShort((short) (14 * 256))
                .putShort((short) 48000).putShort((short) 0).flip();
        apply.invoke(channel, packet);
        peer = channel.remotePlayers().get(0);
        check(peer.pose().x() == -9 && peer.pose().yaw() == 48000 / 8192f && (peer.buttons() & BattleMotion.FORWARD) != 0,
                "SC110 reads ping, position and unsigned yaw in wire order");
        var beforeMove = world.peers().get(0).camera();
        ui.step("frame", 0, null);
        ui.step("timer", 0, Long.toString(time += 120));
        world = battle.renderOnGpu(frame.width() / frame.height());
        check(world.peers().size() == 1 && !java.util.Arrays.equals(beforeMove, world.peers().get(0).camera()),
                "remote motion reaches the world transform");

        packet.clear();
        packet.putShort((short) 108).put((byte) 2).flip();
        apply.invoke(channel, packet);
        ui.step("frame", 0, null);
        check(battle.renderOnGpu(frame.width() / frame.height()).peers().isEmpty(), "remote leave removes the model");
        putPeerAppearance(packet, 3);
        apply.invoke(channel, packet);
        putPeerSpawn(packet, 3, -10, 14);
        apply.invoke(channel, packet);
        packet.clear();
        packet.putShort((short) 107).put((byte) 3).put((byte) 1).flip();
        apply.invoke(channel, packet);
        ui.step("frame", 0, null);
        world = battle.renderOnGpu(frame.width() / frame.height());
        check(world.peers().size() == 1 && world.peers().get(0).uid() == 3, "late join spawns another remote player");
        putPeerSpawn(packet, 3, -8, 14);
        var beforeRespawn = world.peers().get(0).camera();
        apply.invoke(channel, packet);
        ui.step("frame", 0, null);
        world = battle.renderOnGpu(frame.width() / frame.height());
        check(world.peers().size() == 1 && !java.util.Arrays.equals(beforeRespawn, world.peers().get(0).camera()),
                "remote respawn applies position immediately");
        packet.clear();
        packet.putShort((short) 12).flip();
        apply.invoke(channel, packet);
        check(channel.remotePlayers().isEmpty(), "leave match resets the remote roster");
        channel.poll(); // This packet fixture drives only peers, the outer smoke provides local room events.
        ui.step("frame", 0, null);
        return time;
    }

    private static void putPeerAppearance(ByteBuffer packet, int uid) throws IOException {
        packet.clear();
        packet.putShort((short) 103).put((byte) uid);
        putTestCharacterHeader(packet);
        packet.putInt(1);
        putTestWeapon(packet, 1, 1, 30);
        Map<?, ?> parts = (Map<?, ?>) LuaData.read("name=" + PILOT).get("name");
        for (String key : AVATAR_PARTS) putLobbyString(packet, (String) parts.get(key));
        for (int i = 0; i < 5; i++) putLobbyString(packet, i == 0 ? "wing23_indie" : "");
        packet.flip();
    }

    private static void putPeerSpawn(ByteBuffer packet, int uid, float x, float z) {
        packet.clear();
        packet.putShort((short) 111).put((byte) uid).putInt(2500).putShort((short) 2).putFloat(0);
        packet.putFloat(x).putFloat(.199f).putFloat(z).putFloat(0).flip();
    }

    private static void checkBattleClipPackets() throws IOException {
        var packet = ByteBuffer.allocate(512).order(ByteOrder.LITTLE_ENDIAN);
        packet.put(new byte[3]).put((byte) 2);
        putLobbyString(packet, "Fixture");
        packet.put(new byte[43]).putInt(1);
        putTestWeapon(packet, 2, 1, 30);
        packet.put(new byte[3]).put((byte) 0).put(new byte[12]);
        packet.putInt(1).put((byte) 2).put((byte) 2).putLong(10101);
        putLobbyString(packet, "fca_ak47");
        packet.put((byte) 3);
        putLobbyString(packet, "AK47");
        packet.put((byte) 1).putInt(1);
        putLobbyString(packet, "ammo_one_clip");
        packet.putInt(30).putInt(30).putInt(0).putInt(0).flip();
        var loadout = PracticeRoomChannel.readLoadoutSlots(packet);
        check(!packet.hasRemaining() && loadout.equals(java.util.Map.of(10101L, 2)), "SC106 maps item IDs to weapon slots");
        packet.clear();
        packet.putLong(10101);
        putLobbyString(packet, "ammo_in_clip");
        packet.putInt(30).put((byte) 1).flip();
        var clip = PracticeRoomChannel.readReloadedClip(packet, loadout);
        check(java.util.Arrays.equals(clip, new int[]{2, 30}), "SC143 updates the identified slot's magazine");
    }

    private record UtilityFixture(java.util.Map<Integer, Object> equipment, java.util.Map<String, Object> device) {}

    private static void checkJumpFlightInput() {
        var spawn = new BattleScene.View(0, 0, 0, 0, 0, 0);
        BattleMotion.Trace floor = (x, y, z, dx, dy, dz) -> dy < 0 && y >= 0 && y < -dy ? y / -dy : 1;
        var motion = new BattleMotion(spawn, floor);
        motion.configureFlight(BackDevice.parse("wing23_indie").fallbackFlight());
        for (int buttons : new int[]{BattleMotion.JUMP, 0, BattleMotion.JUMP}) motion.input(buttons);
        var jump = motion.advance(1000, false, 0);
        check(jump != null && jump.y() > 0 && !jump.backDevice(), "double tapping with a wing only jumps");
        for (long now = 1042; now <= 1840; now += 42) {
            motion.advance(now, false, 0);
            check(!motion.flying(), "holding jump never deploys the wing");
        }
        check(motion.grounded(), "holding the jump button does not jump again after landing");
        check(motion.toggleFlight() && motion.advance(1882, false, 0).backDevice(), "the flight action alone starts the wing");
    }

    private static UtilityFixture battleUtilities(String resource, float... motion) throws IOException {
        var packet = ByteBuffer.allocate(2048).order(ByteOrder.LITTLE_ENDIAN);
        putTestCharacterHeader(packet);
        packet.putInt(8);
        putTestWeapon(packet, 1, 1, 30);
        putTestUtility(packet, 4, 1, 11, "spurt", 22, 0, 1);
        putTestUtility(packet, 5, 1, 2, "latent", 23, 0, 1);
        putTestUtility(packet, 6, 1, 13, "snare", 25, 0, 1);
        putTestUtility(packet, 8, 1, 0, "cure", 22, 8, 1);
        putTestUtility(packet, 10, 1, 6, "vitals", 0, 0, 0);
        putTestUtility(packet, 11, 1, 14, "energy", 20, 5, 1);
        putTestUtility(packet, 13, 3, 2, "bandage_02", 15, 0, 2);
        packet.put("{'fixture}',{1,2}}".getBytes(StandardCharsets.UTF_8));
        for (int i = 1; i < 18; i++) packet.put((byte) '{').put((byte) '}');
        putLobbyString(packet, resource);
        for (int i = 0; i < 10; i++) putLobbyString(packet, i == 4 ? "gesture" : "");
        for (int i = 0; i < 4; i++) packet.putInt(0);
        packet.putInt(motion.length);
        for (float value : motion) packet.putFloat(value);
        packet.flip();
        var equipment = PracticeRoomChannel.readBattleEquipment(packet);
        var device = PracticeRoomChannel.readBackDevice(packet);
        check(!packet.hasRemaining(), "equipment and back device consume the corresponding parts of SC103");
        return new UtilityFixture(equipment, device);
    }

    private static void putTestUtility(ByteBuffer packet, int slot, int type, int subtype, String resource,
                                       float cooldown, float range, int countOrUsable) {
        packet.put((byte) slot).put((byte) type).put((byte) subtype);
        putLobbyString(packet, resource);
        putLobbyString(packet, resource);
        packet.putFloat(cooldown).putFloat(range);
        if (type == 3) packet.putShort((short) countOrUsable);
        else packet.put((byte) countOrUsable);
    }

    private static java.util.Map<Integer, Object> battleEquipment(int subtype, int ammo) throws IOException {
        var packet = ByteBuffer.allocate(512).order(ByteOrder.LITTLE_ENDIAN);
        putTestCharacterHeader(packet);
        packet.putInt(subtype == 1 ? 1 : 2);
        putTestWeapon(packet, 1, subtype, ammo);
        if (subtype != 1) putTestWeapon(packet, 2, 1, 30);
        packet.flip();
        var equipment = PracticeRoomChannel.readBattleEquipment(packet);
        check(!packet.hasRemaining(), "equipment parser consumes all weapon data");
        return equipment;
    }

    private static void putTestCharacterHeader(ByteBuffer packet) {
        packet.put((byte) 0).putLong(1024);
        putLobbyString(packet, "Fixture");
        packet.putInt(1).putInt(0).put((byte) 0).putLong(0);
        putLobbyString(packet, "");
        packet.put((byte) 1).put((byte) 0).putInt(2522);
        for (int i = 0; i < 4; i++) packet.putFloat(1);
    }

    private static void putTestWeapon(ByteBuffer packet, int slot, int subtype, int ammo) {
        packet.put((byte) slot).put((byte) 2).put((byte) subtype);
        String resource = switch (subtype) {
            case 6 -> "knives_05";
            case 13 -> "shield_01";
            default -> "fca_ak47";
        };
        putLobbyString(packet, resource);
        putLobbyString(packet, resource);
        packet.putFloat(.18f).putFloat(10).putFloat(.1f);
        if (subtype == 1) {
            packet.putInt(ammo).putFloat(1).put((byte) 0).putInt(1).putInt(0).putInt(0);
        } else {
            packet.putInt(1000);
        }
        packet.put((byte) 0).put((byte) 3);
    }

    private static String measureOrbit(ScriptUi ui, ScriptUi.Scene frame) throws IOException {
        int camera = widget(frame, "battle_camera_touch").id();
        ui.step("pointer_down", camera, "100,100");
        long[] times = new long[60];
        for (int i = 0; i < times.length + 8; i++) {
            String point = (100 + i * 6) + "," + (100 + i % 12);
            long start = System.nanoTime();
            ui.step("pointer_move", camera, point);
            if (i >= 8) times[i - 8] = System.nanoTime() - start;
        }
        ui.step("pointer_up", camera, "502,107");
        ui.step("pointer_down", camera, "502,107");
        ui.step("pointer_move", camera, "100,100");
        ui.step("pointer_up", camera, "100,100");
        java.util.Arrays.sort(times);
        return String.format(java.util.Locale.ROOT,
                "level17 60 orbit frames: median %.2f ms, p95 %.2f ms%n", times[30] / 1e6, times[56] / 1e6);
    }

    private void capture(ScriptUi.Scene frame, String filename) throws IOException {
        capture(frame, filename, 1440, 1080);
    }

    private void capture(ScriptUi.Scene frame, String filename, int width, int height) throws IOException {
        var context = getTargetContext();
        var image = android.graphics.Bitmap.createBitmap(width, height, android.graphics.Bitmap.Config.ARGB_8888);
        runOnMainSync(() -> {
            var view = new SceneView(context, (operation, widget, value) -> {});
            view.present(frame);
            int exactly = android.view.View.MeasureSpec.EXACTLY;
            view.measure(android.view.View.MeasureSpec.makeMeasureSpec(width, exactly),
                    android.view.View.MeasureSpec.makeMeasureSpec(height, exactly));
            view.layout(0, 0, width, height);
            view.draw(new android.graphics.Canvas(image));
        });
        try (var png = context.openFileOutput(filename, 0)) {
            image.compress(android.graphics.Bitmap.CompressFormat.PNG, 100, png);
        } finally {
            image.recycle();
        }
    }

    private static void checkWorkshopTabs(ScriptUi.Scene frame, String panel) {
        int panelOrder = frame.widgets().indexOf(widget(frame, panel));
        for (int tab = 1; tab <= 5; tab++) {
            var button = widget(frame, "btn_main_" + tab);
            check(button.enabled() && button.click() && button.bitmap() != null
                            && frame.widgets().indexOf(button) > panelOrder,
                    "workshop category " + tab + " stays visible above " + panel);
        }
    }

    private static void checkMatchHud(ScriptUi.Scene frame, float aspect) {
        var camera = widget(frame, "battle_camera_touch");
        var settings = widget(frame, "battle_menu");
        var map = widget(frame, "battle_map_status");
        var health = widget(frame, "battle_hp_panel");
        var ammo = widget(frame, "battle_ammo_panel");
        float right = frame.width() / 2f, bottom = frame.height() / 2f;
        float margin = settings.x() + right;
        check(margin > 0 && margin < 32, "HUD is anchored near the full screen edges");
        checkNear(settings.y() + bottom, margin, "settings top margin");
        checkNear(map.y(), settings.y(), "map and settings top alignment");
        checkNear(right - map.x() - map.w(), margin, "map right margin");
        checkNear(centerX(widget(frame, "battle_ping")), centerX(widget(frame, "battle_minimap")),
                "ping and minimap share their center line");
        checkNear(health.x() + right, margin, "health left margin");
        checkNear(right - ammo.x() - ammo.w(), margin, "ammo right margin");
        checkNear(bottom - health.y() - health.h(), margin, "health bottom margin");
        checkNear(bottom - ammo.y() - ammo.h(), margin, "ammo bottom margin");
        checkNear(centerX(widget(frame, "battle_scores")), 0, "scoreboard is centered");
        var red = widget(frame, "battle_score_red");
        var blue = widget(frame, "battle_score_blue");
        checkNear(centerX(red), -centerX(blue), "score badges mirror each other");
        checkNear(red.y(), blue.y(), "score badges share a baseline");
        var first = widget(frame, "battle_slot_1");
        float stride = widget(frame, "battle_slot_2").x() - first.x();
        check(stride > first.w(), "equipment frames have a gap");
        for (int i = 1; i <= 12; i++) {
            var slot = widget(frame, "battle_slot_" + i);
            checkNear(slot.x(), first.x() + (i - 1) * stride, "equipment slot spacing " + i);
            checkNear(slot.w(), first.w(), "equipment slot width " + i);
            checkNear(slot.h(), first.h(), "equipment slot height " + i);
            checkNear(bottom - slot.y() - slot.h(), margin, "equipment slot bottom margin " + i);
        }
        var last = widget(frame, "battle_slot_12");
        checkNear(first.x(), -(last.x() + last.w()), "equipment bar is centered");
        check(health.x() + health.w() < first.x() && last.x() + last.w() < ammo.x(),
                "equipment bar has clearance from health and ammo");
        checkNear(camera.x(), -right, "camera touch left edge");
        checkNear(camera.y(), -bottom, "camera touch top edge");
        checkNear(camera.w(), frame.width(), "camera touch covers the full width");
        checkNear(camera.h(), frame.height(), "camera touch covers the full height");
        check(Math.abs(frame.width() / frame.height() - aspect) < .001f, "HUD viewport aspect ratio");
        var backdrop = frame.backdrop();
        check(backdrop != null && Math.abs((float) backdrop.getWidth() / backdrop.getHeight() - aspect) < .01f,
                "battle backdrop aspect ratio follows the HUD viewport");
    }

    private static float centerX(ScriptUi.Widget widget) {
        return widget.x() + widget.w() / 2f;
    }

    private static void checkNear(float actual, float expected, String message) {
        check(Math.abs(actual - expected) < .1f, message + ": expected " + expected + ", got " + actual);
    }

    private static void check(boolean expression, String message) {
        if (!expression) throw new AssertionError(message);
    }
    private static ScriptUi.Widget widget(ScriptUi.Scene frame, String name) {
        return frame.widgets().stream().filter(w -> w.name().equals(name)).findFirst().orElseThrow(() -> new AssertionError(name));
    }
}


