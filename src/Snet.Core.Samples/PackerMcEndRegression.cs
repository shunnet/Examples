using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.Melsec;
using Snet.Driver.Profinet.Melsec.Helper;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>通过 MC 和 FX Links 驱动请求验证低区尾部，防止越界读被模拟服务端当作全零成功响应。</summary>
internal static class PackerMcEndRegression
{
    /// <summary>核对有效末段、越界拆批、无法安全作为批首的单点，以及不受模拟容量限制的高区与特殊设备。</summary>
    /// <param name="check">样例入口的断言回调，记录地址、模拟服务端值和预期批数。</param>
    public static void Run(Action<bool, string> check)
    {
        foreach (bool binary in new[] { true, false })
        {
            using var server = new McLoopbackServer(binary);
            foreach (var family in new[] { ProtocolFamily.Mitsubishi, ProtocolFamily.Keyence })
            {
                VerifyMc(check, server, family, "M65504", "M65519", "M65504", "M65519", true, 1);
                VerifyMc(check, server, family, "M65504", "M65520", "M65504", "M65520", true, 2);
                VerifyMc(check, server, family, "XFFE0", "XFFF0", "XFFE0", "XFFF0", true, 2);
                VerifyMc(check, server, family, "D131068", "D131069", "D131068", "D131069", false, 1);
                VerifyMc(check, server, family, "D131069", "D131070", "D131069", "D131070", false, 2);
                VerifyMc(check, server, family, "WFFFD", "WFFFE", "WFFFD", "WFFFE", false, 2);
                VerifyMc(check, server, family, "R65533", "R65534", "R65533", "R65534", false, 2);
            }
            VerifyMc(check, server, ProtocolFamily.Mitsubishi, "ZR131069", "ZR131070", "ZR131069", "ZR131070", false, 2);
            VerifyMc(check, server, ProtocolFamily.Keyence, "EM31069", "EM31070", "D131069", "D131070", false, 2);
            VerifyMc(check, server, ProtocolFamily.Keyence, "ZF131069", "ZF131070", "ZR131069", "ZR131070", false, 2);
            VerifyMc(check, server, ProtocolFamily.Keyence, "FM65533", "FM65534", "R65533", "R65534", false, 2);
            VerifyMc(check, server, ProtocolFamily.Keyence, "MR409400", "MR409500", "M65504", "M65520", true, 2);
        }

        foreach (var family in new[] { ProtocolFamily.Mitsubishi, ProtocolFamily.Keyence })
        {
            VerifyTail(check, family, "M65521", DataType.Bool);
            VerifyTail(check, family, "D131071", DataType.Short);
            VerifyTail(check, family, "WFFFF", DataType.Short);
            foreach (var (a, b, type) in new[]
            {
                ("M65536", "M65552", DataType.Bool), ("D131072", "D131073", DataType.Short),
                ("D65534", "D65535", DataType.Short), ("W10000", "W10001", DataType.Short),
                ("SM65521", "SM65522", DataType.Bool), ("SD65534", "SD65535", DataType.Short)
            })
            {
                var batches = Pack(family, new(a, type), new(b, type));
                check(batches.Count == 1 && batches[0].AddressExtendParam is List<BytesModel> { Count: 2 },
                    $"{family} {a}/{b} 未跨越实际存储边界，仍应合批");
            }
        }
        VerifyTail(check, ProtocolFamily.Keyence, "MR409501", DataType.Bool);
        VerifyTail(check, ProtocolFamily.Keyence, "EM31071", DataType.Short);
        VerifyFx(check);
    }

    /// <summary>在 MC 服务端的实际设备区写入非零值，驱动按对应厂商地址构造字读帧，再对照解包结果。</summary>
    /// <param name="check">接收两端实值和批数断言。</param>
    /// <param name="server">执行真实 ASCII 或二进制命令的本地服务端。</param>
    /// <param name="family">三菱或基恩士地址语法。</param>
    /// <param name="first">提交给组包器的首点。</param>
    /// <param name="last">提交给组包器的末点。</param>
    /// <param name="sourceFirst">首点映射到三菱服务端的物理地址。</param>
    /// <param name="sourceLast">末点映射到三菱服务端的物理地址。</param>
    /// <param name="bit">位区写入真值，字区写入两个不同的非零短整数。</param>
    /// <param name="count">预期批数，允许安全的请求恰好抵达存储区末端。</param>
    private static void VerifyMc(Action<bool, string> check, McLoopbackServer server, ProtocolFamily family,
        string first, string last, string sourceFirst, string sourceLast, bool bit, int count)
    {
        bool written = bit
            ? server.Write(sourceFirst, new[] { true }).IsSuccess && server.Write(sourceLast, new[] { true }).IsSuccess
            : server.Write(sourceFirst, new byte[] { 17, 17 }).IsSuccess && server.Write(sourceLast, new byte[] { 34, 34 }).IsSuccess;
        var type = bit ? DataType.Bool : DataType.Short;
        var batches = Pack(family, new(first, type), new(last, type));
        check(written && batches.Count == count && VerifyValues(batches, first, last, bit, b => server.ReadBatch(family, b)),
            $"{family} {(server.IsBinary ? "Binary" : "ASCII")} {first}/{last} 预期 {count} 批，解包值应等于内存实值");
    }

    /// <summary>核对 FX Links 的 QR 读命令，以报文中的起点、字数读取 D/R 区并验证站号前缀不影响末端限制。</summary>
    /// <param name="check">记录末端拆批、透传及非零回读断言。</param>
    private static void VerifyFx(Action<bool, string> check)
    {
        using var server = new MelsecFxLinksServer();
        using var client = new MelsecFxLinksOverTcp();
        foreach (var area in new[] { "D", "R" })
        {
            string first = "s=2;" + area + "65533", last = "s=2;" + area + "65534";
            bool written = server.Write(area + "65533", new byte[] { 17, 17, 34, 34 }).IsSuccess;
            var batches = Pack(ProtocolFamily.MitsubishiFx, new(first, DataType.Short), new(last, DataType.Short));
            check(written && batches.Count == 2 && VerifyValues(batches, first, last, false, batch =>
            {
                var command = MelsecFxLinksHelper.BuildReadCommand(client, batch.AddressName, batch.Length, false).Content.Single();
                var frame = Encoding.ASCII.GetString(command);
                if (!frame.StartsWith("02FFQR", StringComparison.Ordinal)) return [];
                return server.Read(frame[7..^2], Convert.ToUInt16(frame[^2..], 16)).Content;
            }), $"FX Links {first}/{last} 保留站号，两个 QR 请求都应读到非零值");
            VerifyTail(check, ProtocolFamily.MitsubishiFx, area + "65535", DataType.Short);
        }
    }

    /// <summary>逐批执行字读并使用生产解包模型核对原始点名、值和总数，避免仅以通信成功判断读取正确。</summary>
    /// <param name="batches">实际组包结果。</param>
    /// <param name="first">原始首点名。</param>
    /// <param name="last">原始末点名。</param>
    /// <param name="bit">决定核对布尔真值还是不同的短整数。</param>
    /// <param name="read">按驱动报文读取模拟数据的回调。</param>
    /// <returns>两个点恰好各解出一次且取值正确时返回真。</returns>
    private static bool VerifyValues(List<AddressDetails> batches, string first, string last, bool bit, Func<AddressDetails, byte[]> read)
    {
        var actual = new List<AddressValue>();
        foreach (var batch in batches)
        {
            if (batch.AddressExtendParam is not List<BytesModel> models) return false;
            var result = new BytesHandler().Transform(read(batch), DateTime.Now, models);
            if (!result.Status || result.ResultData is not ConcurrentDictionary<string, AddressValue> values) return false;
            actual.AddRange(values.Values);
        }
        return actual.Count == 2
            && actual.Any(v => v.AddressName == first && (bit ? v.ResultValue is true : Equals(v.ResultValue, (short)0x1111)))
            && actual.Any(v => v.AddressName == last && (bit ? v.ResultValue is true : Equals(v.ResultValue, (short)0x2222)));
    }

    /// <summary>单点原生读取可用，但模型扩读将超出有效范围时，必须保留原对象及其元数据。</summary>
    /// <param name="check">接收原对象引用检查。</param>
    /// <param name="family">待检查的组包协议。</param>
    /// <param name="name">最后一个或最后几个合法地址。</param>
    /// <param name="type">原生读取类型。</param>
    private static void VerifyTail(Action<bool, string> check, ProtocolFamily family, string name, DataType type)
    {
        var point = new AddressDetails(name, type);
        check(ReferenceEquals(Pack(family, point).Single(), point), $"{family} {name} 扩读越界时保留单点");
    }

    /// <summary>从协议工厂进入生产组包流程，保留默认长度限制与原始地址。</summary>
    /// <param name="family">测试的协议族。</param>
    /// <param name="points">需要合并或原样透传的点位。</param>
    /// <returns>本轮生成的读取请求。</returns>
    private static List<AddressDetails> Pack(ProtocolFamily family, params AddressDetails[] points) =>
        PackerFactory.GetPacker(family)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;

    /// <summary>只在进程内执行驱动生成的 MC 核心命令，使用服务端原有的设备选择和缓冲区边界。</summary>
    private sealed class McLoopbackServer(bool binary) : MelsecMcServer(binary)
    {
        /// <summary>按相应厂商语法解析批首，构造真实 MC 字读请求，检查状态后返回原始解包字节。</summary>
        /// <param name="family">决定使用三菱或基恩士地址解析器。</param>
        /// <param name="batch">消费层的批首地址与未经换算的模型长度。</param>
        /// <returns>服务端有效载荷，解析或响应校验失败时返回空数组。</returns>
        public byte[] ReadBatch(ProtocolFamily family, AddressDetails batch)
        {
            var address = family == ProtocolFamily.Keyence
                ? McAddressData.ParseKeyenceFrom(batch.AddressName, batch.Length, false)
                : McAddressData.ParseMelsecFrom(batch.AddressName, batch.Length, false);
            if (!address.IsSuccess) return [];
            if (IsBinary)
            {
                var reply = ReadFromMcCore(McBinaryHelper.BuildReadMcCoreCommand(address.Content, false));
                return McBinaryHelper.CheckResponseContentHelper(reply).IsSuccess ? reply[11..] : [];
            }
            var ascii = ReadFromMcAsciiCore(McAsciiHelper.BuildAsciiReadMcCoreCommand(address.Content, false));
            return McAsciiHelper.CheckResponseContent(ascii).IsSuccess ? McAsciiHelper.ExtractActualDataHelper(ascii[22..], false) : [];
        }
    }
}
