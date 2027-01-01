using System.Text;

namespace LolDesktop.Core.Logic.Champions;

/// <summary>
/// Community nickname &amp; pinyin index for League of Legends champions (keyed by normalized English alias).
/// Supports zero-allocation exact, Chinese nickname, full pinyin, and pinyin-initial matching
/// for both static entries and dynamically merged HeroList keywords.
/// </summary>
public static class ChampionNicknames
{
    private sealed record SearchEntry(string[] Nicknames, string SearchBlob);

    public static readonly IReadOnlyDictionary<string, string[]> ByAlias = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        // 上路
        ["aatrox"] = ["暗裔剑魔", "剑魔", "亚托克斯", "吸血鬼剑"],
        ["ambessa"] = ["铁血狼母", "安蓓萨", "狼母"],
        ["camille"] = ["青钢影", "卡蜜尔", "青钢", "钢丝"],
        ["chogath"] = ["虚空恐惧", "大虫子", "虫子", "科加斯"],
        ["darius"] = ["诺克萨斯之手", "诺手", "诺克", "德莱厄斯", "牛头人杀手"],
        ["drmundo"] = ["祖安狂人", "蒙多", "蒙多医生", "mundo"],
        ["fiora"] = ["无双剑姬", "剑姬", "菲奥娜"],
        ["gangplank"] = ["海洋之灾", "船长", "普朗克"],
        ["garen"] = ["德玛西亚之力", "盖伦", "德玛", "草丛伦", "大宝剑"],
        ["gnar"] = ["迷失之牙", "纳尔", "蜥蜴"],
        ["gragas"] = ["酒桶", "古拉加斯"],
        ["gwen"] = ["灵罗娃娃", "格温", "剪刀妹"],
        ["illaoi"] = ["海兽祭司", "触手妈", "俄洛伊", "大触"],
        ["irelia"] = ["刀锋舞者", "刀妹", "艾瑞莉娅"],
        ["jax"] = ["武器大师", "武器", "贾克斯", "跳跳虎"],
        ["jayce"] = ["未来守护者", "杰斯", "双修"],
        ["kayle"] = ["正义天使", "凯尔", "天使", "大天使"],
        ["kennen"] = ["狂暴之心", "凯南", "电耗子"],
        ["kled"] = ["暴怒骑士", "克烈", "小矮子"],
        ["ksante"] = ["纳祖芒荣耀", "奎桑提", "黑哥"],
        ["malphite"] = ["熔岩巨兽", "石头人", "石头", "墨菲特"],
        ["maokai"] = ["扭曲树精", "茂凯", "大树"],
        ["monkeyking"] = ["齐天大圣", "悟空", "猴哥", "猴子", "wukong"],
        ["mordekaiser"] = ["铁铠冥魂", "莫德凯撒", "铁男"],
        ["mundo"] = ["祖安狂人", "蒙多", "蒙多医生", "drmundo"],
        ["nasus"] = ["沙漠死神", "狗头", "内瑟斯"],
        ["olaf"] = ["狂战士", "奥拉夫", "疯狗", "斧男"],
        ["ornn"] = ["山隐之焰", "奥恩", "铁匠"],
        ["pantheon"] = ["不屈之枪", "潘森", "斯巴达"],
        ["poppy"] = ["圣锤之毅", "波比", "小矮子铁匠"],
        ["quinn"] = ["德玛西亚之翼", "奎因", "鸟人"],
        ["renekton"] = ["荒漠屠夫", "鳄鱼", "雷克顿"],
        ["riven"] = ["放逐之刃", "锐雯", "光速QA", "断剑"],
        ["rumble"] = ["机械公敌", "兰博"],
        ["sett"] = ["腕豪", "瑟提", "拳皇", "劲夫"],
        ["shen"] = ["暮光之眼", "慎", "腰子"],
        ["singed"] = ["炼金术士", "炼金", "辛吉德", "毒男"],
        ["sion"] = ["亡灵战神", "塞恩", "亡灵", "老司机"],
        ["teemo"] = ["迅捷斥候", "提莫", "蘑菇", "提百万"],
        ["trundle"] = ["巨魔之王", "巨魔", "特朗德尔"],
        ["tryndamere"] = ["蛮族之王", "蛮王", "蛮子", "泰达米尔"],
        ["urgot"] = ["无畏战车", "厄加特", "螃蟹"],
        ["vladimir"] = ["猩红收割者", "吸血鬼", "弗拉基米尔"],
        ["volibear"] = ["不灭狂雷", "雷霆咆哮", "沃利贝尔", "狗熊"],
        ["yone"] = ["封魔剑魂", "永恩", "亚索的哥哥"],
        ["yorick"] = ["牧魂人", "掘墓", "约里克"],

        // 打野
        ["amumu"] = ["殇之木乃伊", "木木", "阿木木", "哭泣的木乃伊"],
        ["belveth"] = ["虚空女皇", "卑尔维斯", "女皇", "大鱼"],
        ["briar"] = ["狂厄蔷薇", "贝蕾亚", "布蕾尔", "吸血鬼萝莉"],
        ["diana"] = ["皎月女神", "皎月", "黛安娜", "月女"],
        ["ekko"] = ["时间刺客", "艾克", "无限循环"],
        ["elise"] = ["蜘蛛女皇", "伊莉丝", "蜘蛛"],
        ["evelynn"] = ["痛苦之拥", "寡妇", "伊芙琳", "寡妇制造者"],
        ["fiddlesticks"] = ["远古恐惧", "稻草人", "费德提克"],
        ["graves"] = ["法外狂徒", "男枪", "格雷福斯", "枪手"],
        ["hecarim"] = ["战争之影", "人马", "赫卡里姆", "半人马"],
        ["heimerdinger"] = ["大发明家", "大头", "黑默丁格", "三炮"],
        ["ivern"] = ["翠神", "艾翁", "树人"],
        ["jarvaniv"] = ["德玛西亚皇子", "皇子", "嘉文四世", "嘉文"],
        ["karthus"] = ["死亡颂唱者", "死歌", "卡尔萨斯"],
        ["kayn"] = ["影流之镰", "凯隐", "蓝凯", "红凯"],
        ["khazix"] = ["虚空掠夺者", "螳螂", "卡兹克"],
        ["kindred"] = ["永猎双子", "千珏", "羊刀"],
        ["leesin"] = ["盲僧", "瞎子", "瞎", "李青", "盲僧李青"],
        ["lillia"] = ["含羞蓓蕾", "莉莉娅", "小鹿"],
        ["masteryi"] = ["无极剑圣", "剑圣", "易大师", "易"],
        ["nidalee"] = ["狂野女猎手", "豹女", "奈德丽", "美洲狮"],
        ["nocturne"] = ["永恒梦魇", "梦魇", "魔腾"],
        ["nunu"] = ["雪原双子", "雪人", "努努", "努努和威朗普", "雪人骑士"],
        ["rammus"] = ["披甲龙龟", "龙龟", "拉莫斯"],
        ["reksai"] = ["虚空遁地兽", "挖掘机", "雷克塞"],
        ["rengar"] = ["傲之追猎者", "狮子狗", "雷恩加尔"],
        ["sejuani"] = ["北地之怒", "凛冬之怒", "猪妹", "瑟庄妮"],
        ["shaco"] = ["恶魔小丑", "小丑", "萨科"],
        ["shyvana"] = ["龙血武姬", "龙女", "希瓦娜"],
        ["skarner"] = ["上古领主", "水晶先锋", "蝎子", "斯卡纳"],
        ["sylas"] = ["解脱者", "塞拉斯", "锁匠"],
        ["udyr"] = ["兽灵行者", "乌迪尔", "野兽"],
        ["vi"] = ["皮城执法官", "蔚", "拳妹"],
        ["viego"] = ["破败之王", "佛耶戈", "失落的王"],
        ["warwick"] = ["祖安怒兽", "狼人", "沃里克", "祖安之怒"],
        ["xinzhao"] = ["德邦总管", "赵信", "菊花信"],
        ["zac"] = ["生化魔人", "扎克", "绿巨人"],

        // 中路
        ["ahri"] = ["九尾妖狐", "狐狸", "阿狸", "九尾"],
        ["akali"] = ["离群之刺", "阿卡丽", "刺客"],
        ["akshan"] = ["影哨", "阿克尚"],
        ["anivia"] = ["冰晶凤凰", "冰鸟", "艾尼维亚"],
        ["annie"] = ["黑暗之女", "火女", "安妮", "小熊"],
        ["aurelionsol"] = ["铸星龙王", "龙王", "索尔", "奥瑞利安索尔"],
        ["aurora"] = ["双界灵兔", "阿萝拉", "兔子"],
        ["azir"] = ["沙漠皇帝", "沙皇", "阿兹尔"],
        ["brand"] = ["复仇焰魂", "火男", "布兰德"],
        ["cassiopeia"] = ["魔蛇之拥", "蛇女", "卡西奥佩娅"],
        ["corki"] = ["英勇投弹手", "飞机", "库奇"],
        ["fizz"] = ["潮汐海灵", "小鱼人", "小鱼", "菲兹"],
        ["galio"] = ["正义巨像", "加里奥", "石像鬼"],
        ["hwei"] = ["异画师", "慧", "彗", "画师"],
        ["kassadin"] = ["虚空行者", "卡萨丁"],
        ["katarina"] = ["不祥之刃", "卡特", "卡特琳娜"],
        ["leblanc"] = ["诡术妖姬", "妖姬", "乐芙兰"],
        ["lissandra"] = ["冰霜女巫", "冰女", "丽桑卓"],
        ["lux"] = ["光辉女郎", "光辉", "拉克丝"],
        ["malzahar"] = ["虚空先知", "蚂蚱", "玛尔扎哈"],
        ["mel"] = ["流光镜影", "梅尔"],
        ["naafiri"] = ["百裂冥犬", "纳亚菲利", "那菲利", "狗子"],
        ["neeko"] = ["万花通灵", "妮蔻", "变色龙"],
        ["orianna"] = ["发条魔灵", "发条", "奥莉安娜"],
        ["qiyana"] = ["元素女皇", "奇亚娜"],
        ["ryze"] = ["符文法师", "瑞兹", "光头", "蓝皮"],
        ["swain"] = ["诺克萨斯统领", "策士统领", "乌鸦", "斯维因"],
        ["syndra"] = ["暗黑元首", "辛德拉", "球女"],
        ["taliyah"] = ["岩雀", "塔莉垭"],
        ["talon"] = ["刀锋之影", "泰隆", "男刀"],
        ["twistedfate"] = ["卡牌大师", "卡牌", "崔斯特", "TF"],
        ["veigar"] = ["邪恶小法师", "小法师", "小法", "维迦"],
        ["velkoz"] = ["虚空之眼", "维克兹", "大眼", "大眼怪"],
        ["vex"] = ["愁云使者", "薇古丝", "小恶魔"],
        ["viktor"] = ["奥术先驱", "机械先驱", "三只手", "维克托"],
        ["xerath"] = ["远古巫灵", "泽拉斯", "移动炮台"],
        ["yasuo"] = ["疾风剑豪", "亚索", "风男", "托儿索"],
        ["zed"] = ["影流之主", "劫", "儿童劫", "忍者"],
        ["ziggs"] = ["爆破鬼才", "炸弹人", "吉格斯"],
        ["zoe"] = ["暮光星灵", "佐伊", "淘气包"],
        ["zyra"] = ["荆棘之兴", "婕拉", "花女"],

        // 下路（射手）
        ["aphelios"] = ["残月之肃", "厄斐琉斯", "月男", "月神"],
        ["ashe"] = ["寒冰射手", "寒冰", "艾希"],
        ["caitlyn"] = ["皮城女警", "女警", "凯特琳"],
        ["draven"] = ["荣耀行刑官", "文森特", "德莱文"],
        ["ezreal"] = ["探险家", "EZ", "伊泽瑞尔", "小黄毛"],
        ["jhin"] = ["戏命师", "烬", "四发"],
        ["jinx"] = ["暴走萝莉", "金克丝", "金克斯", "疯丫头"],
        ["kaisa"] = ["虚空之女", "卡莎"],
        ["kalista"] = ["复仇之矛", "滑板鞋", "卡莉丝塔"],
        ["kogmaw"] = ["深渊巨口", "大嘴", "克格莫"],
        ["lucian"] = ["圣枪游侠", "奥巴马", "卢锡安"],
        ["missfortune"] = ["赏金猎人", "女枪", "厄运小姐", "好运姐"],
        ["nilah"] = ["不羁之悦", "尼菈", "鞭女"],
        ["samira"] = ["沙漠玫瑰", "莎弥拉"],
        ["senna"] = ["涤魂圣枪", "赛娜"],
        ["sivir"] = ["战争女神", "轮子妈", "希维尔"],
        ["smolder"] = ["炽炎雏龙", "斯莫德", "小奶龙", "小火龙"],
        ["tristana"] = ["麦林炮手", "小炮", "崔丝塔娜"],
        ["twitch"] = ["瘟疫之源", "老鼠", "图奇"],
        ["varus"] = ["惩戒之箭", "韦鲁斯"],
        ["vayne"] = ["暗夜猎手", "VN", "薇恩", "银弩"],
        ["xayah"] = ["逆羽", "霞"],
        ["zeri"] = ["祖安花火", "泽丽"],

        // 辅助
        ["alistar"] = ["牛头酋长", "牛头", "老牛", "牛头人", "阿利斯塔"],
        ["bard"] = ["星界游神", "巴德"],
        ["blitzcrank"] = ["蒸汽机器人", "机器人", "布里茨"],
        ["braum"] = ["弗雷尔卓德之心", "布隆", "大叔"],
        ["janna"] = ["风暴之怒", "风女", "迦娜"],
        ["karma"] = ["天启者", "卡尔玛", "卡玛"],
        ["leona"] = ["曙光女神", "日女", "蕾欧娜"],
        ["lulu"] = ["仙灵女巫", "璐璐", "露露"],
        ["milio"] = ["明烛", "米利欧", "小火男"],
        ["morgana"] = ["堕落天使", "莫甘娜"],
        ["nami"] = ["唤潮鲛姬", "娜美", "美人鱼"],
        ["nautilus"] = ["深海泰坦", "泰坦", "诺提勒斯"],
        ["pyke"] = ["血港鬼影", "派克", "钩子男"],
        ["rakan"] = ["幻翎", "洛"],
        ["rell"] = ["镕铁少女", "芮尔", "蕊尔", "铁女"],
        ["renata"] = ["炼金男爵", "烈娜塔", "芮娜塔", "娜娜", "renataglasc"],
        ["seraphine"] = ["星籁歌姬", "萨勒芬妮", "歌姬", "瑟拉菲娜"],
        ["sona"] = ["琴瑟仙女", "琴女", "娑娜"],
        ["soraka"] = ["众星之子", "奶妈", "索拉卡"],
        ["tahmkench"] = ["河流之王", "塔姆", "蛤蟆", "大嘴蛤"],
        ["taric"] = ["瓦洛兰之盾", "宝石", "塔里克"],
        ["thresh"] = ["魂锁典狱长", "锤石", "钩子机器"],
        ["yuumi"] = ["魔法猫咪", "悠米", "猫", "猫咪"],
        ["zilean"] = ["时光守护者", "基兰", "时光老头", "时光"]
    };

    /// <summary>
    /// Compact zero-dependency CJK-to-pinyin lookup covering every Chinese character used across
    /// LoL champion names, titles, and community nicknames (NativeAOT-safe).
    /// </summary>
    private static readonly Dictionary<char, string> CharPinyin = new()
    {
        ['阿'] = "a", ['矮'] = "ai", ['艾'] = "ai", ['安'] = "an", ['暗'] = "an", ['傲'] = "ao", ['奥'] = "ao", ['巴'] = "ba",
        ['白'] = "bai", ['百'] = "bai", ['败'] = "bai", ['半'] = "ban", ['板'] = "ban", ['邦'] = "bang", ['包'] = "bao", ['宝'] = "bao",
        ['暴'] = "bao", ['爆'] = "bao", ['豹'] = "bao", ['倍'] = "bei", ['北'] = "bei", ['卑'] = "bei", ['蓓'] = "bei", ['贝'] = "bei",
        ['比'] = "bi", ['变'] = "bian", ['鞭'] = "bian", ['冰'] = "bing", ['博'] = "bo", ['波'] = "bo", ['不'] = "bu", ['布'] = "bu",
        ['才'] = "cai", ['残'] = "can", ['草'] = "cao", ['策'] = "ce", ['唱'] = "chang", ['常'] = "chang", ['潮'] = "chao", ['车'] = "che",
        ['城'] = "cheng", ['惩'] = "cheng", ['斥'] = "chi", ['炽'] = "chi", ['虫'] = "chong", ['丑'] = "chou", ['仇'] = "chou", ['愁'] = "chou",
        ['触'] = "chu", ['雏'] = "chu", ['船'] = "chuan", ['锤'] = "chui", ['刺'] = "ci", ['茨'] = "ci", ['丛'] = "cong", ['崔'] = "cui",
        ['翠'] = "cui", ['大'] = "da", ['打'] = "da", ['达'] = "da", ['呆'] = "dai", ['戴'] = "dai", ['黛'] = "dai", ['弹'] = "dan",
        ['刀'] = "dao", ['稻'] = "dao", ['德'] = "de", ['的'] = "de", ['灯'] = "deng", ['地'] = "di", ['帝'] = "di", ['敌'] = "di",
        ['涤'] = "di", ['蒂'] = "di", ['迪'] = "di", ['典'] = "dian", ['电'] = "dian", ['丁'] = "ding", ['东'] = "dong", ['冬'] = "dong",
        ['动'] = "dong", ['毒'] = "du", ['断'] = "duan", ['盾'] = "dun", ['遁'] = "dun", ['顿'] = "dun", ['堕'] = "duo", ['多'] = "duo",
        ['夺'] = "duo", ['俄'] = "e", ['厄'] = "e", ['恶'] = "e", ['鳄'] = "e", ['恩'] = "en", ['儿'] = "er", ['尔'] = "er",
        ['发'] = "fa", ['法'] = "fa", ['放'] = "fang", ['斐'] = "fei", ['菲'] = "fei", ['费'] = "fei", ['飞'] = "fei", ['分'] = "fen",
        ['芬'] = "fen", ['凤'] = "feng", ['封'] = "feng", ['疯'] = "feng", ['锋'] = "feng", ['风'] = "feng", ['佛'] = "fo", ['复'] = "fu",
        ['夫'] = "fu", ['妇'] = "fu", ['弗'] = "fu", ['斧'] = "fu", ['福'] = "fu", ['符'] = "fu", ['芙'] = "fu", ['辅'] = "fu",
        ['釜'] = "fu", ['盖'] = "gai", ['甘'] = "gan", ['港'] = "gang", ['钢'] = "gang", ['割'] = "ge", ['哥'] = "ge", ['戈'] = "ge",
        ['格'] = "ge", ['歌'] = "ge", ['公'] = "gong", ['狗'] = "gou", ['钩'] = "gou", ['古'] = "gu", ['菇'] = "gu", ['寡'] = "gua",
        ['怪'] = "guai", ['官'] = "guan", ['管'] = "guan", ['光'] = "guang", ['瑰'] = "gui", ['诡'] = "gui", ['鬼'] = "gui", ['龟'] = "gui",
        ['滚'] = "gun", ['哈'] = "ha", ['蛤'] = "ha", ['海'] = "hai", ['含'] = "han", ['寒'] = "han", ['好'] = "hao", ['耗'] = "hao",
        ['豪'] = "hao", ['和'] = "he", ['河'] = "he", ['赫'] = "he", ['黑'] = "hei", ['恒'] = "heng", ['红'] = "hong", ['候'] = "hou",
        ['后'] = "hou", ['猴'] = "hou", ['护'] = "hu", ['狐'] = "hu", ['虎'] = "hu", ['化'] = "hua", ['滑'] = "hua", ['画'] = "hua",
        ['花'] = "hua", ['唤'] = "huan", ['幻'] = "huan", ['欢'] = "huan", ['环'] = "huan", ['凰'] = "huang", ['皇'] = "huang", ['荒'] = "huang",
        ['黄'] = "huang", ['彗'] = "hui", ['慧'] = "hui", ['辉'] = "hui", ['魂'] = "hun", ['火'] = "huo", ['吉'] = "ji", ['基'] = "ji",
        ['姬'] = "ji", ['急'] = "ji", ['机'] = "ji", ['极'] = "ji", ['棘'] = "ji", ['疾'] = "ji", ['祭'] = "ji", ['羁'] = "ji",
        ['鸡'] = "ji", ['加'] = "jia", ['嘉'] = "jia", ['家'] = "jia", ['甲'] = "jia", ['贾'] = "jia", ['迦'] = "jia", ['剑'] = "jian",
        ['剪'] = "jian", ['箭'] = "jian", ['间'] = "jian", ['匠'] = "jiang", ['皎'] = "jiao", ['绞'] = "jiao", ['角'] = "jiao", ['鲛'] = "jiao",
        ['劫'] = "jie", ['姐'] = "jie", ['婕'] = "jie", ['戒'] = "jie", ['捷'] = "jie", ['杰'] = "jie", ['界'] = "jie", ['解'] = "jie",
        ['劲'] = "jin", ['烬'] = "jin", ['金'] = "jin", ['晶'] = "jing", ['精'] = "jing", ['荆'] = "jing", ['警'] = "jing", ['镜'] = "jing",
        ['九'] = "jiu", ['酒'] = "jiu", ['具'] = "ju", ['巨'] = "ju", ['惧'] = "ju", ['聚'] = "ju", ['菊'] = "ju", ['掘'] = "jue",
        ['爵'] = "jue", ['珏'] = "jue", ['军'] = "jun", ['君'] = "jun", ['卡'] = "ka", ['凯'] = "kai", ['铠'] = "kai", ['砍'] = "kan",
        ['克'] = "ke", ['客'] = "ke", ['科'] = "ke", ['恐'] = "kong", ['空'] = "kong", ['口'] = "kou", ['蔻'] = "kou", ['哭'] = "ku",
        ['库'] = "ku", ['苦'] = "ku", ['狂'] = "kuang", ['奎'] = "kui", ['拉'] = "la", ['菈'] = "la", ['来'] = "lai", ['籁'] = "lai",
        ['莱'] = "lai", ['赖'] = "lai", ['兰'] = "lan", ['蓝'] = "lan", ['朗'] = "lang", ['狼'] = "lang", ['螂'] = "lang", ['郎'] = "lang",
        ['老'] = "lao", ['乐'] = "le", ['勒'] = "le", ['蕾'] = "lei", ['雷'] = "lei", ['丽'] = "li", ['利'] = "li", ['力'] = "li",
        ['李'] = "li", ['狸'] = "li", ['理'] = "li", ['离'] = "li", ['莉'] = "li", ['里'] = "li", ['炼'] = "lian", ['镰'] = "lian",
        ['烈'] = "lie", ['猎'] = "lie", ['裂'] = "lie", ['凛'] = "lin", ['林'] = "lin", ['琳'] = "lin", ['灵'] = "ling", ['翎'] = "ling",
        ['领'] = "ling", ['流'] = "liu", ['琉'] = "liu", ['隆'] = "long", ['龙'] = "long", ['卢'] = "lu", ['璐'] = "lu", ['路'] = "lu",
        ['陆'] = "lu", ['露'] = "lu", ['鲁'] = "lu", ['鹿'] = "lu", ['掠'] = "lue", ['伦'] = "lun", ['轮'] = "lun", ['洛'] = "luo",
        ['罗'] = "luo", ['萝'] = "luo", ['落'] = "luo", ['绿'] = "lv", ['妈'] = "ma", ['玛'] = "ma", ['蚂'] = "ma", ['蟆'] = "ma",
        ['马'] = "ma", ['麦'] = "mai", ['满'] = "man", ['蛮'] = "man", ['盲'] = "mang", ['芒'] = "mang", ['茫'] = "mang", ['毛'] = "mao",
        ['猫'] = "mao", ['矛'] = "mao", ['茂'] = "mao", ['妹'] = "mei", ['梅'] = "mei", ['玫'] = "mei", ['美'] = "mei", ['魅'] = "mei",
        ['梦'] = "meng", ['蒙'] = "meng", ['咪'] = "mi", ['弥'] = "mi", ['米'] = "mi", ['蜜'] = "mi", ['迷'] = "mi", ['喵'] = "miao",
        ['灭'] = "mie", ['冥'] = "ming", ['命'] = "ming", ['明'] = "ming", ['墨'] = "mo", ['末'] = "mo", ['漠'] = "mo", ['莫'] = "mo",
        ['蘑'] = "mo", ['魔'] = "mo", ['默'] = "mo", ['墓'] = "mu", ['姆'] = "mu", ['暮'] = "mu", ['木'] = "mu", ['母'] = "mu",
        ['牧'] = "mu", ['娜'] = "na", ['纳'] = "na", ['那'] = "na", ['乃'] = "nai", ['奈'] = "nai", ['奶'] = "nai", ['南'] = "nan",
        ['男'] = "nan", ['内'] = "nei", ['妮'] = "ni", ['尼'] = "ni", ['逆'] = "ni", ['鸟'] = "niao", ['扭'] = "niu", ['牛'] = "niu",
        ['努'] = "nu", ['弩'] = "nu", ['怒'] = "nu", ['诺'] = "nuo", ['女'] = "nv", ['欧'] = "ou", ['派'] = "pai", ['牌'] = "pai",
        ['潘'] = "pan", ['螃'] = "pang", ['咆'] = "pao", ['炮'] = "pao", ['佩'] = "pei", ['披'] = "pi", ['皮'] = "pi", ['平'] = "ping",
        ['破'] = "po", ['普'] = "pu", ['七'] = "qi", ['企'] = "qi", ['凄'] = "qi", ['启'] = "qi", ['器'] = "qi", ['奇'] = "qi",
        ['气'] = "qi", ['汽'] = "qi", ['泣'] = "qi", ['琪'] = "qi", ['骑'] = "qi", ['齐'] = "qi", ['千'] = "qian", ['枪'] = "qiang",
        ['蔷'] = "qiang", ['巧'] = "qiao", ['悄'] = "qiao", ['琴'] = "qin", ['清'] = "qing", ['青'] = "qing", ['球'] = "qiu", ['酋'] = "qiu",
        ['区'] = "qu", ['屈'] = "qu", ['曲'] = "qu", ['驱'] = "qu", ['全'] = "quan", ['拳'] = "quan", ['犬'] = "quan", ['雀'] = "que",
        ['群'] = "qun", ['燃'] = "ran", ['热'] = "re", ['人'] = "ren", ['刃'] = "ren", ['忍'] = "ren", ['日'] = "ri", ['熔'] = "rong",
        ['荣'] = "rong", ['镕'] = "rong", ['瑞'] = "rui", ['芮'] = "rui", ['蕊'] = "rui", ['锐'] = "rui", ['撒'] = "sa", ['萨'] = "sa",
        ['塞'] = "sai", ['赛'] = "sai", ['三'] = "san", ['桑'] = "sang", ['瑟'] = "se", ['色'] = "se", ['森'] = "sen", ['僧'] = "seng",
        ['杀'] = "sha", ['沙'] = "sha", ['莎'] = "sha", ['山'] = "shan", ['闪'] = "shan", ['上'] = "shang", ['伤'] = "shang", ['尚'] = "shang",
        ['殇'] = "shang", ['赏'] = "shang", ['哨'] = "shao", ['少'] = "shao", ['射'] = "she", ['蛇'] = "she", ['慎'] = "shen", ['深'] = "shen",
        ['神'] = "shen", ['圣'] = "sheng", ['生'] = "sheng", ['世'] = "shi", ['使'] = "shi", ['噬'] = "shi", ['士'] = "shi", ['失'] = "shi",
        ['师'] = "shi", ['施'] = "shi", ['时'] = "shi", ['狮'] = "shi", ['石'] = "shi", ['誓'] = "shi", ['食'] = "shi", ['兽'] = "shou",
        ['守'] = "shou", ['手'] = "shou", ['收'] = "shou", ['首'] = "shou", ['叔'] = "shu", ['曙'] = "shu", ['术'] = "shu", ['树'] = "shu",
        ['鼠'] = "shu", ['双'] = "shuang", ['霜'] = "shuang", ['水'] = "shui", ['瞬'] = "shun", ['丝'] = "si", ['司'] = "si", ['四'] = "si",
        ['斯'] = "si", ['死'] = "si", ['送'] = "song", ['颂'] = "song", ['素'] = "su", ['肃'] = "su", ['速'] = "su", ['娑'] = "suo",
        ['索'] = "suo", ['锁'] = "suo", ['塔'] = "ta", ['台'] = "tai", ['泰'] = "tai", ['坦'] = "tan", ['探'] = "tan", ['螳'] = "tang",
        ['淘'] = "tao", ['特'] = "te", ['腾'] = "teng", ['提'] = "ti", ['天'] = "tian", ['条'] = "tiao", ['跳'] = "tiao", ['铁'] = "tie",
        ['霆'] = "ting", ['桶'] = "tong", ['痛'] = "tong", ['童'] = "tong", ['统'] = "tong", ['通'] = "tong", ['头'] = "tou", ['投'] = "tou",
        ['兔'] = "tu", ['图'] = "tu", ['屠'] = "tu", ['徒'] = "tu", ['团'] = "tuan", ['托'] = "tuo", ['脱'] = "tuo", ['娃'] = "wa",
        ['挖'] = "wa", ['瓦'] = "wa", ['外'] = "wai", ['万'] = "wan", ['腕'] = "wan", ['亡'] = "wang", ['王'] = "wang", ['威'] = "wei",
        ['尾'] = "wei", ['未'] = "wei", ['畏'] = "wei", ['维'] = "wei", ['蔚'] = "wei", ['薇'] = "wei", ['韦'] = "wei", ['文'] = "wen",
        ['温'] = "wen", ['瘟'] = "wen", ['雯'] = "wen", ['翁'] = "weng", ['我'] = "wo", ['沃'] = "wo", ['乌'] = "wu", ['巫'] = "wu",
        ['悟'] = "wu", ['无'] = "wu", ['武'] = "wu", ['舞'] = "wu", ['吸'] = "xi", ['希'] = "xi", ['戏'] = "xi", ['汐'] = "xi",
        ['蜥'] = "xi", ['西'] = "xi", ['锡'] = "xi", ['下'] = "xia", ['侠'] = "xia", ['峡'] = "xia", ['瞎'] = "xia", ['虾'] = "xia",
        ['霞'] = "xia", ['仙'] = "xian", ['先'] = "xian", ['弦'] = "xian", ['限'] = "xian", ['险'] = "xian", ['像'] = "xiang", ['橡'] = "xiang",
        ['祥'] = "xiang", ['翔'] = "xiang", ['香'] = "xiang", ['哮'] = "xiao", ['小'] = "xiao", ['晓'] = "xiao", ['笑'] = "xiao", ['械'] = "xie",
        ['蝎'] = "xie", ['蟹'] = "xie", ['邪'] = "xie", ['鞋'] = "xie", ['信'] = "xin", ['心'] = "xin", ['辛'] = "xin", ['兴'] = "xing",
        ['刑'] = "xing", ['星'] = "xing", ['猩'] = "xing", ['行'] = "xing", ['熊'] = "xiong", ['雄'] = "xiong", ['休'] = "xiu", ['修'] = "xiu",
        ['羞'] = "xiu", ['虚'] = "xu", ['旋'] = "xuan", ['玄'] = "xuan", ['血'] = "xue", ['雪'] = "xue", ['循'] = "xun", ['迅'] = "xun",
        ['丫'] = "ya", ['亚'] = "ya", ['垭'] = "ya", ['娅'] = "ya", ['牙'] = "ya", ['鸦'] = "ya", ['岩'] = "yan", ['炎'] = "yan",
        ['焰'] = "yan", ['眼'] = "yan", ['魇'] = "yan", ['洋'] = "yang", ['羊'] = "yang", ['妖'] = "yao", ['耀'] = "yao", ['腰'] = "yao",
        ['药'] = "yao", ['夜'] = "ye", ['耶'] = "ye", ['野'] = "ye", ['一'] = "yi", ['义'] = "yi", ['伊'] = "yi", ['依'] = "yi",
        ['医'] = "yi", ['异'] = "yi", ['意'] = "yi", ['易'] = "yi", ['毅'] = "yi", ['疫'] = "yi", ['移'] = "yi", ['翼'] = "yi",
        ['艺'] = "yi", ['蜴'] = "yi", ['裔'] = "yi", ['因'] = "yin", ['引'] = "yin", ['银'] = "yin", ['隐'] = "yin", ['影'] = "ying",
        ['英'] = "ying", ['勇'] = "yong", ['拥'] = "yong", ['永'] = "yong", ['幽'] = "you", ['悠'] = "you", ['游'] = "you", ['于'] = "yu",
        ['狱'] = "yu", ['羽'] = "yu", ['语'] = "yu", ['雨'] = "yu", ['鱼'] = "yu", ['元'] = "yuan", ['原'] = "yuan", ['渊'] = "yuan",
        ['源'] = "yuan", ['远'] = "yuan", ['悦'] = "yue", ['月'] = "yue", ['约'] = "yue", ['云'] = "yun", ['运'] = "yun", ['灾'] = "zai",
        ['造'] = "zao", ['泽'] = "ze", ['扎'] = "zha", ['炸'] = "zha", ['蚱'] = "zha", ['战'] = "zhan", ['长'] = "zhang", ['赵'] = "zhao",
        ['者'] = "zhe", ['针'] = "zhen", ['争'] = "zheng", ['正'] = "zheng", ['蒸'] = "zheng", ['之'] = "zhi", ['制'] = "zhi", ['只'] = "zhi",
        ['执'] = "zhi", ['智'] = "zhi", ['知'] = "zhi", ['置'] = "zhi", ['蜘'] = "zhi", ['中'] = "zhong", ['众'] = "zhong", ['种'] = "zhong",
        ['终'] = "zhong", ['洲'] = "zhou", ['主'] = "zhu", ['助'] = "zhu", ['烛'] = "zhu", ['猪'] = "zhu", ['蛛'] = "zhu", ['逐'] = "zhu",
        ['铸'] = "zhu", ['庄'] = "zhuang", ['坠'] = "zhui", ['追'] = "zhui", ['准'] = "zhun", ['卓'] = "zhuo", ['兹'] = "zi", ['子'] = "zi",
        ['紫'] = "zi", ['自'] = "zi", ['总'] = "zong", ['走'] = "zou", ['族'] = "zu", ['祖'] = "zu", ['钻'] = "zuan", ['嘴'] = "zui",
        ['佐'] = "zuo", ['作'] = "zuo"
    };

    private static readonly Lock DynamicGate = new();
    private static Dictionary<string, SearchEntry> SearchIndex = BuildInitialIndex();

    public static int Count => ByAlias.Count;

    private static Dictionary<string, SearchEntry> BuildInitialIndex()
    {
        var index = new Dictionary<string, SearchEntry>(ByAlias.Count, StringComparer.Ordinal);
        foreach (var (key, list) in ByAlias)
        {
            index[key] = new SearchEntry(list, BuildSearchBlob(key, list));
        }
        return index;
    }

    private static string BuildSearchBlob(string normalizedAlias, string[] nicknames)
    {
        var sb = new StringBuilder(128);
        sb.Append(normalizedAlias).Append('\n');
        var pinyinBuf = new StringBuilder(64);
        var initialsBuf = new StringBuilder(16);

        for (int i = 0; i < nicknames.Length; i++)
        {
            string term = nicknames[i];
            if (string.IsNullOrEmpty(term)) continue;

            AppendNormalized(sb, term);
            sb.Append('\n');

            if (TryBuildPinyin(term, pinyinBuf, initialsBuf))
            {
                sb.Append(pinyinBuf).Append('\n');
                sb.Append(initialsBuf).Append('\n');
            }
        }
        return sb.ToString();
    }

    private static void AppendNormalized(StringBuilder sb, string value)
    {
        foreach (char c in value)
        {
            if (IsIgnoredSeparator(c)) continue;
            sb.Append(char.ToLowerInvariant(c));
        }
    }

    private static bool TryBuildPinyin(string value, StringBuilder full, StringBuilder initials)
    {
        full.Clear();
        initials.Clear();
        bool hasCjk = false;

        foreach (char c in value)
        {
            if (IsIgnoredSeparator(c)) continue;
            if (CharPinyin.TryGetValue(c, out string? py))
            {
                hasCjk = true;
                full.Append(py);
                if (py.Length > 0) initials.Append(py[0]);
            }
            else if (c < 128)
            {
                char lower = char.ToLowerInvariant(c);
                full.Append(lower);
                initials.Append(lower);
            }
            else
            {
                // Unmapped character — preserve lowercased char so partial matches still behave naturally
                char lower = char.ToLowerInvariant(c);
                full.Append(lower);
            }
        }

        return hasCjk;
    }

    private static bool IsIgnoredSeparator(char c) =>
        c is ' ' or '\t' or '\'' or '\u2019' or '-' or '_' or '.';

    /// <summary>
    /// Thread-safely merges remote HeroList aliases/keywords into the lookup index without mutating static <see cref="ByAlias"/>.
    /// Precomputes normalized text, full pinyin, and pinyin initials per merged entry.
    /// </summary>
    public static int MergeDynamicKeywords(IReadOnlyDictionary<int, (string Alias, IReadOnlyList<string> Keywords)> entries)
    {
        if (entries is null || entries.Count == 0) return 0;

        lock (DynamicGate)
        {
            var next = new Dictionary<string, SearchEntry>(SearchIndex, StringComparer.Ordinal);
            int mergedCount = 0;

            foreach (var (_, (alias, keywords)) in entries)
            {
                string key = NormalizeKey(alias);
                if (key.Length == 0 || keywords is null || keywords.Count == 0) continue;

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var combined = new List<string>();

                void AddIfNew(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw)) return;
                    string trimmed = raw.Trim();
                    string norm = NormalizeKey(trimmed);
                    if (norm.Length == 0 || !seen.Add(norm)) return;
                    combined.Add(trimmed);
                }

                if (ByAlias.TryGetValue(key, out string[]? staticList))
                {
                    foreach (string s in staticList) AddIfNew(s);
                }
                if (next.TryGetValue(key, out SearchEntry? existingEntry))
                {
                    foreach (string s in existingEntry.Nicknames) AddIfNew(s);
                }
                foreach (string kw in keywords) AddIfNew(kw);

                if (combined.Count > 0)
                {
                    string[] arr = [.. combined];
                    next[key] = new SearchEntry(arr, BuildSearchBlob(key, arr));
                    mergedCount++;
                }
            }

            if (mergedCount > 0)
                Volatile.Write(ref SearchIndex, next);
            return mergedCount;
        }
    }

    public static string NormalizeKey(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        Span<char> buf = value.Length <= 128 ? stackalloc char[value.Length] : new char[value.Length];
        int pos = NormalizeToSpan(value, buf);
        return new string(buf[..pos]);
    }

    private static int NormalizeToSpan(ReadOnlySpan<char> value, Span<char> destination)
    {
        int pos = 0;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (IsIgnoredSeparator(c)) continue;
            destination[pos++] = char.ToLowerInvariant(c);
        }
        return pos;
    }

    public static IReadOnlyList<string> GetNicknames(string? alias)
    {
        if (string.IsNullOrEmpty(alias)) return [];
        Span<char> keyBuf = alias.Length <= 128 ? stackalloc char[alias.Length] : new char[alias.Length];
        int keyLen = NormalizeToSpan(alias, keyBuf);
        if (keyLen == 0) return [];

        var index = Volatile.Read(ref SearchIndex);
        return index.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(keyBuf[..keyLen], out SearchEntry? entry)
            ? entry.Nicknames
            : [];
    }

    /// <summary>
    /// Zero-allocation champion matcher supporting Chinese names/aliases, English aliases,
    /// full pinyin (e.g. <c>shitouren</c>), and pinyin initials (e.g. <c>str</c>).
    /// </summary>
    public static bool Matches(string name, string alias, string? query)
    {
        if (string.IsNullOrEmpty(query)) return true;

        Span<char> needleBuf = query.Length <= 128 ? stackalloc char[query.Length] : new char[query.Length];
        int needleLen = NormalizeToSpan(query, needleBuf);
        if (needleLen == 0) return true;
        ReadOnlySpan<char> needle = needleBuf[..needleLen];

        if (!string.IsNullOrEmpty(alias))
        {
            Span<char> keyBuf = alias.Length <= 128 ? stackalloc char[alias.Length] : new char[alias.Length];
            int keyLen = NormalizeToSpan(alias, keyBuf);
            if (keyLen > 0)
            {
                ReadOnlySpan<char> key = keyBuf[..keyLen];
                var index = Volatile.Read(ref SearchIndex);
                if (index.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(key, out SearchEntry? entry))
                {
                    if (entry.SearchBlob.AsSpan().Contains(needle, StringComparison.Ordinal))
                        return true;
                }
                else if (key.Contains(needle, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return !string.IsNullOrEmpty(name) && NameMatchesZeroAlloc(name, needle);
    }

    private static bool NameMatchesZeroAlloc(ReadOnlySpan<char> name, ReadOnlySpan<char> needle)
    {
        Span<char> normBuf = name.Length <= 64 ? stackalloc char[name.Length] : new char[name.Length];
        int normLen = NormalizeToSpan(name, normBuf);
        if (normLen > 0 && normBuf[..normLen].Contains(needle, StringComparison.Ordinal))
            return true;

        // Check full pinyin and initials on stack without heap allocation for dynamic/unindexed champion names
        Span<char> fullBuf = stackalloc char[256];
        Span<char> initBuf = stackalloc char[64];
        int fullLen = 0;
        int initLen = 0;
        bool hasCjk = false;

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (IsIgnoredSeparator(c)) continue;
            if (CharPinyin.TryGetValue(c, out string? py))
            {
                hasCjk = true;
                if (fullLen + py.Length > fullBuf.Length) return false;
                py.AsSpan().CopyTo(fullBuf[fullLen..]);
                fullLen += py.Length;
                if (py.Length > 0 && initLen < initBuf.Length)
                    initBuf[initLen++] = py[0];
            }
            else if (c < 128)
            {
                char lower = char.ToLowerInvariant(c);
                if (fullLen >= fullBuf.Length) return false;
                fullBuf[fullLen++] = lower;
                if (initLen < initBuf.Length)
                    initBuf[initLen++] = lower;
            }
            else
            {
                if (fullLen >= fullBuf.Length) return false;
                fullBuf[fullLen++] = char.ToLowerInvariant(c);
            }
        }

        return hasCjk
            && (fullBuf[..fullLen].Contains(needle, StringComparison.Ordinal)
                || initBuf[..initLen].Contains(needle, StringComparison.Ordinal));
    }
}
