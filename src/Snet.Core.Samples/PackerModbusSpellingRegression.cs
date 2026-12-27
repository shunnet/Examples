using Snet.Core.packer;
using Snet.Driver.Core.Address;
using Snet.Driver.ModBus;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>用原生 Modbus 地址类和读命令验证空白、空段及重复修饰符，防止组包擅自修正驱动拒绝的地址。</summary>
internal static class PackerModbusSpellingRegression
{
    /// <summary>逐项比较单读与批首的站号、功能码和寄存器号，检查无效原文降级及位号拆分。</summary>
    /// <param name="check">样例入口的断言回调，逐个记录合法写法和无效写法的比对结果。</param>
    public static void Run(Action<bool, string> check)
    {
        var packer = PackerFactory.GetPacker(ProtocolFamily.Modbus)!;
        foreach (string name in new[]
        {
            "10H ", " 10H", "10 h", "s=2;10H\t", "x=4; 10h", "s=2;10H ;w=16",
            "s=\u00A02;16", "x=3\u00A0;16", "w=\u00A016;16", "\u00A016",
            "s=256;s=2;16", "x=bad;x=3;16", "w=256;w=16;16", "s=2; ;16"
        })
        {
            var point = new AddressDetails(name, DataType.Short);
            var native = ModbusInfo.BuildReadModbusCommand(name, 1, 7, true, 3);
            var output = packer.Pack(new Address(point), 0, DataFormat.ABCD)!.AddressArray;
            check(!native.IsSuccess && packer.ParseAddress(name).ByteIndex < 0 && packer.GetRegionKey(name) == string.Empty
                && output.Count == 1 && ReferenceEquals(output[0], point),
                $"Modbus 原生拒绝的 [{name}] 不经裁剪或重复修饰符覆盖后组包");
        }

        foreach (string name in new[]
        {
            "10H", "10h", " 16 ", "s=2; 16\t", ";;s=2;;10H;;", "s=1;S=2;10H",
            "x=3;x=4;10H", "w=6;w=16;10H", "10H;s=2;x=4;w=6", "s= 2 ;x= 4 ;w= 6 ;16",
            "s=1;S=2;;X=2;x=4;w=6;W=16;;10h;"
        })
        {
            var native = new ModbusAddress(name, 7, 3);
            var next = new AddressDetails($"s={native.Station};x={native.Function};17", DataType.Short);
            // 默认站号并非显式站号，未指定时相邻点也必须保持默认路由。
            if (!name.Contains("s=", StringComparison.OrdinalIgnoreCase))
                next = new AddressDetails($"x={native.Function};17", DataType.Short);
            var point = new AddressDetails(name, DataType.Short);
            var output = packer.Pack(new Address(new List<AddressDetails> { next, point }), 0, DataFormat.ABCD)!.AddressArray;
            var single = ModbusInfo.BuildReadModbusCommand(name, 1, 7, true, 3);
            var packed = ModbusInfo.BuildReadModbusCommand(output[0].AddressName, 2, 7, true, 3);
            check(output.Count == 1 && output[0].Length == 4 && output[0].AddressExtendParam is List<BytesModel> models
                && models.Count == 2 && models[0].Address == name && models[1].StartBit == 2
                && native.AddressStart == 16 && single.IsSuccess && packed.IsSuccess
                && single.Content[0].AsSpan(0, 4).SequenceEqual(packed.Content[0].AsSpan(0, 4))
                && new ModbusAddress(output[0].AddressName, 7, 3).WriteFunction == native.WriteFunction,
                $"Modbus [{name}] 忽略空段，重复 s/x/w 按末次有效值生效，合批仍保留原始点名");
        }

        foreach (string name in new[] { "10H.1 ", "s=2;10h.15\t", " 10H.1", "10H .1" })
        {
            var point = new AddressDetails(name, DataType.Bool);
            var register = ModbusInfo.BuildReadModbusCommand(name[..name.IndexOf('.')], 1, 7, true, 3);
            var output = packer.Pack(new Address(point), 0, DataFormat.ABCD)!.AddressArray.Single();
            check(register.IsSuccess
                ? output.AddressDataType == DataType.ByteArray && output.AddressName == name[..name.IndexOf('.')]
                : ReferenceEquals(output, point), $"Modbus [{name}] 点号前按十六进制原文解析，位号尾部空白单独处理");
        }
    }
}
