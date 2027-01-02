using Snet.Core.packer;
using Snet.Driver.Profinet.LSIS;
using Snet.Driver.Profinet.LSIS.Helper;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>通过 LSisServer 的原始字节缓冲验证各设备区末端，从有效区发起的读请求不能跨入独立高区。</summary>
internal static class PackerLsisEndRegression
{
    /// <summary>两种连续读模式分别检查低区合并、跨区拆批、单点超界和高区合并。Cpu 仍只提供地址诊断。</summary>
    /// <param name="check">记录断言是否通过和对应模式、区域。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new LSisServer();
        foreach (var mode in new[] { ProtocolFamily.LSis_Cnet, ProtocolFamily.LSis_FastEnet })
        {
            var packer = PackerFactory.GetPacker(mode)!;
            // FastEnet 的 U/I/Q 采用独立寻址，不能借用 Cnet 的位宽规则。
            foreach (char area in mode == ProtocolFamily.LSis_Cnet ? "PMIQUDTLKFCSNZR" : "PMDTLKFCSNZR")
            {
                int end = area is 'D' or 'T' ? 131072 : 65536;
                string prefix = area + "B";
                var low = new AddressDetails(prefix + (end - 2), DataType.Short);
                var high = new AddressDetails(prefix + end, DataType.Short);
                var written = server.Write(prefix + (end - 4), new byte[] { 1, 2, 3, 4 });
                var batches = Pack(packer, new(prefix + (end - 4), DataType.Short), low, high, new(prefix + (end + 2), DataType.Short));
                check(written.IsSuccess && batches.Count == 2 && batches[0].Length == 4
                    && batches[1].AddressName == high.AddressName && batches[1].Length == 4
                    && server.Read(batches[0].AddressName, batches[0].Length).Content.SequenceEqual(new byte[] { 1, 2, 3, 4 }),
                    $"{mode} {area} 低区末尾的非零数据不受高区影响，高区自身仍合批");
                if (mode == ProtocolFamily.LSis_Cnet)
                {
                    // 同一个模拟区不能截断写后报成功，越界前后的末尾两个字节必须完全相同。
                    check(!server.Read(prefix + (end - 1), 2).IsSuccess && !server.Read(prefix + end, 1).IsSuccess
                        && !server.Write(prefix + (end - 1), new byte[] { 0xAA, 0x55 }).IsSuccess
                        && server.Read(prefix + (end - 2), 2).Content is [3, 4],
                        $"LS {area} 模拟区越界读写失败，低区末端不可被部分覆盖");
                    if (area is not ('D' or 'T'))
                    {
                        string bit = $"{area}X32767F";
                        try
                        {
                            check(server.ReadBool(bit, 1).Content is [false] && !server.ReadBool(bit, 2).IsSuccess
                                && !server.Write(bit, new[] { true, true }).IsSuccess
                                && server.Read(prefix + (end - 1), 1).Content is [4],
                                $"LS {area} 末位可读，跨尾写不能污染有效位");
                        }
                        catch (IndexOutOfRangeException)
                        {
                            // 重放旧版 SoftBuffer 时记录失败并继续检查其余设备区。
                            check(false, $"LS {area} 越界访问必须返回失败结果，不能抛出索引异常");
                        }
                    }
                }
                var straddling = new AddressDetails(prefix + (end - 1), DataType.Short);
                check(ReferenceEquals(Pack(packer, straddling).Single(), straddling),
                    $"{mode} {area} 单点本身跨界时保留原始读取和错误处理");
            }
        }
        var cnet = PackerFactory.GetPacker(ProtocolFamily.LSis_Cnet)!;
        var edge = Pack(cnet, new("KB65534", DataType.Short), new("KB65536", DataType.Short));
        check(edge.Count == 2 && edge[0].Length == 2 && edge[1].AddressName == "KB65536"
            && server.Read(edge[0].AddressName, 2).Content is [3, 4] && !server.Read(edge[1].AddressName, 2).IsSuccess,
            "LS Cnet KB65534 仍能得到原值，仅 KB65536 独立报告越界");
        VerifyCnetFrameEnd(cnet, check);
        check(Pack(cnet, new("mw32767", DataType.Short), new("MW32768", DataType.Short)).Count == 2
            && Pack(cnet, new("M32767.7", DataType.Bool), new("M32768.0", DataType.Bool)).Count == 2,
            "LS Cnet 字和位按换算后的字节偏移分区，忽略设备码大小写");
    }

    /// <summary>显式允许 255 字节合批，检查驱动每次推进 254 字节时最后一帧的有符号十进制坐标。</summary>
    /// <param name="cnet">由生产工厂获得的 Cnet 组包器。</param>
    /// <param name="check">记录实际 SB 命令、尾部点位和相邻模式的处理结果。</param>
    private static void VerifyCnetFrameEnd(IPackerCore cnet, Action<bool, string> check)
    {
        var valid = new Address(new List<AddressDetails> { new("MB2147483393", DataType.Short), new("MB2147483647", DataType.Byte) });
        var batch = cnet.Pack(valid, 255, DataFormat.ABCD)!.AddressArray.Single();
        var raw = LSCnetHelper.BuildReadByteCommand(5, batch.AddressName, batch.Length);
        check(raw.IsSuccess && raw.Content.Count == 2
            && Encoding.ASCII.GetString(raw.Content[0], 1, raw.Content[0].Length - 4) == "05rSB0D%MB2147483393FE"
            && Encoding.ASCII.GetString(raw.Content[1], 1, raw.Content[1].Length - 4) == "05rSB0D%MB214748364701",
            "LS Cnet 两帧分别读 254 和 1 字节，第二帧保留 Int32 最大偏移");

        var tail = new AddressDetails("MB2147483647", DataType.Short);
        var invalid = new AddressDetails("MB2147483648", DataType.Byte);
        var crossing = new Address(new List<AddressDetails> { new("MB2147483394", DataType.Short), tail, invalid });
        var requests = cnet.Pack(crossing, 255, DataFormat.ABCD)!.AddressArray;
        check(requests.Count == 3 && requests[0] is { AddressDataType: DataType.ByteArray, Length: 2 }
            && ReferenceEquals(requests[1], tail) && ReferenceEquals(requests[2], invalid)
            && cnet.ParseAddress(invalid.AddressName).ByteIndex < 0,
            "LS Cnet 起点或末字节超出 Int32 的点原样透传，禁止第二帧从负地址读取");
        var fast = PackerFactory.GetPacker(ProtocolFamily.LSis_FastEnet)!;
        check(Pack(fast, tail).Single() is { AddressDataType: DataType.ByteArray, Length: 2 }
            && ReferenceEquals(Pack(fast, invalid).Single(), invalid),
            "LS FastEnet 单命令不推进分帧地址，仍只接受可表示的起点");
    }

    /// <summary>按正式入口组包，保留原始数据类型并使用协议默认批长。</summary>
    /// <param name="packer">由生产工厂选定的协议组包器。</param>
    /// <param name="points">本次校验的同区地址。</param>
    /// <returns>生成的批次和保持原样的单点。</returns>
    private static List<AddressDetails> Pack(IPackerCore packer, params AddressDetails[] points) =>
        packer.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
