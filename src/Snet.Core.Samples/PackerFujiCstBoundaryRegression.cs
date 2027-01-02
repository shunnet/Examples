using Snet.Core.packer;
using Snet.Driver.Profinet.Fuji;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>通过实际 CST 命令和离线服务端核对按一、二、四字节编号的区域在缓冲区末尾的读取范围。</summary>
internal static class PackerFujiCstBoundaryRegression
{
    /// <summary>写入不同非零字节，核对低区末尾读回、独立高区组包及单点自身跨界时的原对象保留。</summary>
    /// <param name="check">样例入口的断言回调，报告实际区域、地址和读取长度。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new FujiCommandSettingTypeServer();
        VerifyFrameCapacity(server, check);
        foreach (var (prefix, width) in new[]
        {
            ("B", 2), ("M", 2), ("K", 2), ("F", 2), ("A", 2), ("D", 2),
            ("WL", 2), ("W21.", 2), ("BD", 4), ("W9.", 4)
        })
        {
            int end = 65536 / width;
            string low = prefix + (end - 2);
            string high = prefix + end;
            var type = width == 2 ? DataType.Short : DataType.Int;
            var requests = Pack(new(prefix + (end + 1), type), new(high, type), new(prefix + (end - 1), type), new(low, type));
            var batch = requests.Single(b => b.AddressName == low);
            var command = FujiCommandSettingType.BuildReadCommand(batch.AddressName, batch.Length);
            byte[] sample = Enumerable.Range(1, width * 2).Select(i => (byte)i).ToArray();
            check(requests.Count == 2 && requests.All(b => b.AddressDataType == DataType.ByteArray && b.Length == sample.Length)
                && requests.Any(b => b.AddressName == high) && command.IsSuccess && BitConverter.ToUInt16(command.Content, 5) == end - 2
                && BitConverter.ToUInt16(command.Content, 7) == sample.Length,
                $"CST {low} 按 {width} 字节寻址拆批，{high} 保留独立高区组包");
            check(server.Write(low, sample).IsSuccess && server.Read(low, batch.Length) is { IsSuccess: true } read
                && read.Content.SequenceEqual(sample), $"CST {low} 到末尾的非零样本完整读回");
        }

        byte[] tail = { 0x12, 0x34 };
        var crossing = new AddressDetails("S65535", DataType.Short);
        var result = Pack(crossing, new("S65534", DataType.Short));
        var valid = result.Single(b => b.AddressName == "S65534");
        check(result.Any(b => ReferenceEquals(b, crossing)) && valid.Length == 2 && server.Write("S65534", tail).IsSuccess
            && server.Read(valid.AddressName, valid.Length).Content.SequenceEqual(tail),
            "CST S 区按单字节寻址，S65535 双字节点保留单读并隔离 S65534");
    }

    /// <summary>
    /// 按五字节报文头的单字节长度上限构造读写反例。最大合法请求应能访问非零尾字节，
    /// 多一个字节的请求和跨越实际缓冲区的写入均须失败，不得写入部分数据。
    /// </summary>
    /// <param name="server">当前测试独享的离线模拟器，不打开外部连接。</param>
    /// <param name="check">向正式样例汇报每项校验结果及现场信息。</param>
    private static void VerifyFrameCapacity(FujiCommandSettingTypeServer server, Action<bool, string> check)
    {
        var bytes = Enumerable.Range(1, 251).Select(i => (byte)i).ToArray();
        var write = FujiCommandSettingType.BuildWriteCommand("S0", bytes);
        check(write.IsSuccess && write.Content[4] == 255 && write.Content.Length == 260
            && server.Write("S0", bytes).IsSuccess && server.Read("S1", 250) is { IsSuccess: true } result
            && result.Content.SequenceEqual(bytes.Skip(1)), "富士 CST 最大读响应与最大写帧均能完整传输");
        check(!FujiCommandSettingType.BuildWriteCommand("S0", new byte[252]).IsSuccess
            && !FujiCommandSettingType.BuildReadCommand("S0", 251).IsSuccess, "富士 CST 长度超过单字节上限必须拒绝");
        check(server.Write("S65535", new byte[] { 0x5A }).IsSuccess
            && !server.Write("S65535", new byte[] { 0x12, 0x34 }).IsSuccess
            && !server.Read("S65535", 2).IsSuccess && server.Read("S65535", 1).Content is [0x5A],
            "富士 CST 模拟器禁止部分写入和跨尾读回全零");
    }

    /// <summary>通过正式 CST 模式生成默认长度的批次，保留无法合并的原始地址对象。</summary>
    /// <param name="points">逆序传入的末端及高区点位，测试以实际排序后的起点计算允许跨度。</param>
    /// <returns>包含所有实际请求的点表，供逐项核对地址、长度和原始点引用。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Fuji_CST)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
