using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver.Profinet.AllenBradley;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;

namespace Snet.Core.Samples;

/// <summary>按 Rockwell 1766-RM001J 表 11 的 L 文件布局验证元素号、命令字节数和实际解包偏移。</summary>
internal static class PackerSlcWidthRegression
{
    /// <summary>
    /// L 文件的一个元素占两个 16 位字。用三个内容互异的连续元素检测跳读，同时验证同址的
    /// <see cref="DataType.Long"/> 仍读取两个元素。仅构造原生命令和内存响应，不连接设备。
    /// </summary>
    /// <param name="check">记录三种命令、模型宽度、解包值及批长边界的验证结果。</param>
    public static void Run(Action<bool, string> check)
    {
        var packer = PackerFactory.GetPacker(ProtocolFamily.AllenBradley)!;
        var points = new Address(new List<AddressDetails>
        {
            new("L9:8", DataType.Int), new("L9:7", DataType.Int), new("L9:7", DataType.Long)
        });
        var batch = packer.Pack(points, 0, DataFormat.DCBA)!.AddressArray.Single();
        var models = (List<BytesModel>)batch.AddressExtendParam!;
        check(batch.AddressName == "L9:7" && batch.Length == 8 && models.Count == 3
            && models.Any(m => m.Address == "L9:8" && m.StartBit == 4 && m.Length == 4)
            && models.Any(m => m.DataType == DataType.Long && m.StartBit == 0 && m.Length == 8),
            "L 文件相邻元素步长为 4 字节，Long 标量仍读满 8 字节");

        // 三种驱动均应编码 A2 读命令、8 字节、文件号 9、L 类型码 0x91 和元素号 7。
        byte[] expected = { 0xA2, 8, 9, 0x91, 7, 0 };
        var slc = AllenBradleySLCNet.BuildReadCommand(batch.AddressName, batch.Length);
        var df1 = AllenBradleyDF1Serial.BuildProtectedTypedLogicalReadWithThreeAddressFields(2, 1, 1, batch.AddressName, batch.Length);
        var pccc = AllenBradleyHelper.PackExecutePCCCRead(1, batch.AddressName, batch.Length);
        check(slc.IsSuccess && slc.Content.AsSpan(8).SequenceEqual(expected), "SLC 按 L 元素号寻址并按字节请求");
        check(df1.IsSuccess && df1.Content.AsSpan(6).SequenceEqual(expected), "DF1 站点头后的 L 文件读取字段正确");
        check(pccc.IsSuccess && pccc.Content.AsSpan(17).SequenceEqual(expected), "CIP 封装的 PCCC 读取字段正确");

        // 固定小端数据依次对应 L9:7、L9:8、L9:9，不用组包模型反向填值，防止错误步长自证。
        byte[] file = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var decoded = new BytesHandler().Transform(file[..batch.Length], DateTime.UtcNow, models);
        check(decoded.Status && decoded.ResultData is ConcurrentDictionary<string, AddressValue> values
            && values.Count == 3
            && values.Values.Any(v => v.AddressName == "L9:7" && Equals(v.ResultValue, 0x04030201))
            && values.Values.Any(v => v.AddressName == "L9:8" && Equals(v.ResultValue, 0x08070605))
            && values.Values.Any(v => v.AddressName == "L9:7" && Equals(v.ResultValue, 0x0807060504030201L)),
            "相邻两个 L 文件 Int 取各自 4 字节，同址 Long 解出完整的 8 字节");

        var pair = new Address(points.AddressArray.Take(2).ToList());
        check(packer.Pack(pair, 8, DataFormat.DCBA)!.AddressArray.Count == 1
            && packer.Pack(pair, 7, DataFormat.DCBA)!.AddressArray.Count == 2,
            "相邻两个 L 文件 Int 恰好合成 8 字节，上限 7 字节时拆批");
    }
}
