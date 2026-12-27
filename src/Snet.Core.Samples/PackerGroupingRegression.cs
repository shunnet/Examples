using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>比较有序、逆序、重复和并发输入产生的批次及全部模型字段，核对禁用点与实际请求键的关系。</summary>
internal static class PackerGroupingRegression
{
    /// <summary>固定协议、代表地址和原始数据类型。样例中的 100 替换为连续编号，确保每个启用模式都有完整的点表。</summary>
    private static readonly (ProtocolFamily Family, string Pattern, DataType Type)[] Cases =
    [
        (ProtocolFamily.Siemens, "M100", DataType.Short),
        (ProtocolFamily.Modbus, "100.1", DataType.Bool),
        (ProtocolFamily.Mitsubishi, "M100", DataType.Bool),
        (ProtocolFamily.Omron, "CIO100.3", DataType.Bool),
        (ProtocolFamily.Fuji, "M1.100.3", DataType.Bool),
        (ProtocolFamily.Fuji_SPB, "M100", DataType.Bool),
        (ProtocolFamily.Fuji_CST, "W9.100", DataType.Short),
        (ProtocolFamily.Keyence, "MR100", DataType.Bool),
        (ProtocolFamily.Yokogawa, "M100", DataType.Bool),
        (ProtocolFamily.Panasonic, "DT100", DataType.Short),
        (ProtocolFamily.Yaskawa, "100", DataType.Short),
        (ProtocolFamily.GE, "M100", DataType.Bool),
        (ProtocolFamily.Fatek, "M100", DataType.Bool),
        (ProtocolFamily.Fanuc, "D100", DataType.Short),
        (ProtocolFamily.LSis_Cnet, "MW100", DataType.Short),
        (ProtocolFamily.LSis_Cpu, "M100", DataType.Bool),
        (ProtocolFamily.LSis_FastEnet, "MB100", DataType.Short),
        (ProtocolFamily.Cimon, "D100", DataType.Short),
        (ProtocolFamily.XinJE, "D100", DataType.Short),
        (ProtocolFamily.Vigor, "D100", DataType.Short),
        (ProtocolFamily.Toyota, "D100", DataType.Short),
        (ProtocolFamily.AllenBradley, "N7:100", DataType.Short),
        (ProtocolFamily.MitsubishiFx, "M100", DataType.Bool),
        (ProtocolFamily.Beckhoff, "M100.3", DataType.Bool)
    ];

    /// <summary>覆盖注册矩阵，含只提供地址诊断的 LSis_Cpu，逐项检查批首、类型、偏移及输入对象是否保持稳定。</summary>
    /// <param name="check">样例入口的断言回调，所有异步调用完成后才在主线程上计数。</param>
    public static void Run(Action<bool, string> check)
    {
        check(Cases.Length == PackerFactory.Count && Cases.Select(c => c.Family).ToHashSet()
            .SetEquals(PackerFactory.GetRegisteredFamilies()), "有序与乱序对照点表覆盖全部注册模式");
        foreach (var (family, pattern, type) in Cases)
        {
            var points = Enumerable.Range(100, 64).Select(i => new AddressDetails(
                pattern.Replace("100", i.ToString(System.Globalization.CultureInfo.InvariantCulture)), type)).ToList();
            var input = new Address(points);
            var handler = new PackerHandler();
            var ordered = handler.AddressAutoPack(input, family, 8, DataFormat.CDAB)!;
            if (family == ProtocolFamily.LSis_Cpu)
            {
                check(ReferenceEquals(input, ordered), "LSis_Cpu 保持整表透传");
                continue;
            }
            var reversed = new Address(points.AsEnumerable().Reverse().ToList());
            var repeated = new Address(points.Concat(points).ToList());
            var expected = Describe(ordered).ToArray();
            check(ordered.AddressArray.All(b => b.AddressExtendParam is List<BytesModel>)
                && ordered.AddressArray.Sum(b => ((List<BytesModel>)b.AddressExtendParam!).Count) == points.Count
                && expected.SequenceEqual(Describe(handler.AddressAutoPack(reversed, family, 8, DataFormat.CDAB)!))
                && expected.SequenceEqual(Describe(handler.AddressAutoPack(repeated, family, 8, DataFormat.CDAB)!)),
                $"{family} 有序、逆序、重复点的批次和模型应逐字段相同");

            var tasks = new[] { input, repeated, reversed, input }
                .Select(a => handler.AddressAutoPackAsync(a, family, 8, DataFormat.CDAB));
            var actual = Task.WhenAll(tasks).GetAwaiter().GetResult();
            check(actual.All(a => a != null && expected.SequenceEqual(Describe(a)))
                && points.All(a => a.AddressExtendParam == null && a.AddressDataType == type)
                && reversed.AddressArray.AsEnumerable().Reverse().SequenceEqual(points),
                $"{family} 并发组包结果与同步一致，不回写点位或重排输入");
        }
        VerifyInactiveKeys(check);
        VerifyEqualCoordinates(check);
    }

    /// <summary>将每批的请求字段和每个模型的解包参数按输出顺序展开，忽略生成时随机赋值的流水号与时间。</summary>
    /// <param name="output">生产组包入口返回的地址集合。</param>
    /// <returns>逐项可比较的请求信息和模型信息，透传点保留原数据类型。</returns>
    private static IEnumerable<string> Describe(Address output)
    {
        foreach (var batch in output.AddressArray)
        {
            yield return $"{batch.AddressName}|{batch.Length}|{batch.AddressDataType}";
            if (batch.AddressExtendParam is not List<BytesModel> models) continue;
            foreach (var m in models)
                yield return $"{m.Address}|{m.StartBit}|{m.Length}|{m.BoolIndex}|{m.DataType}|{m.EncodingType}|{m.DataFormat}";
        }
    }

    /// <summary>消费端跳过禁用点，启用的虚拟点仍写结果字典。两者与改名批同名时应分别保留批读和恢复单点。</summary>
    /// <param name="check">核对批次数、透传对象及有效请求唯一性的断言回调。</param>
    private static void VerifyInactiveKeys(Action<bool, string> check)
    {
        foreach (var (family, first, next, key, type) in new[]
        {
            (ProtocolFamily.Mitsubishi, "d100", "D101", "D100", DataType.Short),
            (ProtocolFamily.Beckhoff, "M100.3", "M100.4", "M100", DataType.Bool),
            (ProtocolFamily.LSis_Cnet, "M100.3", "M101.2", "M100", DataType.Bool),
            (ProtocolFamily.Modbus, "100.1", "101.2", "100", DataType.Bool),
            (ProtocolFamily.GE, "M2", "M3", "M1", DataType.Bool)
        })
        {
            var inactive = new AddressDetails(key, DataType.Short) { IsEnable = false, AddressExtendParam = new object() };
            var a = new AddressDetails(first, type);
            var b = new AddressDetails(next, type);
            var packer = PackerFactory.GetPacker(family)!;
            var request = new Address(new List<AddressDetails> { b, inactive, a });
            var output = packer.Pack(request, 0, DataFormat.ABCD)!.AddressArray;
            check(output.Count == 2 && output[0].AddressName == key && output[0].IsEnable
                && output[0].AddressExtendParam is List<BytesModel> models
                && models.Select(m => m.Address).SequenceEqual(new[] { first, next })
                && ReferenceEquals(output[1], inactive) && !inactive.IsEnable,
                $"{family} 禁用的 {key} 不占用实际请求键，也不拆掉两个有效点的批次");
            var active = new AddressDetails(key, DataType.Short) { AddressType = AddressType.VirtualStatic };
            request.AddressArray.Add(active);
            var resolved = packer.Pack(request, 0, DataFormat.ABCD)!.AddressArray;
            check(resolved.Count == 4 && resolved.Contains(inactive) && resolved.Contains(active)
                && resolved.Contains(a) && resolved.Contains(b)
                && resolved.Where(x => x.IsEnable).Select(x => x.AddressName).Distinct().Count() == 3,
                $"{family} 启用的虚拟点 {key} 仍占用结果键，同名禁用点不能掩盖冲突");
        }
    }

    /// <summary>连续前缀之后出现同坐标点时，必须按规格去重并保留大小写别名和不同长度的文本。</summary>
    /// <param name="check">核对所有模型的地址、数据类型、长度与编码。</param>
    private static void VerifyEqualCoordinates(Action<bool, string> check)
    {
        var points = Enumerable.Range(0, 128).Select(i => new AddressDetails($"M{i}", DataType.Byte)).ToList();
        points.AddRange([new("M127", DataType.Byte), new("m127", DataType.Byte), new("M127", DataType.Short),
            new("M127", DataType.String, 4), new("M127", DataType.String, 8), new("M127", DataType.String, 8)]);
        var batches = PackerFactory.GetPacker(ProtocolFamily.Siemens)!.Pack(new Address(points), 0, DataFormat.ABCD)!;
        var models = batches.AddressArray.SelectMany(b => (List<BytesModel>)b.AddressExtendParam!).ToArray();
        check(models.Length == 132 && models.Count(m => m.Address == "m127") == 1
            && models.Count(m => m.Address == "M127" && m.DataType == DataType.Short) == 1
            && models.Any(m => m.Address == "M127" && m.DataType == DataType.String && m.Length == 4)
            && models.Count(m => m.Address == "M127" && m.DataType == DataType.String && m.Length == 8) == 1,
            "连续前缀后同坐标的规格只去除完全重复项");
    }
}
