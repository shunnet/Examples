using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver.Profinet.GE;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;

namespace Snet.Core.Samples;

/// <summary>用 GE SRTP 真实请求与模拟服务端响应，核对字区末端的多字数据不会影响相邻有效点。</summary>
internal static class PackerGeBoundaryRegression
{
    /// <summary>检查三种字区的最后两个字、超出末字的数值和文本，以及与字号无关的最后一个位点。</summary>
    /// <param name="check">样例入口传入的回调，记录受检点名、返回值和透传情况。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new LoopbackServer();
        foreach (string area in new[] { "R", "AI", "AQ" })
        {
            var first = new AddressDetails(area + "65535", DataType.Short);
            var last = new AddressDetails(area + "65536", DataType.Short);
            bool written = server.Write(first.AddressName, new byte[] { 17, 17, 34, 34 }).IsSuccess;
            var valid = Pack(first, last);
            check(written && valid.Count == 1 && valid[0].Length == 4
                && server.Matches(valid[0], first.AddressName, (short)0x1111)
                && server.Matches(valid[0], last.AddressName, (short)0x2222),
                $"GE {area} 最后两个 Short 可同批读取，实际命令正好覆盖两个字");

            foreach (var tail in new[]
            {
                new AddressDetails(area + "65536", DataType.Int),
                new AddressDetails(area + "65536", DataType.Double),
                new AddressDetails(area + "65536", DataType.String, 4)
            })
            {
                var result = Pack(first, tail);
                var batch = result.SingleOrDefault(p => p.AddressDataType == DataType.ByteArray);
                bool preserved = batch != null && server.Matches(batch, first.AddressName, (short)0x1111);
                check(preserved && batch!.Length == 2 && result.Count == 2 && result.Any(p => ReferenceEquals(p, tail)),
                    $"GE {tail.AddressName} 的 {tail.AddressDataType} 跨末字时保留原对象，前一字仍应读出 0x1111");
            }
        }

        var bit = new AddressDetails("M65536", DataType.Bool);
        var bits = Pack(bit);
        check(server.Write(bit.AddressName, new[] { true }).IsSuccess && bits.Count == 1 && bits[0].AddressName == "M8192"
            && bits[0].Length == 1 && server.Matches(bits[0], bit.AddressName, true),
            "GE M65536 仍从第 8192 个字节取最高位，不受字区末端规则影响");
    }

    /// <summary>使用生产工厂和默认批长度，保留原对象以验证越界点的透传行为。</summary>
    /// <param name="points">待测试的位点或同一字区的数值、文本点。</param>
    /// <returns>实际字节批与原样保留的点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.GE)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;

    /// <summary>通过服务端的原始命令入口执行进程内回环，避免直接调用内存 Read 时把字节长度误作字数。</summary>
    private sealed class LoopbackServer : GeSRTPServer
    {
        /// <summary>用驱动将模型长度转换为线上读取单位，并执行应答提取和生产解包后核对目标点值。</summary>
        /// <param name="batch">组包生成的字节批，包含实际请求地址和解包模型。</param>
        /// <param name="name">需要核对的原始点名。</param>
        /// <param name="expected">固定写入的非零短整数或布尔真值。</param>
        /// <returns>组帧、读取和解包全部成功并且原始点值一致时返回真。</returns>
        public bool Matches(AddressDetails batch, string name, object expected)
        {
            if (batch.AddressExtendParam is not List<BytesModel> models) return false;
            var command = GeHelper.BuildReadCommand(batch.AddressName, batch.Length, false);
            if (!command.IsSuccess) return false;
            var response = ReadFromCoreServer(null!, command.Content);
            if (!response.IsSuccess) return false;
            var payload = GeHelper.ExtraResponseContent(response.Content);
            if (!payload.IsSuccess) return false;
            var decoded = new BytesHandler().Transform(payload.Content, DateTime.Now, models);
            return decoded.Status && decoded.ResultData is ConcurrentDictionary<string, AddressValue> values
                && values.Values.Any(v => v.AddressName == name && Equals(v.ResultValue, expected));
        }
    }
}
