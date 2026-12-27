using Snet.Core.packer;
using Snet.Driver.Profinet.Fuji;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>用实际 SPH 读帧验证内置服务端末端的访问范围，区分模型占用字节与线上请求字数。</summary>
internal static class PackerFujiSphRegression
{
    /// <summary>逐区验证有余量、刚好越界、位对齐和独立高地址，并确认末点可以回到单点读取。</summary>
    /// <param name="check">记录断言结果及地址，便于定位发生越界的区域。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new LoopbackServer();
        foreach (string area in new[] { "M1.", "M3.", "M10.", "I", "Q" })
        {
            var left = new AddressDetails(area + "65532", DataType.Short);
            var right = new AddressDetails(area + "65533", DataType.Short);
            var last = new AddressDetails(area + "65534", DataType.Short);
            // 字区和位区共用这三个非零字，防止空缓冲与越界读回的全零数据混淆。
            bool written = server.Write(left.AddressName, new byte[] { 1, 128, 2, 128, 3, 128 }).IsSuccess;
            var split = Pack(left, right);
            check(written && split.Count == 2 && split.All(b => b.Length == 2)
                && split[0].AddressName == left.AddressName && split[1].AddressName == right.AddressName
                && server.ReadFrame(left.AddressName, 4).Length == 0
                && split.All(b => server.ReadFrame(b.AddressName, b.Length).Take(2).SequenceEqual(server.ReadFrame(b.AddressName, 1)))
                && server.ReadFrame(right.AddressName, 1).SequenceEqual(new byte[] { 2, 128 }),
                $"富士 SPH {area}65532 起第四字越界，拆批后两次读均与单字读取一致");
            check(ReferenceEquals(Pack(last).Single(), last)
                && server.ReadFrame(last.AddressName, 1).SequenceEqual(new byte[] { 3, 128 }),
                $"富士 SPH {area}65534 只剩一个字，保留原始 Short 读取");
            var highBit = new AddressDetails(last.AddressName + ".15", DataType.Bool);
            var bits = Pack(new(left.AddressName + ".15", DataType.Bool), new(right.AddressName + ".15", DataType.Bool));
            check(bits.Count == 2 && bits.All(b => b.Length == 2 && server.ReadFrame(b.AddressName, b.Length) is [_, 128, ..])
                && ReferenceEquals(Pack(highBit).Single(), highBit)
                && Pack(new AddressDetails(last.AddressName + ".0", DataType.Bool)).Single().Length == 1,
                $"富士 SPH {area} 位批从所在字计算可读余量，末字的高位透传");
            var fits = Pack(new(area + "65531", DataType.Short), left);
            check(fits.Count == 1 && fits[0].Length == 4 && server.ReadFrame(fits[0].AddressName, 4).Length == 8,
                $"富士 SPH {area} 起点加字数等于 65535 时仍可合批");
            var upper = Pack(new(area + "65535", DataType.Short), new(area + "65536", DataType.Short));
            check(upper.Count == 1 && upper[0].Length == 4
                && FujiSPHNet.BuildReadCommand(1, upper[0].AddressName, 4).Content.Single()[21..26]
                    .SequenceEqual(new byte[] { 255, 255, 0, 4, 0 }),
                $"富士 SPH {area} 独立高地址继续按 24 位寻址");
        }
    }

    /// <summary>使用生产工厂的默认 SPH 模式，不改变调用方传入的点对象。</summary>
    /// <param name="points">一组同一区域的字或位地址。</param>
    /// <returns>组包器输出的批次和保留的单点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Fuji)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;

    /// <summary>在进程内直连原生服务端命令处理方法，保留线上字数与地址检查，不监听端口。</summary>
    private sealed class LoopbackServer : FujiSPHServer
    {
        /// <summary>构造一个 SPH 请求并解析原生应答，本组用例的字数均小于 Driver 的分帧上限。</summary>
        /// <param name="address">原始点名或组包后的批首，带位号时仍从所属字读取。</param>
        /// <param name="length">实际传给 Driver 的请求字数。</param>
        /// <returns>应答有效载荷，构帧或服务端返回错误时为空。</returns>
        public byte[] ReadFrame(string address, ushort length)
        {
            var request = FujiSPHNet.BuildReadCommand(1, address, length);
            if (!request.IsSuccess) return [];
            var response = ReadFromCoreServer(null!, request.Content.Single());
            if (!response.IsSuccess) return [];
            var payload = FujiSPHNet.ExtractActualData(response.Content);
            return payload.IsSuccess ? payload.Content : [];
        }
    }
}
