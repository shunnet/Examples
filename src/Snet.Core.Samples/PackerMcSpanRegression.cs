using Snet.Core.packer;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.Melsec.Helper;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>用实际 MC 报文检查分帧后的起始地址，覆盖三菱与基恩士的字设备、位设备和别名。</summary>
internal static class PackerMcSpanRegression
{
    /// <summary>验证恰好一帧、后续帧起点恰好可编码及超出一个地址的三种边界，避免误拆合法末段。</summary>
    /// <param name="check">样例入口的断言回调，记录结果和对应的地址说明。</param>
    public static void Run(Action<bool, string> check)
    {
        int ascii = McHelper.GetReadWordLength(McType.MCAscii);
        int binary = McHelper.GetReadWordLength(McType.McBinary);
        var word = McAddressData.ParseKeyenceFrom("EM899540", 1, false).Content;
        word.AddressStart += ascii;
        check(word.AddressStart == 1000000 &&
            Encoding.ASCII.GetString(McAsciiHelper.BuildAsciiReadMcCoreCommand(word, false), 10, 6) == "100000",
            "MC ASCII 后续帧的 EM 基址叠加后超过六位，原生命令会截断末位");
        var bit = McAddressData.ParseMelsecFrom($"B{0x1000000 - binary * 16:X}", 1, false).Content;
        bit.AddressStart += binary * 16;
        check(bit.AddressStart == 0x1000000 &&
            McBinaryHelper.BuildReadMcCoreCommand(bit, false).Skip(4).Take(3).All(b => b == 0),
            "MC Binary 位区按每字 16 位推进，超过 24 位的后续帧起点回绕到零");

        foreach (var family in new[] { ProtocolFamily.Mitsubishi, ProtocolFamily.Keyence })
        {
            VerifyPair(check, family, "D999540", "D999999", DataType.Short, 2);
            VerifyPair(check, family, "D999540", "D999769", DataType.Short, 1);
            VerifyPair(check, family, "D999539", "D999770", DataType.Short, 1);
            VerifyPair(check, family, "M992640", "M996320", DataType.Bool, 2);
            VerifyPair(check, family, "M992640", "M996319", DataType.Bool, 1);
            VerifyPair(check, family, "M992639", "M996320", DataType.Bool, 1);
            // 第三帧 ASCII 起点仍在 24 位范围内，而第二帧 Binary 首地址恰好溢出。
            VerifyPair(check, family, $"W{0x1000000 - binary:X}", $"W{0x1000000 - binary / 2:X}", DataType.Short, 2);
            VerifyPair(check, family, $"B{0x1000000 - binary * 16:X}", $"B{0x1000000 - binary * 8:X}", DataType.Bool, 2);
            VerifyPair(check, family, "D10", "D489", DataType.Short, 1);
            VerifyPair(check, family, "D999998", "D999999", DataType.Short, 1);
            var text = new AddressDetails("D999540", DataType.String, 231);
            var result = PackerFactory.GetPacker(family)!.Pack(new Address([text]), 0, DataFormat.ABCD)!;
            check(result.AddressArray.Count == 1 && ReferenceEquals(result.AddressArray[0], text),
                $"{family} 文本单点扩为 462 字节批后下一帧会越界，保留原始 231 字读取");
        }
        VerifyPair(check, ProtocolFamily.Keyence, "EM899540", "EM899999", DataType.Short, 2);
        VerifyPair(check, ProtocolFamily.Keyence, "MR6204000", "MR6227000", DataType.Bool, 2);
        VerifyPair(check, ProtocolFamily.Keyence, "ZF16776266", "ZF16776741", DataType.Short, 2);
        VerifyPair(check, ProtocolFamily.Mitsubishi, "ZR16776266", "ZR16776741", DataType.Short, 2);
    }

    /// <summary>逆序输入两个有效点，检查默认上限下的分批数量、原始点名、类型以及每次拆批后的零偏移。</summary>
    /// <param name="check">接收断言和协议、地址信息的回调。</param>
    /// <param name="family">选择三菱或基恩士 MC 解释规则。</param>
    /// <param name="head">排序后首点的原始地址。</param>
    /// <param name="tail">排序后末点的原始地址。</param>
    /// <param name="type">两个点共同的标量类型，决定字批或位流批。</param>
    /// <param name="count">预期批数，两个合法点应全部保留为可解包的模型。</param>
    private static void VerifyPair(Action<bool, string> check, ProtocolFamily family, string head, string tail, DataType type, int count)
    {
        var source = new Address(new List<AddressDetails> { new(tail, type), new(head, type) });
        var batches = PackerFactory.GetPacker(family)!.Pack(source, 0, DataFormat.ABCD)!.AddressArray;
        check(batches.Count == count && batches.All(b => b.AddressDataType == DataType.ByteArray
                && b.AddressExtendParam is List<BytesModel> models && models.Count > 0 && models[0].StartBit == 0
                && models.All(m => m.DataType == type))
            && batches.SelectMany(b => (List<BytesModel>)b.AddressExtendParam!).Select(m => m.Address)
                .SequenceEqual(new[] { head, tail }),
            $"{family} {head} 到 {tail} 的每帧起始地址应可编码，预期 {count} 批，实际 {batches.Count} 批");
    }
}
