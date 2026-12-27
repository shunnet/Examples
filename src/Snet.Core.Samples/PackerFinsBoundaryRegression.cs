using Snet.Core.packer;
using Snet.Driver.Profinet.Omron;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Reflection;

namespace Snet.Core.Samples;

/// <summary>按 FINS 实际字读报文核对机型基址、末字容量以及 CV 和扩展 EM 库共用字区的切换边界。</summary>
internal static class PackerFinsBoundaryRegression
{
    /// <summary>在隔离的内存服务端写入非零样本，验证字批和位批不会跨越字区码 128 的映射边界，并保留物理末字的有效点。</summary>
    /// <param name="check">样例入口的断言回调，失败时报告具体点名和预期地址。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new OmronFinsServer();
        // 公共 Read 按 CSCJ 解析。直接把各机型生成的核心命令传给原生分派方法，避免测试绕开字区码 128。
        var read = typeof(OmronFinsServer).GetMethod("ReadByCommand", BindingFlags.NonPublic | BindingFlags.Instance)!
            .CreateDelegate<Func<byte[], byte[]>>(server);
        check(server.Write("CIO45055", new byte[] { 0x12, 0x01 }).IsSuccess
            && server.Write("AR0", new byte[] { 0x80, 0x34 }).IsSuccess, "FINS 写入两个不同区域的非零边界字");
        foreach (var (left, right) in new[] { ("C45055", "CIO45056"), ("ar42239", "A42240") })
        {
            VerifySharedPair(OmronPlcType.CV, left, right, DataType.Short, read, check);
            VerifySharedPair(OmronPlcType.CV, left + ".0", right + ".15", DataType.Bool, read, check);
        }

        // 0x30 库在两种机型都生成 0x80 字区码。长短别名和前导零不能绕过同一边界。
        foreach (var plc in new[] { OmronPlcType.CSCJ, OmronPlcType.CV })
            VerifySharedPair(plc, "em030.45055", "E30.45056", DataType.Short, read, check);
        var crossing = new AddressDetails("E030.45055", DataType.Int);
        check(ReferenceEquals(Pack(crossing).Single(), crossing), "FINS EM30 单个双字跨区时保留原点");
        foreach (var (left, right) in new[]
        {
            ("E30.45054", "EM030.45055"), ("E030.45056", "EM30.45057"),
            ("EM0.45055", "E0.45056"), ("EM45055", "E45056")
        })
            check(Pack(new(left, DataType.Short), new(right, DataType.Short)) is [{ Length: 4, AddressDataType: DataType.ByteArray }],
                $"FINS {left}/{right} 在同一物理区内继续合批");

        foreach (var (name, plc) in new[]
        {
            ("D65535", OmronPlcType.CSCJ), ("E0.65535", OmronPlcType.CSCJ), ("IR65279", OmronPlcType.CSCJ),
            ("DR65023", OmronPlcType.CSCJ), ("CNT32767", OmronPlcType.CSCJ), ("AR62719", OmronPlcType.CV)
        })
        {
            var last = Pack(new AddressDetails(name, DataType.Short)).Single();
            byte[] command = OmronFinsNetHelper.BuildReadCommand(plc, last.AddressName, 1, false).Content.Single();
            var wider = new AddressDetails(name, DataType.Int);
            check(last.AddressDataType == DataType.ByteArray && last.Length == 2 && command[3] == 255 && command[4] == 255
                && ReferenceEquals(Pack(wider).Single(), wider), $"FINS {name} 末字仍可组包，跨出 16 位字号的双字保留单读");
        }

        byte[] sample = { 0x55, 0xAA };
        var invalid = new AddressDetails("D65535", DataType.Int);
        var result = Pack(invalid, new("D65534", DataType.Short));
        var safe = result.Single(b => b.AddressName == "D65534");
        check(server.Write("D65534", sample).IsSuccess && result.Any(b => ReferenceEquals(b, invalid))
            && server.Read(safe.AddressName, (ushort)((safe.Length + 1) / 2)).Content.SequenceEqual(sample),
            "FINS D65534 的非零字不受末点双字跨界影响");
    }

    /// <summary>
    /// 校验字区码 128 的两个相邻逻辑字。位点也按消费层的字读命令取数，
    /// 不将内置服务端使用不同偏移单位的 CV 位读分支当作对照。
    /// </summary>
    /// <param name="plc">生成原生读取命令的机型。EM30 在 CSCJ 和 CV 下均需覆盖。</param>
    /// <param name="left">对应 CIO 最后一个映射字的逻辑点名，位测试指定第 0 位。</param>
    /// <param name="right">对应 AR 首字的逻辑点名，位测试指定第 15 位。</param>
    /// <param name="type">Short 验证原始字节，Bool 还要确认大端字内字节和位偏移。</param>
    /// <param name="read">绑定到本轮内存服务端的原生 FINS 命令分派函数。</param>
    /// <param name="check">记录实际批数、命令字段及非零响应的断言回调。</param>
    private static void VerifySharedPair(OmronPlcType plc, string left, string right, DataType type, Func<byte[], byte[]> read, Action<bool, string> check)
    {
        var batches = Pack(new(right, type), new(left, type));
        check(batches.Count == 2, $"FINS {plc} {left}/{right} 不能共用跨区字读命令");
        foreach (var batch in batches)
        {
            bool first = batch.AddressName == left.ToUpperInvariant();
            ushort words = (ushort)((batch.Length + 1) / 2);
            byte[] command = OmronFinsNetHelper.BuildReadCommand(plc, batch.AddressName, words, false).Content.Single();
            byte[] data = read(command);
            byte[] expected = first ? new byte[] { 0x12, 0x01 } : new byte[] { 0x80, 0x34 };
            check(command[2] == 128 && command[3] * 256 + command[4] == (first ? 45055 : 45056)
                && words == 1 && data.SequenceEqual(expected) && batch.AddressExtendParam is List<BytesModel> { Count: 1 } models
                && models[0].Address == (first ? left : right) && (type != DataType.Bool
                    || models[0].StartBit == (first ? 1 : 0) && models[0].BoolIndex == (first ? 0 : 7)),
                $"FINS {plc} {batch.AddressName} 按真实字区码读到所属缓冲区的数据");
        }
    }

    /// <summary>通过正式工厂组包，保留原始点和降级点的引用，便于核对越界输入。</summary>
    /// <param name="points">按测试要求排列的字地址或位地址。</param>
    /// <returns>默认批长下的全部 FINS 请求，包含交由原生读取的独立点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Omron)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
