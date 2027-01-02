using Snet.Driver;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.Cimon;
using Snet.Driver.Profinet.Fuji;
using Snet.Driver.Profinet.GE;

namespace Snet.Core.Samples;

/// <summary>固定请求字段和独立内存值，核对 GE 内联区、Cimon 六字符地址及富士 CST 设备号，避免用同一个错误互相验证。</summary>
internal static class PackerGeCimonFujiDriverRegression
{
    /// <summary>仅调用驱动的组帧、解帧及模拟器内存接口，同时覆盖读写两侧和非法地址。</summary>
    /// <param name="check">记录每个场景的独立判定和中文诊断。</param>
    public static void Run(Action<bool, string> check)
    {
        VerifyGe(check);
        VerifyGeWriteLength(check);
        VerifyCimon(check);
        VerifyFuji(check);
    }

    /// <summary>独立构造 GE 的内联报文，区分业务零字节、填充、位首偏移和错误状态。</summary>
    /// <param name="check">逐项核对返回的有效载荷、地址和计数。</param>
    private static void VerifyGe(Action<bool, string> check)
    {
        using var client = new GeSRTPNet();
        byte[] reply = new byte[56];
        reply[0] = 3;
        reply[31] = 0xD4;
        byte[] data = [65, 0, 66, 0, 67, 0];
        data.CopyTo(reply, 44);
        foreach (var (area, code) in new[] { ("R", 8), ("aI", 10), ("Aq", 12) })
        {
            foreach (ushort bytes in new ushort[] { 2, 4, 6 })
            {
                var request = GeHelper.BuildReadCommand(area + "2", bytes, false);
                check(request.IsSuccess && request.Content[43] == code && request.Content[44] == 1
                    && BitConverter.ToUInt16(request.Content, 46) == bytes / 2
                    && client.UnpackResponseContent(request.Content, reply).Content.SequenceEqual(data[..bytes]),
                    $"GE {area} 只取 {bytes} 个业务字节，保留原始末尾零");
            }
            var write = GeHelper.BuildWriteCommand(area + "65536", new byte[] { 1, 2 });
            check(write.IsSuccess && write.Content[51] == code && write.Content[52..].SequenceEqual(new byte[] { 255, 255, 1, 0, 1, 2 }),
                $"GE {area} 末字写入以字为单位且保持数据不变");
        }
        using var odd = new GeOddProbe();
        foreach (ushort count in new ushort[] { 1, 3, 5, 7 })
        {
            byte[] expected = new byte[] { 17, 0, 51, 0, 85, 0, 119, 0 }[..count];
            var sync = odd.Read("R1", count);
            var asyncRead = odd.ReadAsync("aI1", count).GetAwaiter().GetResult();
            check(sync.IsSuccess && asyncRead.IsSuccess && sync.Content.SequenceEqual(expected)
                && asyncRead.Content.SequenceEqual(expected), $"GE {count} 字节请求向上对齐末字，内联或扩展响应只返回原长度");
        }
        var byteRead = GeHelper.BuildReadCommand("sA8", 3, false);
        var bitRead = GeHelper.BuildReadCommand("Sa8", 2, true);
        check(byteRead.IsSuccess && client.UnpackResponseContent(byteRead.Content, reply).Content is [65, 0, 66],
            "GE SA 字节区保持奇数字节长度");
        check(bitRead.IsSuccess && client.UnpackResponseContent(bitRead.Content, reply).Content is [65, 0],
            "GE SA8 起始位偏移 7，跨字节读取两位必须保留两个字节");
        check(!client.UnpackResponseContent(GeHelper.BuildReadCommand("R1", 8, false).Content, reply).IsSuccess,
            "GE 六字节内联区不能伪装成八字节响应");
        reply[42] = 3;
        check(!client.UnpackResponseContent(GeHelper.BuildReadCommand("R1", 2, false).Content, reply).IsSuccess,
            "GE 读取错误码优先于载荷裁定");
        foreach (string name in new[] { "R0", "R-1", "R65537", "AI65537", "SA65537" })
            check(!GeHelper.BuildReadCommand(name, 2, false).IsSuccess && !GeHelper.BuildWriteCommand(name, new byte[2]).IsSuccess,
                $"GE {name} 不得截断到其他地址");
        check(!GeHelper.BuildReadCommand("R65536", 4, false).IsSuccess && !GeHelper.BuildWriteCommand("R65536", new byte[4]).IsSuccess,
            "GE 末字读写不能越过最后一个字");
    }

    /// <summary>直接调用地址对象重载，对比声明数量、实际载荷和线上单位，重点检查末字及非对齐位的前导占位。</summary>
    /// <param name="check">记录每个正反例，防止仅检验字符串重载而遗漏可重用的地址对象。</param>
    private static void VerifyGeWriteLength(Action<bool, string> check)
    {
        using var server = new GeSRTPServer();
        check(server.Write("S1", new byte[] { 0xA5 }).IsSuccess && server.Write("T1", new byte[] { 0x5A }).IsSuccess
            && server.Read("S1", 1).Content is [0xA5] && server.Read("T1", 1).Content is [0x5A]
            && server.ReadBool("S1", 1).Content is [true] && server.ReadBool("T1", 1).Content is [false],
            "GE 模拟器 S 和 T 区的字节与位访问相互独立");
        check(server.Write("S1", new[] { false }).IsSuccess && server.Write("T1", new[] { true }).IsSuccess
            && server.Read("S1", 1).Content is [0xA4] && server.Read("T1", 1).Content is [0x5B],
            "GE 模拟器分区位写只影响对应字节的目标位");
        var max = GeHelper.BuildReadCommand("R1", 65534, false);
        check(max.IsSuccess && max.Content[46..48] is [0xFF, 0x7F]
            && !GeHelper.BuildReadCommand("R1", 65535, false).IsSuccess
            && GeHelper.BuildReadCommand("M1", 65535, false).IsSuccess,
            "GE 字区 65534 字节可表示，65535 补齐为 65536 后超出应答长度，字节区仍可读取 65535");
        var word = GeSRTPAddress.ParseFrom("R65536", 2, false).Content;
        var last = GeHelper.BuildWriteCommand(word, [0x12, 0x34]);
        check(last.IsSuccess && last.Content[54..] is [1, 0, 0x12, 0x34]
            && !GeHelper.BuildWriteCommand(word, new byte[4]).IsSuccess
            && !GeHelper.BuildWriteCommand(word, Array.Empty<byte>()).IsSuccess,
            "GE 末字声明一个字时只能写两个字节，不能少写或越界多写");
        var bytes = GeSRTPAddress.ParseFrom("M65534", 3, false).Content;
        var three = GeHelper.BuildWriteCommand(bytes, [1, 2, 3]);
        check(three.IsSuccess && three.Content[54..] is [3, 0, 1, 2, 3]
            && !GeHelper.BuildWriteCommand(bytes, new byte[2]).IsSuccess
            && !GeHelper.BuildWriteCommand(bytes, new byte[4]).IsSuccess,
            "GE 字节区声明三字节时只允许三字节载荷");
        foreach (string area in new[] { "I", "Q", "M", "T", "SA", "SB", "SC", "S", "G" })
        {
            var bits = GeSRTPAddress.ParseFrom(area + "8", 2, true).Content;
            var direct = GeHelper.BuildWriteCommand(bits, [0x80, 0x01]);
            var packed = GeHelper.BuildWriteCommand(area + "8", new[] { true, true });
            check(direct.IsSuccess && packed.IsSuccess && direct.Content[54..] is [2, 0, 0x80, 0x01]
                && direct.Content.SequenceEqual(packed.Content)
                && !GeHelper.BuildWriteCommand(bits, new byte[1]).IsSuccess
                && !GeHelper.BuildWriteCommand(bits, new byte[3]).IsSuccess,
                $"GE {area}8 保留七位前导占位和两个业务位，写入必须恰好跨两个字节");
        }
    }

    /// <summary>核对 Cimon 单点的大小写、六位地址宽度及独立模拟器读写。</summary>
    /// <param name="check">逐项记录帧和模拟器返回结果。</param>
    private static void VerifyCimon(Action<bool, string> check)
    {
        using var client = new CimonProbe();
        using var server = new CimonServer();
        client.VerifyLengths(check);
        foreach (char code in "YMLKFTCDSX")
        {
            string name = char.ToLowerInvariant(code) + "24";
            check(client.Valid(name, code), $"Cimon {name} 读写命令采用规范设备码和六位地址");
            check(server.Write(name, new byte[] { 21, 42 }).IsSuccess && server.Read(code + "24", 1).Content is [21, 42]
                && server.Write(code + "24", new byte[] { 51, 72 }).IsSuccess && server.Read(name, 1).Content is [51, 72],
                $"Cimon {name} 模拟器大小写对应同一物理字");
        }
        check(client.Valid("d00000024", 'D') && client.Invalid("D1000000"), "Cimon 过长前导零可规范化，七位有效数字不能挤占长度字段");
    }

    /// <summary>验证富士普通区和带组号 W 区的大小写、读写命令地址与模拟内存。</summary>
    /// <param name="check">接收独立区码及地址字段的核对结果。</param>
    private static void VerifyFuji(Action<bool, string> check)
    {
        using var server = new FujiCommandSettingTypeServer { EnableWrite = true };
        foreach (var (area, code) in new[] { ("a", 4), ("s", 8), ("bD", 14), ("wL", 20), ("w9.", 9), ("w21.", 21) })
        {
            string name = area + "258";
            var read = FujiCommandSettingType.BuildReadCommand(name, 2);
            var write = FujiCommandSettingType.BuildWriteCommand(name, [19, 33]);
            check(read.IsSuccess && read.Content[3] == code && read.Content[5..] is [2, 1, 2, 0]
                && write.IsSuccess && write.Content[3] == code && write.Content[5] == 2 && write.Content[6] == 1
                && write.Content[9..] is [19, 33], $"富士 {name} 读写设备码和小端地址");
            check(server.Write(name, new byte[] { 19, 33 }).IsSuccess && server.Read(name.ToUpperInvariant(), 2).Content is [19, 33],
                $"富士 {name} 反向写入可从大写地址取回");
        }
        foreach (var (spelling, canonical) in new[] { ("M1996 ", "M1996"), ("D+455", "D455"), ("S +3743 ", "S3743"),
            ("K002358 ", "K2358"), ("A1624 ", "A1624"), ("F2085 ", "F2085"), ("W9.+258 ", "W9.258") })
        {
            var read = FujiCommandSettingType.BuildReadCommand(spelling, 2);
            var write = FujiCommandSettingType.BuildWriteCommand(spelling, [19, 33]);
            check(read.IsSuccess && write.IsSuccess
                && read.Content.SequenceEqual(FujiCommandSettingType.BuildReadCommand(canonical, 2).Content)
                && write.Content.SequenceEqual(FujiCommandSettingType.BuildWriteCommand(canonical, [19, 33]).Content),
                $"富士 {spelling} 保留数字两侧空白、正号及前导零的原生读写语法");
        }
        check(!FujiCommandSettingType.BuildReadCommand("S65536", 1).IsSuccess
            && !FujiCommandSettingType.BuildWriteCommand("D-1", [1, 2]).IsSuccess, "富士 CST 地址越界不能截断");
    }

    /// <summary>拦截 GE 传输，仅用独立构造的完整字应答执行生产组帧及响应解析。</summary>
    private sealed class GeOddProbe : GeSRTPNet
    {
        /// <summary>根据线上字数选择固定内联区或八字节外置区，低字节始终非零，避免缺字被填充掩盖。</summary>
        /// <param name="send">驱动生成的内存读取请求。</param>
        /// <returns>经真实驱动解出的原始响应。</returns>
        public override OResult<byte[]> ReadFromCoreServer(byte[] send)
        {
            int bytes = BitConverter.ToUInt16(send, 46) * 2;
            var reply = new byte[bytes <= 6 ? 56 : 56 + bytes];
            reply[0] = 3;
            reply[31] = (byte)(bytes <= 6 ? 0xD4 : 0x94);
            if (bytes > 6) reply[4] = (byte)bytes;
            new byte[] { 17, 0, 51, 0, 85, 0, 119, 0 }[..bytes].CopyTo(reply, bytes <= 6 ? 44 : 56);
            return UnpackResponseContent(send, reply);
        }

        /// <summary>对异步原始传输提供同一确定性报文，不创建套接字或工作线程。</summary>
        /// <param name="send">异步读取驱动实际生成的请求。</param>
        /// <returns>已完成的解帧任务。</returns>
        public override Task<OResult<byte[]>> ReadFromCoreServerAsync(byte[] send) => Task.FromResult(ReadFromCoreServer(send));
    }

    /// <summary>仅暴露 Cimon 的生产组帧路径，不打开套接字。</summary>
    private sealed class CimonProbe : CimonHmiProtocol
    {
        /// <summary>分别验证字读、位读、字节写及位写的最大帧，计入读响应 9 字节及写请求 10 字节开销。</summary>
        /// <param name="check">接收每种命令的临界请求和超限一单位时的拒绝结果。</param>
        internal void VerifyLengths(Action<bool, string> check)
        {
            check(BuildDeviceReadCommand("D0", 32763, false).IsSuccess && !BuildDeviceReadCommand("D0", 32764, false).IsSuccess,
                "Cimon 读字响应数据长度等于 9 加字数乘 2，不能超过 65535");
            check(BuildDeviceReadCommand("X00", 65526, true).IsSuccess && !BuildDeviceReadCommand("X00", 65527, true).IsSuccess,
                "Cimon 读位响应按每位一字节计算，最多 65526 位");
            var words = BuildDeviceWriteCommand("D0", new byte[65525]);
            check(words.IsSuccess && words.Content[12..14] is [255, 255] && !BuildDeviceWriteCommand("D0", new byte[65526]).IsSuccess,
                "Cimon 写入 65525 字节时长度字段为 FFFF，多一个字节不得回绕");
            var bits = BuildDeviceWriteCommand("X00", new bool[65525]);
            check(bits.IsSuccess && bits.Content[12..14] is [255, 255] && !BuildDeviceWriteCommand("X00", new bool[65526]).IsSuccess,
                "Cimon 位写必须给地址和数量字段预留十字节");
        }

        /// <summary>比较读写帧中的设备代码、固定六字符地址和写入载荷位置。</summary>
        /// <param name="address">要验证的原点名。</param>
        /// <param name="expected">驱动应发送的大写 ASCII 区码。</param>
        /// <returns>读写帧均与预置字节相符时返回真。</returns>
        internal bool Valid(string address, char expected)
        {
            var read = BuildDeviceReadCommand(address, 1, false);
            var write = BuildDeviceWriteCommand(address, new byte[] { 21, 42 });
            return read.IsSuccess && write.IsSuccess && read.Content.Single()[13] == expected && write.Content[14] == expected
                && read.Content.Single().AsSpan(15, 6).SequenceEqual("000024"u8) && write.Content.AsSpan(16, 6).SequenceEqual("000024"u8)
                && write.Content[24..26] is [21, 42];
        }

        /// <summary>检查驱动是否在下发前拒绝会挤占后续字段的地址。</summary>
        /// <param name="address">位数超出协议字段的点名。</param>
        /// <returns>读和写都拒绝时返回真。</returns>
        internal bool Invalid(string address) => !BuildDeviceReadCommand(address, 1, false).IsSuccess
            && !BuildDeviceWriteCommand(address, new byte[2]).IsSuccess;
    }
}
