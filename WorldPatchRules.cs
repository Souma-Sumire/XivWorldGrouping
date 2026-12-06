using System.Collections.Generic;

namespace XivWorldGrouping
{
    internal sealed class WorldPatchRule
    {
        public uint RowId { get; }
        public string InternalName { get; }
        public string DisplayName { get; }

        // 严格校验用的最新解包原值快照
        public byte ExpectedDataCenter { get; }
        public byte ExpectedLogicalDataCenter { get; }
        public byte ExpectedUserType { get; }
        public byte ExpectedUnknown11 { get; }
        public byte ExpectedRegion { get; }
        public byte ExpectedPackedBool13 { get; }

        // 替换后的目标值
        public byte TargetDataCenter { get; }
        public byte TargetLogicalDataCenter { get; }

        public WorldPatchRule(
            uint rowId,
            string internalName,
            string displayName,
            byte expectedUnknown11,
            byte targetDataCenter,
            byte targetLogicalDataCenter,
            byte expectedDataCenter = 101,
            byte expectedLogicalDataCenter = 101,
            byte expectedUserType = 101,
            byte expectedRegion = 2,
            byte expectedPackedBool13 = 0)
        {
            RowId = rowId;
            InternalName = internalName;
            DisplayName = displayName;
            ExpectedDataCenter = expectedDataCenter;
            ExpectedLogicalDataCenter = expectedLogicalDataCenter;
            ExpectedUserType = expectedUserType;
            ExpectedUnknown11 = expectedUnknown11;
            ExpectedRegion = expectedRegion;
            ExpectedPackedBool13 = expectedPackedBool13;
            TargetDataCenter = targetDataCenter;
            TargetLogicalDataCenter = targetLogicalDataCenter;
        }
    }

    internal static class WorldPatchRules
    {
        // 来源：ffxiv-datamining-hexcode-mixed/chs/World.csv（a7e6e1a3292d2b80de542d6ab9a8ef3efd7d8e29）
        public static readonly IReadOnlyList<WorldPatchRule> DefaultRules = new List<WorldPatchRule>
        {
            new(168,  "Namazu",          "鲶鱼精",     6, 102, 102),
            new(190,  "Mameshiba",       "豆豆柴",     6, 102, 102),
            new(1043, "ZiShuiZhanQiao",  "紫水栈桥",   2, 103, 103),
            new(1045, "MoDuNa",          "摩杜纳",     2, 103, 103),
            new(1076, "BaiJinHuanXiang", "白金幻象",   2, 102, 102),
            new(1106, "JingYuZhuangYuan","静语庄园",   2, 103, 103),
            new(1113, "LvRenZhanQiao",   "旅人栈桥",   2, 102, 102),
            new(1121, "FuXiaoZhiJian",   "拂晓之间",   2, 102, 102),
            new(1166, "Longchaoshendian","龙巢神殿",   2, 102, 102),
            new(1169, "YanXia",          "延夏",       2, 103, 103),
            new(1170, "ChaoFengTing",    "潮风亭",     2, 102, 102),
            new(1171, "ShenQuanHen",     "神拳痕",     2, 102, 102),
            new(1172, "BaiYinXiang",     "白银乡",     2, 102, 102),
            new(1176, "MengYuBaoJing",   "梦羽宝境",   2, 102, 102),
            new(1177, "HaiMaoChaWu",     "海猫茶屋",   2, 103, 103),
            new(1178, "RouFengHaiWan",   "柔风海湾",   2, 103, 103),
            new(1179, "HuPoYuan",        "琥珀原",     2, 103, 103),
            new(1180, "TaiYangHaiAn2",   "太阳海岸",   2, 104, 104),
            new(1183, "YinLeiHu2",       "银泪湖",     2, 104, 104),
            new(1186, "YiXiuJiaDe2",     "伊修加德",   2, 104, 104),
            new(1192, "ShuiJingTa2",     "水晶塔",     2, 104, 104),
            new(1200, "YaMaWuLuoTi",     "亚马乌罗提", 2, 104, 104),
            new(1201, "HongChaChuan2",   "红茶川",     2, 104, 104),
        };
    }
}
