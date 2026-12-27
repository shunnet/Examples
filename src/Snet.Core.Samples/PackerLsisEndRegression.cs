using Snet.Core.packer;
using Snet.Driver.Profinet.LSIS;
using Snet.Model.data;
using Snet.Model.@enum;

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
            foreach (char area in mode == ProtocolFamily.LSis_Cnet ? "PMIQUDT" : "PMDT")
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
                var straddling = new AddressDetails(prefix + (end - 1), DataType.Short);
                check(ReferenceEquals(Pack(packer, straddling).Single(), straddling),
                    $"{mode} {area} 单点本身跨界时保留原始读取和错误处理");
            }
        }
        var cnet = PackerFactory.GetPacker(ProtocolFamily.LSis_Cnet)!;
        check(Pack(cnet, new("mw32767", DataType.Short), new("MW32768", DataType.Short)).Count == 2
            && Pack(cnet, new("M32767.7", DataType.Bool), new("M32768.0", DataType.Bool)).Count == 2,
            "LS Cnet 字和位按换算后的字节偏移分区，忽略设备码大小写");
    }

    /// <summary>按正式入口组包，保留原始数据类型并使用协议默认批长。</summary>
    /// <param name="packer">由生产工厂选定的协议组包器。</param>
    /// <param name="points">本次校验的同区地址。</param>
    /// <returns>生成的批次和保持原样的单点。</returns>
    private static List<AddressDetails> Pack(IPackerCore packer, params AddressDetails[] points) =>
        packer.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
