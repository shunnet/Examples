using Snet.Core.packer;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.Melsec;
using Snet.Driver.Profinet.Melsec.Helper;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>交叉检查 MC ASCII 请求中的地址进制与内存实值，避免同一种错误同时出现在收发两端时互相抵消。</summary>
internal static class PackerMcAddressRegression
{
    /// <summary>核对三菱与基恩士的 L 区单点、合批及写入地址，再检查 DY 大小写和已有短写的进制规则。</summary>
    /// <param name="check">样例入口的断言回调，逐项记录地址、命令类型和实际应访问的区域。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new AsciiServer { EnableWrite = true };
        check(server.Write("L10", new[] { true }).IsSuccess, "通过内存接口只置位 L10，L16 保持为假");
        foreach (var family in new[] { ProtocolFamily.Mitsubishi, ProtocolFamily.Keyence })
        {
            string prefix = family == ProtocolFamily.Mitsubishi ? "L" : "LR";
            var point = new AddressDetails(prefix + "10", DataType.Bool);
            var pair = new Address(new List<AddressDetails> { point, new(prefix + "11", DataType.Bool) });
            var batch = PackerFactory.GetPacker(family)!.Pack(pair, 0, DataFormat.ABCD)!.AddressArray.Single();
            check(server.ReadAscii(family, point.AddressName, 1, true) is [1],
                $"{family} ASCII {point.AddressName} 单点必须访问十进制 L10");
            check(batch.AddressDataType == DataType.ByteArray && batch.Length == 1 &&
                server.ReadAscii(family, batch.AddressName, batch.Length, false) is [1, 0],
                $"{family} ASCII {point.AddressName} 合批字读应从 L10 开始，首位为真、相邻位为假");
        }

        // 用内存接口反向校验写入落点，不能只读回刚才写入的同一条 ASCII 地址。
        var bit = McAddressData.ParseMelsecFrom("L20", 1, true).Content;
        check(server.WriteAscii(McAsciiHelper.BuildAsciiWriteBitCoreCommand(bit, new[] { true })) &&
            server.ReadBool("L20", 1).Content is [true] && server.ReadBool("L32", 1).Content is [false],
            "MC ASCII L20 位写应落在十进制 20，不能改写 L32");
        var word = McAddressData.ParseMelsecFrom("L40", 1, false).Content;
        check(server.WriteAscii(McAsciiHelper.BuildAsciiWriteWordCoreCommand(word, new byte[] { 1, 0 })) &&
            server.ReadBool("L40", 1).Content is [true] && server.ReadBool("L64", 1).Content is [false],
            "MC ASCII L40 字写应落在十进制 40，不能改写 L64");

        foreach (var name in new[] { "X10", "Y10", "B10" })
            check(server.Write(name, new[] { true }).IsSuccess &&
                server.ReadAscii(ProtocolFamily.Mitsubishi, name, 1, true) is [1],
                $"MC ASCII {name} 继续按十六进制访问位号 16");
        foreach (var name in new[] { "W10", "ZR16" })
            check(server.Write(name, new byte[] { 17, 34 }).IsSuccess &&
                server.ReadAscii(ProtocolFamily.Mitsubishi, name, 1, false) is [17, 34],
                $"MC ASCII {name} 的线上六位地址 000010 仍对应字号 16");

        foreach (string prefix in new[] { "DY", "dy", "Dy", "dY", "ds", "Ds" })
        {
            var hex = McAddressData.ParseMelsecFrom(prefix + "1A", 1, true);
            var octal = McAddressData.ParseMelsecFrom(prefix + "010", 1, false);
            check(hex.IsSuccess && hex.Content.McDataType == MelsecMcDataType.DY && hex.Content.AddressStart == 26 &&
                octal.IsSuccess && octal.Content.McDataType == MelsecMcDataType.DY && octal.Content.AddressStart == 8,
                $"MC {prefix} 保留 DY 设备码，普通地址按十六进制、前导零地址按八进制解析");
        }
    }

    /// <summary>仅在内存中执行真实的 ASCII 核心报文，不启动监听端口或连接外部设备。</summary>
    private sealed class AsciiServer() : MelsecMcServer(false)
    {
        /// <summary>按厂商语法构造读帧，验证服务端状态，再用驱动自身的解码器提取位或字数据。</summary>
        /// <param name="family">选择三菱 L 或基恩士 LR 等设备地址解析规则。</param>
        /// <param name="name">单点原名或组包器输出的批首地址。</param>
        /// <param name="length">请求的位数或字数，与实际消费端一致。</param>
        /// <param name="bit">为真时读取独立位，否则读取连续字。</param>
        /// <returns>解码后的有效载荷，解析失败或服务端返回错误时给出空数组使断言失败。</returns>
        public byte[] ReadAscii(ProtocolFamily family, string name, ushort length, bool bit)
        {
            var address = family == ProtocolFamily.Keyence
                ? McAddressData.ParseKeyenceFrom(name, length, bit)
                : McAddressData.ParseMelsecFrom(name, length, bit);
            if (!address.IsSuccess) return [];
            byte[] reply = ReadFromMcAsciiCore(McAsciiHelper.BuildAsciiReadMcCoreCommand(address.Content, bit));
            return McAsciiHelper.CheckResponseContent(reply).IsSuccess
                ? McAsciiHelper.ExtractActualDataHelper(reply[22..], bit) : [];
        }

        /// <summary>把原生位写或字写命令交给服务端，按 MC 响应状态判断接收是否成功。</summary>
        /// <param name="command">驱动已编码的 ASCII 写入核心报文，不包含网络层头部。</param>
        /// <returns>仅在服务端确认命令成功时返回真，实际存储位置另由内存接口独立核对。</returns>
        public bool WriteAscii(byte[] command) =>
            McAsciiHelper.CheckResponseContent(ReadFromMcAsciiCore(command)).IsSuccess;
    }
}
