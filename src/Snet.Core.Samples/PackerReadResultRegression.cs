using System.Reflection;
using Snet.Core.@abstract;
using Snet.Model.data;
using Snet.Model.@enum;
using Results = System.Collections.Concurrent.ConcurrentDictionary<string, Snet.Model.data.AddressValue>;
using Store = System.Action<System.Collections.Concurrent.ConcurrentDictionary<string, Snet.Model.data.AddressValue>, string, Snet.Model.data.AddressValue>;

namespace Snet.Core.Samples;

/// <summary>
/// 检查组包批首与原生点同名时的结果汇总。复用禁用通信的 RepairDaq，
/// 仅向生产汇总和解包方法传入内存样本，不执行反射解析、消息投递或设备读写。
/// </summary>
internal static class PackerReadResultRegression
{
    /// <summary>固定使用同一原始点名，以便独立检查批首、单读与辅助键的冲突。</summary>
    private const string Name = "M100";

    /// <summary>
    /// 在现有样例的闭合基类上按完整签名查找受保护的汇总方法。
    /// 旧库缺少该方法时交给样例断言统计，仍允许其他协议的回归继续执行。
    /// </summary>
    /// <param name="check">样例程序的布尔断言和故障描述接收器。</param>
    internal static void Run(Action<bool, string> check)
    {
        using var daq = new RepairDaq();
        VerifyHooks(daq, check);
        var method = typeof(DaqAbstract<RepairDaq, object>).GetMethod("StoreReadResult",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null,
            [typeof(Results), typeof(string), typeof(AddressValue)], null);
        if (method == null || !method.IsFamily || method.ReturnType != typeof(void))
        {
            check(false, "DaqAbstract 缺少约定的 protected static void StoreReadResult 字典汇总方法");
            return;
        }

        var store = method.CreateDelegate<Store>();
        VerifyNative(store, check);
        VerifyOccupiedKeys(store, check);
        VerifyBatches(daq, store, check);
    }

    /// <summary>
    /// 用可区分的原始值构造已完成读取的点，保留 SN、长度、编码和模型等生产元数据。
    /// 模拟失败时保留旧字节以检查解包不会把它们当成当前成功数据。
    /// </summary>
    /// <param name="point">原始点位或自动组包生成的字节批。</param>
    /// <param name="raw">成功样本或失败时残留的历史样本。</param>
    /// <param name="quality">本轮读取质量。</param>
    /// <returns>供生产汇总方法直接保存的结果对象。</returns>
    private static AddressValue Sample(AddressDetails point, object raw, QualityType quality = QualityType.Normal) =>
        new(quality, raw, raw, quality == QualityType.Normal ? "成功" : "模拟通信失败", point);

    /// <summary>
    /// 模拟各 Operate 的顺序读取。用真实点名提交每条结果，避免测试提前生成辅助键而绕过冲突逻辑。
    /// </summary>
    /// <param name="store">从生产基类绑定的静态汇总方法。</param>
    /// <param name="values">按本次采集顺序排列的点位结果。</param>
    /// <returns>后续主键查询和解包共同使用的原始结果集合。</returns>
    private static Results Collect(Store store, params AddressValue[] values)
    {
        var results = new Results();
        foreach (var value in values) store(results, value.AddressName, value);
        return results;
    }

    /// <summary>
    /// 核实主键仍指向最后一次读取，同时所有期望结果各保留一次。
    /// 用引用判断避免 SN 相同或模型内容相近时对象相等比较掩盖错误。
    /// </summary>
    /// <param name="results">尚未解包的读取结果集合。</param>
    /// <param name="expected">按读取顺序排列、去除应覆盖的普通重复项后的同名结果。</param>
    /// <returns>主键、数量、原始点名和各结果引用均正确时返回真。</returns>
    private static bool Preserved(Results results, params AddressValue[] expected) =>
        results.Count == expected.Length && results.TryGetValue(Name, out var last)
        && ReferenceEquals(last, expected[^1])
        && expected.All(item => item.AddressName == Name && results.Values.Any(v => ReferenceEquals(v, item)));

    /// <summary>
    /// 区分同名的类型、文本长度、字符编码和点位钩子，校验普通同规格重复读仍只保留最后值。
    /// 穿插其他类型时也要能从主键取得最新读数，且中间类型不能被后续更新吞掉。
    /// </summary>
    /// <param name="store">生产字典汇总方法。</param>
    /// <param name="check">样例断言回调。</param>
    private static void VerifyNative(Store store, Action<bool, string> check)
    {
        var first = Sample(new(Name, DataType.Short), (short)1);
        var next = Sample(new(Name, DataType.Short), (short)2);
        var wide = Sample(new(Name, DataType.Int), 0x12345678);
        check(Preserved(Collect(store, first, next), next), "普通同名同规格保留最后值，不按随机 SN 制造副本");
        check(Preserved(Collect(store, first, wide), first, wide), "同名 Short 和 Int 独立返回，原名查到最后的 Int");
        var mixed = Collect(store, first, wide, next);
        check(mixed.TryGetValue(Name, out var current) && ReferenceEquals(current, next)
            && mixed.Values.Any(v => ReferenceEquals(v, wide)), "穿插同名异型后主键仍更新，保留中间的 Int");

        var text = Sample(new(Name, DataType.String, 2, EncodingType.UTF8), "AB");
        var longer = Sample(new(Name, DataType.String, 4, EncodingType.UTF8), "ABCD");
        var encoded = Sample(new(Name, DataType.String, 4, EncodingType.Unicode), "甲乙");
        check(Preserved(Collect(store, text, longer, encoded), text, longer, encoded),
            "同名文本的不同长度及编码分别保留，多个同类型结果不互相覆盖");

        var parsed = Sample(new(Name, DataType.Short) { AddressParseParam = new AddressParse() }, (short)9);
        var routed = Sample(new(Name, DataType.Short) { AddressMqParam = new AddressMq { Topic = "local" } }, (short)8);
        check(Preserved(Collect(store, first, parsed, routed), first, parsed, routed),
            "同名同类型但有独立解析或投递配置时保留原始点位结果");
    }

    /// <summary>
    /// 辅助键属于字典内部约定，真实地址也可能恰好含相同分隔符。
    /// 分别先写真实地址和后写真实地址，要求真实主键归还给该地址且已有数据都可枚举。
    /// </summary>
    /// <param name="store">生产字典汇总方法。</param>
    /// <param name="check">样例断言回调。</param>
    private static void VerifyOccupiedKeys(Store store, Action<bool, string> check)
    {
        string occupied = Name + "\u0001" + DataType.Short;
        var owner = Sample(new(occupied, DataType.Short), (short)33);
        var original = Sample(new(Name, DataType.Short), (short)44);
        var last = Sample(new(Name, DataType.Int), 55);
        foreach (bool ownerFirst in new[] { true, false })
        {
            var results = ownerFirst ? Collect(store, owner, original, last) : Collect(store, original, last, owner);
            check(results.Count == 3 && results.TryGetValue(occupied, out var real) && ReferenceEquals(real, owner)
                && results.TryGetValue(Name, out var current) && ReferenceEquals(current, last)
                && results.Values.Any(v => ReferenceEquals(v, original)) && original.AddressName == Name && owner.AddressName == occupied,
                $"辅助键与真实地址重合时两者均保留，真实地址先到={ownerFirst}");
        }
    }

    /// <summary>
    /// 复现两字节批首和四字节单点的同名冲突，再覆盖原生字节数组、同长度不同模型、
    /// 失败批与成功单读混合的情况。两种解包入口都要完整保留点位及其质量。
    /// </summary>
    /// <param name="daq">复用生产组包、解包方法且阻止网络通信的样例对象。</param>
    /// <param name="store">生产字典汇总方法。</param>
    /// <param name="check">样例断言回调。</param>
    private static void VerifyBatches(RepairDaq daq, Store store, Action<bool, string> check)
    {
        var narrow = new AddressDetails(Name, DataType.Short);
        var wide = new AddressDetails(Name, DataType.Int);
        var plan = daq.Packer(new Address(new List<AddressDetails> { narrow, wide }), "Siemens", 2);
        if (!plan.Status || plan.ResultData is not Address packed || packed.AddressArray.Count != 2
            || packed.AddressArray[0].AddressExtendParam is not List<BytesModel> { Count: 1 }
            || packed.AddressArray[0].AddressName != Name || packed.AddressArray[0].Length != 2
            || !ReferenceEquals(packed.AddressArray[1], wide))
        {
            check(false, "两字节上限应保留 Short 批首和同名 Int 原始单读");
            return;
        }

        var head = packed.AddressArray[0];
        var raw = new byte[] { 0x11, 0x11 };
        var batch = Sample(head, raw);
        var single = Sample(wide, 0x11223344);
        var native = Sample(new(Name, DataType.ByteArray, 2), new byte[] { 0x22, 0x22 });
        var another = Sample(new(Name, DataType.ByteArray, 2)
        {
            AddressExtendParam = new List<BytesModel> { new(Name, "", 0, 2, DataType.Ushort) }
        }, new byte[] { 0x33, 0x33 });
        check(Preserved(Collect(store, batch, native), batch, native)
            && Preserved(Collect(store, native, batch), native, batch), "原生 ByteArray 与同长度模型批正反顺序均保留");
        check(Preserved(Collect(store, batch, another), batch, another), "同名同长度的两个模型批都可解包");

        foreach (var quality in new[] { QualityType.Normal, QualityType.Exception })
        {
            var sample = Sample(head, raw, quality);
            var results = Collect(store, sample, single);
            check(Preserved(results, sample, single), $"同名批和单点均保存，批质量={quality}");
            foreach (var unpacked in new[] { daq.UnPacker(results), daq.UnPackerAsync(results).GetAwaiter().GetResult() })
            {
                bool good = quality == QualityType.Normal;
                check(unpacked.Status == good && unpacked.ResultData is List<Results> groups && groups.Count == 2
                    && groups.All(g => g.Count == 1 && g.ContainsKey(Name))
                    && groups.Any(g => ReferenceEquals(g[Name], single))
                    && groups.Any(g => g[Name] is { AddressDataType: DataType.Short } v && v.AddressName == Name
                        && v.Quality == quality && v.Time == sample.Time
                        && (good ? Equals(v.ResultValue, (short)0x1111) : v.ResultValue is null)),
                    $"同步与异步解包保留同名 Short 和 Int，失败批不能复用旧字节，批质量={quality}");
            }
        }
    }

    /// <summary>
    /// 将两个有独立业务钩子的点和普通可组包点放在同一连续区。
    /// 前两者必须保持原对象供消费层执行各自操作，普通点仍需实际生成批，防止全部回退造成假通过。
    /// </summary>
    /// <param name="daq">离线使用的生产组包入口。</param>
    /// <param name="check">样例断言回调。</param>
    private static void VerifyHooks(RepairDaq daq, Action<bool, string> check)
    {
        var parse = new AddressParse(new object[] { new object(), "local" });
        var mq = new AddressMq { Topic = "local" };
        var first = new AddressDetails(Name, DataType.Short) { AddressParseParam = parse };
        var second = new AddressDetails("M102", DataType.Short) { AddressMqParam = mq };
        var other = new AddressDetails("M104", DataType.Short);
        var plan = daq.Packer(new Address(new List<AddressDetails> { first, second, other }), "Siemens");
        check(plan.Status && plan.ResultData is Address packed && packed.AddressArray.Count == 3
            && packed.AddressArray.Any(p => ReferenceEquals(p, first) && ReferenceEquals(p.AddressParseParam, parse))
            && packed.AddressArray.Any(p => ReferenceEquals(p, second) && ReferenceEquals(p.AddressMqParam, mq))
            && packed.AddressArray.Any(p => p.AddressDataType == DataType.ByteArray && p.AddressName == other.AddressName
                && p.AddressExtendParam is List<BytesModel> { Count: 1 } models && models[0].Address == other.AddressName),
            "解析和消息钩子保留原对象，邻近普通点仍按实际协议组包");
    }
}
