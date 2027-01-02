using System.Text;
using Snet.Driver.Profinet.Melsec;
using Snet.Driver.Profinet.Melsec.Helper;
using Snet.Driver.Profinet.Panasonic;

namespace Snet.Core.Samples;

/// <summary>以独立的命令正文与内存哨兵交叉验证 FX Links 和 MEWTOCOL，不依赖网络、物理设备或回环字节补偿。</summary>
internal static class PackerFxPanasonicDriverRegression
{
    /// <summary>逐项核实单点、跨字、反向写入及长地址，调用结束释放两个内存模拟器。</summary>
    /// <param name="check">正式样例入口提供的断言，每项失败均须进入最终统计。</param>
    internal static void Run(Action<bool, string> check)
    {
        VerifyFx(check);
        VerifyPanasonic(check);
    }

    /// <summary>将客户端逐字高位在先的 ASCII 命令与模拟器低字节在先的物理内存分开校验。</summary>
    /// <param name="check">分别记录读、写、分帧和原生位地址的结果。</param>
    private static void VerifyFx(Action<bool, string> check)
    {
        using var server = new FxServer { SumCheck = false };
        using var client = new MelsecFxLinksOverTcp();
        foreach (string name in new[] { "M0100", "S020002", "X0010", "Y0070", "D0123", "R010001" })
        {
            string prefix = name.Length == 7 ? "Q" : "W";
            check(server.Write(name, new byte[] { 1, 0, 0x34, 0x12 }).IsSuccess
                && server.Exchange(prefix + "R0" + name + "02") == "00011234", $"FX {name} 两个字分开按高位在先返回");
            check(server.Exchange(prefix + "W0" + name + "028000ABCD") == "ACK"
                && server.Read(name, 2).Content is [0, 0x80, 0xCD, 0xAB], $"FX {name} 两字写入正确字节和顺序");
        }

        server.Write("S200", new[] { false });
        server.Write("S20002", new[] { true });
        check(server.Exchange("BR0S02000201") == "1" && server.Exchange("BR0S02000101") == "0",
            "FX 长地址 BR 不能将 S20002 截为 S200 或混入数量字段");
        check(server.Exchange("BW0S020002010") == "ACK" && !server.ReadBool("S20002", 1).Content[0],
            "FX 长地址 BW 仅改写指定点");
        check(!MelsecFxLinksHelper.BuildWriteBoolCommand(client, "S20003", [true]).IsSuccess,
            "FX 长地址 BW 与短地址 S200 三位写入的报文完全相同，驱动须拒绝误写");
        var shortWrite = MelsecFxLinksHelper.BuildWriteBoolCommand(client, "S200", [false, true, true]);
        check(shortWrite.IsSuccess && server.Exchange(Encoding.ASCII.GetString(shortWrite.Content)[4..]) == "ACK"
            && server.ReadBool("S200", 3).Content is [false, true, true], "FX 短地址 BW 保留原有三位写入语义");
        var values = new bool[256];
        values[255] = true;
        var command = MelsecFxLinksHelper.BuildWriteBoolCommand(client, "M1000", values);
        check(command.IsSuccess && command.Content.Length == 270 && Encoding.ASCII.GetString(command.Content, 12, 2) == "00"
            && server.Exchange(Encoding.ASCII.GetString(command.Content)[4..]) == "ACK"
            && server.ReadBool("M1255", 1).Content[0], "FX BW 256 点使用两位数量 00，末位可写");
        foreach (string station in new[] { "1", "01" })
        {
            byte[] frame = MelsecFxLinksHelper.BuildReadCommand(client, $"s={station};M1255", 1, true).Content.Single();
            check(Encoding.ASCII.GetString(frame).StartsWith("01FFBR", StringComparison.Ordinal)
                && !server.Accepts(frame), $"FX 显式站号 {station} 不可被默认的零号站接受");
            server.Station = 1;
            check(server.Accepts(frame), $"FX 一号站接受相同数值的站号 {station}");
            server.Station = 0;
        }
        var frames = MelsecFxLinksHelper.BuildReadCommand(client, "M100", 65, false).Content;
        check(frames.Count == 2 && Encoding.ASCII.GetString(frames[1]) == "00FFWR0M112401",
            "FX 位区下一帧应推进 64 字即 1024 位");
        var octal = MelsecFxLinksHelper.BuildReadCommand(client, "X6000", 65, false).Content;
        check(octal.Count == 2 && Encoding.ASCII.GetString(octal[1]) == "00FFQR0X01000001",
            "FX 八进制位区跨帧从 X6000 推进到 X10000，必须升级到六位 QR");
        var request = MelsecFxLinksHelper.BuildWriteByteCommand(client, "Y10000", new byte[] { 1, 0 });
        check(Encoding.ASCII.GetString(request.Content) == "00FFQW0Y010000010001"
            && server.Exchange(Encoding.ASCII.GetString(request.Content)[4..]) == "ACK"
            && server.ReadBool("Y10000", 1).Content[0] && !server.ReadBool("Y1000", 1).Content[0],
            "FX 八进制五位地址使用六位 QW，不能把第五位误作数量字段");
        check(!MelsecFxLinksHelper.BuildWriteByteCommand(client, "D50", new byte[512]).IsSuccess
            && !MelsecFxLinksHelper.BuildWriteByteCommand(client, "D50", new byte[3]).IsSuccess,
            "FX WW 数量不能超过两位十六进制或丢弃半字");
        var last = MelsecFxLinksHelper.BuildWriteByteCommand(client, "D50", new byte[510]);
        check(last.IsSuccess && Encoding.ASCII.GetString(last.Content, 12, 2) == "FF"
            && server.Exchange(Encoding.ASCII.GetString(last.Content)[4..]) == "ACK", "FX 两位字数 FF 仍可编码并完整写入");
        server.Write("D50", new byte[] { 0x12, 0x34 });
        check(server.Exchange("WW0D00500100010002") == "NAK" && server.Read("D50", 1).Content is [0x12, 0x34],
            "FX 声明一字却携带两字的写帧应整帧拒绝");
        var ordinary = MelsecFxLinksHelper.BuildReadCommand(client, "D100", 65, false).Content;
        check(Encoding.ASCII.GetString(ordinary[1]) == "00FFWR0D016401", "FX 字区下一帧仅推进 64 字");
    }

    /// <summary>用相反状态标记截断前后可能访问的触点，再检查单点、多点读写及混合大小写的字设备解析。</summary>
    /// <param name="check">每个地址单独核对真实落点及相邻位保持情况。</param>
    private static void VerifyPanasonic(Action<bool, string> check)
    {
        using var server = new PanasonicMewtocolServer();
        foreach (string area in new[] { "L", "X", "Y", "R" })
        {
            string low = area + "160.7", high = area + "1607.0";
            server.Write(low, new[] { false });
            server.Write(high, new[] { true });
            check(server.ReadFromCommand(PanasonicHelper.BuildReadOneCoil(1, high).Content) == "$RC1"
                && server.ReadFromCommand(PanasonicHelper.BuildReadOneCoil(1, low).Content) == "$RC0",
                $"松下 {high} 与 {low} 单点读不可互相串位");
            check(server.ReadFromCommand(PanasonicHelper.BuildWriteOneCoil(1, high, false).Content) == "$WC"
                && !server.ReadBool(high, 1).Content[0] && !server.ReadBool(low, 1).Content[0],
                $"松下 {high} 单点写应按实际字号宽度读取值");
        }

        check(!PanasonicHelper.BuildReadCommand(1, "R9999.0", 2, false).IsSuccess
            && !PanasonicHelper.BuildReadCommand(1, "X9999.F", 2, true).IsSuccess
            && !PanasonicHelper.BuildWriteCommand(1, "R9999.0", new byte[4]).IsSuccess
            && !PanasonicHelper.BuildWriteCommand(1, "R11111.0", new byte[2]).IsSuccess,
            "松下字读、位读和字写都必须在四位字号上限内完成");
        var end = PanasonicHelper.BuildWriteCommand(1, "R9999.0", [1, 0]);
        check(end.IsSuccess && server.ReadFromCommand(end.Content) == "$WC"
            && server.ReadFromCommand(PanasonicHelper.BuildReadCommand(1, "R9999.0", 1, false).Content.Single()) == "$RC0100",
            "松下 R9999 末字仍可完整读写");
        server.Write("R1111.0", new byte[] { 0x55, 0x33 });
        check(server.ReadFromCommand(PanasonicHelper.PackPanasonicCommand(1, "#WCCR11111111110000", false).Content).StartsWith('!')
            && server.Read("R1111.0", 1).Content is [0x55, 0x33]
            && server.ReadFromCommand(PanasonicHelper.PackPanasonicCommand(1, "#RCCR1111111111", false).Content).StartsWith('!'),
            "松下模拟器拒绝超宽 RCC 和 WCC，低地址不应被误写");
        check(!PanasonicHelper.BuildReadCommand(1, "D99999", 2, false).IsSuccess
            && !PanasonicHelper.BuildWriteCommand(1, "D99999", new byte[4]).IsSuccess,
            "松下五位字区末尾同样不能跨出报文地址字段");
        string[] names = ["R999.F", "X1000.0", "L9999.F", "Y2.C"];
        var write = PanasonicHelper.BuildWriteCoils(1, names, [true, true, true, false]).Content.Single();
        check(server.ReadFromCommand(write) == "$WC" && names.Select(n => server.ReadBool(n, 1).Content[0])
            .SequenceEqual(new[] { true, true, true, false }), "松下 WCP 三位与四位字号混合，写入不得错位");
        check(server.ReadFromCommand(PanasonicHelper.BuildReadCoils(1, names).Content.Single()) == "$RC1110",
            "松下 RCP 逐项按真实字段长度读回，包括 9999.F 末位");
        check(server.ReadFromCommand(Encoding.ASCII.GetBytes("%01#WCP2R999F0X10000Z")).StartsWith('!')
            && server.ReadBool("R999.F", 1).Content[0], "松下 WCP 后项写值无效时不得部分写入");
        foreach (string name in new[] { "lD844", "Ld844", "Ld0" })
        {
            var parsed = PanasonicHelper.AnalysisAddress(name);
            check(parsed.IsSuccess && parsed.Content1 == "LD" && parsed.Content2 == int.Parse(name[2..]),
                $"松下 {name} 必须优先识别完整的 LD 字区");
        }
    }

    /// <summary>在内存中调用与网络相同的 FX Links 帧入口，固定站号为零，不使用测试端自动交换。</summary>
    private sealed class FxServer : MelsecFxLinksServer
    {
        /// <summary>保留驱动生成的实际站号，仅追加格式一的 ENQ，验证服务端分站处理。</summary>
        /// <param name="frame">从站号开始、不含 ENQ 和校验和的驱动指令。</param>
        /// <returns>仅当服务端返回有效读应答时为真。</returns>
        internal bool Accepts(byte[] frame)
        {
            var reply = ReadFromCoreServer(null!, [5, ..frame]);
            return reply.IsSuccess && reply.Content is [2, ..];
        }

        /// <summary>发送不带和校验的格式一命令，直接截取 STX 帧正文，单独标识写应答及失败。</summary>
        /// <param name="core">包含命令、等待时间、设备、数量和可选数据的原始 ASCII 字符串。</param>
        /// <returns>成功读取的正文、写完成标记或原始错误说明。</returns>
        internal string Exchange(string core)
        {
            var reply = ReadFromCoreServer(null!, Encoding.ASCII.GetBytes("\u000500FF" + core));
            if (!reply.IsSuccess || reply.Content.Length == 0) return "ERR";
            if (reply.Content[0] == 6) return "ACK";
            return reply.Content[0] == 2 ? Encoding.ASCII.GetString(reply.Content[5..^1]) : "NAK";
        }
    }
}
