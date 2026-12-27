using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver.Profinet.Yokogawa;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace Snet.Core.Samples;

/// <summary>将横河 Driver 的位读和字读报文送入内置服务端，核对位区末端的实值、分帧与高区寻址。</summary>
internal static class PackerYokogawaRegression
{
    /// <summary>覆盖六个位区、一帧和两帧的最后安全起点、单点透传以及超出模拟存储区的合法驱动地址。</summary>
    /// <param name="check">样例入口的断言回调，记录各组地址和期望的分批行为。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new LoopbackServer();
        foreach (char area in "XYIEML")
        {
            VerifyPair(server, check, area, 65504, 65519, 1);
            VerifyPair(server, check, area, 65504, 65520, 2);
            var tail = new AddressDetails($"{area}65521", DataType.Bool);
            check(ReferenceEquals(Pack(tail).Single(), tail) && server.Write(tail.AddressName, new[] { true }).IsSuccess
                && server.ReadFrames(tail.AddressName, 1, true).SequenceEqual(new byte[] { 1 }),
                $"横河 {tail.AddressName} 不足一字，保留原对象并通过位读取得真值");
        }

        // 长度 65 开始发送第二帧。首帧占 1024 位，第二帧起点仅前进 64 位，长度 128 时共需 1088 位。
        VerifyPair(server, check, 'M', 64513, 65025, 2);
        VerifyPair(server, check, 'M', 64512, 65503, 1);
        VerifyPair(server, check, 'M', 64512, 65504, 2);
        VerifyPair(server, check, 'M', 64448, 65471, 1);
        VerifyPair(server, check, 'M', 64449, 65472, 2);

        var high = Pack(new("m65536", DataType.Bool), new("M66559", DataType.Bool), new("M66560", DataType.Bool));
        check(high.Count == 2 && high[0].AddressName == "M65536" && high[0].Length == 128
            && high[1].AddressName == "M66560" && high[1].Length == 1
            && high.SelectMany(b => YokogawaLinkTcp.BuildReadCommand(1, b.AddressName, b.Length, false).Content)
                .Select(frame => BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(6))).SequenceEqual(new[] { 65536, 65600, 66560 }),
            "横河高区按 32 位地址生成帧，模型继续使用首帧可用的 128 字节");
    }

    /// <summary>在两端写入真值，以原生位读为基准，逐帧执行实际字读并解包，防止越界后成功返回一串零。</summary>
    /// <param name="server">只在本进程内收发 Driver 命令的模拟服务端。</param>
    /// <param name="check">检查结果回调。</param>
    /// <param name="area">横河位区代码。</param>
    /// <param name="first">首点绝对位号。</param>
    /// <param name="last">末点绝对位号。</param>
    /// <param name="count">按帧的实际读取范围推算出的预期批数。</param>
    private static void VerifyPair(LoopbackServer server, Action<bool, string> check, char area, int first, int last, int count)
    {
        var points = new[] { new AddressDetails($"{area}{first}", DataType.Bool), new AddressDetails($"{area}{last}", DataType.Bool) };
        bool written = points.All(p => server.Write(p.AddressName, new[] { true }).IsSuccess
            && server.ReadFrames(p.AddressName, 1, true).SequenceEqual(new byte[] { 1 }));
        var batches = Pack(points);
        var actual = new List<AddressValue>();
        foreach (var batch in batches)
        {
            if (batch.AddressExtendParam is not List<BytesModel> models) continue;
            byte[] payload = server.ReadFrames(batch.AddressName, batch.Length, false);
            var decoded = new BytesHandler().Transform(payload, DateTime.Now, models);
            if (decoded.Status && decoded.ResultData is ConcurrentDictionary<string, AddressValue> values)
                actual.AddRange(values.Values);
        }
        check(written && batches.Count == count && actual.Count == 2
            && points.All(p => actual.Any(v => v.AddressName == p.AddressName && v.ResultValue is true)),
            $"横河 {area}{first}/{area}{last} 预期 {count} 批，字读解包与单点位读均为真");
    }

    /// <summary>通过生产工厂组包，让默认上限和协议自身的位流限制共同生效。</summary>
    /// <param name="points">保持原始对象和地址大小写的测试点。</param>
    /// <returns>生产组包器生成的批和透传点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Yokogawa)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;

    /// <summary>复用服务端命令处理入口，不开放端口，避免用简化的内存读取替代线上帧的地址与长度校验。</summary>
    private sealed class LoopbackServer : YokogawaLinkServer
    {
        /// <summary>按 Driver 的分帧顺序执行位读或字读，去除应答头后拼接有效负载。</summary>
        /// <param name="address">原生位地址或批首地址。</param>
        /// <param name="length">单点位数或消费层直接传给字读的模型长度。</param>
        /// <param name="bit">为真时使用命令 01，否则使用命令 17。</param>
        /// <returns>所有帧的有效数据，任一帧失败时返回空数组以使对应断言失败。</returns>
        public byte[] ReadFrames(string address, ushort length, bool bit)
        {
            var request = YokogawaLinkTcp.BuildReadCommand(1, address, length, bit);
            if (!request.IsSuccess) return [];
            var data = new List<byte>();
            foreach (var frame in request.Content)
            {
                var reply = ReadFromCoreServer(null!, frame);
                if (!reply.IsSuccess) return [];
                var payload = YokogawaLinkTcp.CheckContent(reply.Content);
                if (!payload.IsSuccess) return [];
                data.AddRange(payload.Content);
            }
            return data.ToArray();
        }
    }
}
