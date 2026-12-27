using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver.Profinet.Panasonic;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>对照 MEWTOCOL 的 RD 请求和内置服务端非零响应，分别检查低区容量与高区五位地址字段。</summary>
internal static class PackerPanasonicEndRegression
{
    /// <summary>覆盖 D/DT 同区别名、LD 和 F，核对末端拆批、原生单点及驱动仍能编码的五位高区。</summary>
    /// <param name="check">样例入口的断言回调，记录各设备区的地址、期望批数和真实解包值。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new PanasonicMewtocolServer();
        foreach (string area in new[] { "D", "DT", "LD", "F" })
        {
            string nextArea = area == "D" ? "DT" : area;
            VerifyRead(server, check, area + "65532", nextArea + "65533", 1);
            VerifyRead(server, check, area + "65533", nextArea + "65534", 2);
            foreach (int word in new[] { 65535, 99999 })
            {
                var tail = new AddressDetails(area + word, DataType.Short);
                check(ReferenceEquals(Pack(tail).Single(), tail), $"松下 {tail.AddressName} 单字扩读越界，保留原始点");
            }
            foreach (var (head, count) in new[] { (65536, 1), (99996, 1), (99997, 2) })
            {
                var batches = Pack(new(area + head, DataType.Short), new(nextArea + (head + 1), DataType.Short));
                check(batches.Count == count && batches.All(b => b.AddressDataType == DataType.ByteArray
                    && b.Length == 4 / count && FitsField(b)), $"松下 {area}{head} 高区按五位起止字号编码，预期 {count} 批");
            }
        }
    }

    /// <summary>写入两个不同的非零字，按消费层长度生成 RD 帧，执行模拟端命令后将原始应答交给驱动和生产解包器。</summary>
    /// <param name="server">内置 MEWTOCOL 服务端，使用进程内命令入口，无需端口。</param>
    /// <param name="check">检查批数、点名和两个短整数的回调。</param>
    /// <param name="first">两个相邻字中的首点。</param>
    /// <param name="last">后一个字，允许使用同一 D 区的 DT 别名。</param>
    /// <param name="count">允许刚好读满存储区，超出一字则需拆成两批。</param>
    private static void VerifyRead(PanasonicMewtocolServer server, Action<bool, string> check, string first, string last, int count)
    {
        bool written = server.Write(first, new byte[] { 17, 17, 34, 34 }).IsSuccess;
        var batches = Pack(new(first, DataType.Short), new(last, DataType.Short));
        var values = new List<AddressValue>();
        foreach (var batch in batches)
        {
            if (batch.AddressExtendParam is not List<BytesModel> models) continue;
            var command = PanasonicHelper.BuildReadCommand(server.Station, batch.AddressName, batch.Length, false);
            if (!command.IsSuccess || command.Content.Count != 1) continue;
            byte[] frame = command.Content[0];
            var response = PanasonicHelper.PackPanasonicCommand(server.Station, server.ReadFromCommand(frame), frame[0] == '<');
            var payload = PanasonicHelper.ExtraActualData(response.Content);
            if (!payload.IsSuccess) continue;
            var result = new BytesHandler().Transform(payload.Content, DateTime.Now, models);
            if (result.Status && result.ResultData is ConcurrentDictionary<string, AddressValue> decoded)
                values.AddRange(decoded.Values);
        }
        check(written && batches.Count == count && values.Count == 2
            && values.Any(v => v.AddressName == first && Equals(v.ResultValue, (short)0x1111))
            && values.Any(v => v.AddressName == last && Equals(v.ResultValue, (short)0x2222)),
            $"松下 {first}/{last} 预期 {count} 批，RD 实际响应应解出 0x1111 与 0x2222");
    }

    /// <summary>检查高区 RD 帧的两个五位数字字段，避免只验证批数而漏掉末地址溢出。</summary>
    /// <param name="batch">待转换为 MEWTOCOL 命令的高区字批。</param>
    /// <returns>报文长度正确且起止字号覆盖模型请求的完整字数时返回真。</returns>
    private static bool FitsField(AddressDetails batch)
    {
        var request = PanasonicHelper.BuildReadCommand(1, batch.AddressName, batch.Length, false);
        if (!request.IsSuccess || request.Content.Count != 1 || request.Content[0].Length != 20) return false;
        string frame = Encoding.ASCII.GetString(request.Content[0]);
        return int.TryParse(frame.AsSpan(7, 5), out int start) && int.TryParse(frame.AsSpan(12, 5), out int end)
            && start == PanasonicHelper.AnalysisAddress(batch.AddressName).Content2 && end == start + batch.Length - 1;
    }

    /// <summary>使用生产工厂与默认读取长度，原始点可用于透传引用比较。</summary>
    /// <param name="points">同一区域的一个或多个字点。</param>
    /// <returns>组包后生成的字节批或原始透传点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Panasonic)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
