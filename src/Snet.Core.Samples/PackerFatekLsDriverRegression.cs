using Snet.Driver.Profinet.FATEK;
using Snet.Driver.Profinet.FATEK.Helper;
using Snet.Driver.Profinet.LSIS;
using Snet.Driver.Profinet.LSIS.Helper;
using System.Reflection;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>使用独立的模拟器内存和非对称原始字检查永宏及 LS 单读、合读和反向写入，不打开网络及串口。</summary>
internal static class PackerFatekLsDriverRegression
{
    /// <summary>检查永宏六类接点和四类寄存器，再逐区验证 LS 的 Cnet 串行命令及 FastEnet 地址。</summary>
    /// <param name="check">记录单项成败和原始地址，不因首个不符而跳过其余区域。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new FatekProbe { EnableWrite = true };
        foreach (char area in "XYMSTC")
        {
            // 非字节对齐，首位和第九位相反。若误交换字节或将位起点除以 16，此断言必然失败。
            var bits = new bool[18];
            bits[0] = bits[1] = bits[16] = bits[17] = true;
            server.Write($"{area}6", bits);
            string point = $"{area}7";
            var read = FatekProgramHelper.BuildReadWordCommand(1, point, 1).Content.Single();
            check(server.Body(read) == "08001", $"永宏 {area} 从接点 7 开始的 46W 字应为 8001");
            var write = FatekProgramHelper.BuildWriteByteCommand(1, point, new byte[] { 0x02, 0x01 });
            var expected = new bool[18];
            expected[0] = expected[2] = expected[9] = expected[17] = true;
            check(server.Body(write.Content) == "0" && server.ReadBool($"{area}6", 18).Content.SequenceEqual(expected),
                $"永宏 {area} 的 47W 按位写入 0102，前后相邻接点不变");
            server.Write($"{area}1031", new[] { true });
            var frames = FatekProgramHelper.BuildReadWordCommand(1, point, 65).Content;
            check(frames.Count == 2 && server.Body(frames[1]) == "00001", $"永宏 {area} 第二帧从第 1031 位开始");
        }
        foreach (string area in new[] { "D", "R", "RT", "RC" })
        {
            string point = area + "3";
            check(server.Write(point, new byte[] { 0x34, 0x12 }).IsSuccess &&
                server.Body(FatekProgramHelper.BuildReadWordCommand(1, point, 1).Content.Single()) == "01234",
                $"永宏 {point} 内存小端字在 ASCII 报文中应为 1234");
            check(server.Body(FatekProgramHelper.BuildWriteByteCommand(1, point, new byte[] { 0x78, 0x56 }).Content) == "0" &&
                server.Read(point, 1).Content is [0x78, 0x56], $"永宏 {point} 的 47 命令须写入正确的字序和区域");
        }
        var pair = FatekProgramHelper.BuildWriteByteCommand(1, "D330", new byte[] { 0x02, 0x81 });
        check(pair.IsSuccess && server.Body(pair.Content) == "0" && server.Read("D330", 1).Content is [0x02, 0x81],
            "永宏 47 支持完整的非对称字");
        check(!FatekProgramHelper.BuildWriteByteCommand(1, "D330", new byte[] { 1, 2, 3 }).IsSuccess,
            "永宏 47 不允许奇数个字节形成不完整的字");
        VerifyLs(check);
    }

    /// <summary>在接点与内存字节之间双向核对 LS 八个扩展区，重放小写和混合大小写的连续访问。</summary>
    /// <param name="check">逐区接收报文、物理内存和越界检查的断言。</param>
    private static void VerifyLs(Action<bool, string> check)
    {
        using var ls = new LSisServer { EnableWrite = true };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var read = typeof(LSisServer).GetMethod("ReadSerialByCommand", flags)!.CreateDelegate<Func<byte[], byte[]>>(ls);
        var write = typeof(LSisServer).GetMethod("WriteSerialByMessage", flags)!.CreateDelegate<Func<byte[], byte[]>>(ls);
        // 独立构造连续读写报文。K 区末字节再读写两字节必须得到协议错误，不能仅写入首字节。
        var fastRead = typeof(LSisServer).GetMethod("ReadByCommand", flags)!.CreateDelegate<Func<byte[], byte[]>>(ls);
        var fastWrite = typeof(LSisServer).GetMethod("WriteByMessage", flags)!.CreateDelegate<Func<byte[], byte[]>>(ls);
        var frame = new byte[42];
        frame[20] = 84;
        frame[22] = 20;
        frame[26] = 1;
        frame[28] = 8;
        Encoding.ASCII.GetBytes("%KB65535").CopyTo(frame, 30);
        frame[38] = 2;
        // 旧模拟器没有 K 区，直接读取会抛空引用。确认区域已初始化后才检查错误响应。
        bool initialized = ls.Write("KB65535", new byte[] { 0x81 }).IsSuccess;
        check(initialized && fastRead(frame[..40]) is { Length: 30 } failed && failed[26] == 1 && failed[28] == 8,
            "LS FastEnet 越界读须返回设备区访问错误");
        frame[20] = 88;
        check(initialized && fastWrite(frame)[26] == 1 && ls.Read("KB65535", 1).Content is [0x81],
            "LS FastEnet 越界写须报告失败且原字节保持不变");
        byte[] tail = new byte[byte.MaxValue];
        tail[0] = 0x21;
        tail[^1] = 0x43;
        var full = LSCnetHelper.BuildWriteByteCommand(1, "MB0", tail);
        check(full.IsSuccess && write(full.Content)[0] == 6 && ls.Read("MB0", 255).Content.SequenceEqual(tail),
            "LS Cnet 单帧 SB 可完整传递 FF 个字节");
        check(!LSCnetHelper.BuildWriteByteCommand(1, "MB0", new byte[256]).IsSuccess,
            "LS Cnet 单帧 SB 不得将 256 字节截成长度 00");
        var inconsistent = LSCnetHelper.BuildWriteByteCommand(1, "MB0", new byte[] { 0xFF, 0xFF }).Content;
        // %MB0 占四字符，数据长度字段在下标 12、13。只修改长度并重算 BCC，只验证载荷长度检查。
        inconsistent[13] = (byte)'1';
        string bcc = (inconsistent.Take(inconsistent.Length - 2).Sum(b => b) & 255).ToString("X2");
        inconsistent[^2] = (byte)bcc[0];
        inconsistent[^1] = (byte)bcc[1];
        check(write(inconsistent)[0] == 21 && ls.Read("MB0", 1).Content is [0x21],
            "LS Cnet 实际写入两字节却声明一字节时，模拟器须拒绝整帧且不修改首字节");
        byte marker = 0;
        foreach (char area in "FCNKRSLZ")
        {
            string name = $"{area}B48";
            var input = LSCnetHelper.BuildReadByteCommand(1, $"{area}24", 2).Content.Single();
            check(ls.Write(name, new byte[] { 0x08, 0x45 }).IsSuccess &&
                LSCnetHelper.UnpackResponseContent(input, read(input)).Content is [0x08, 0x45],
                $"LS {area}24 对应字节 48，串行 SB 应读到非零独立样本");
            var output = LSCnetHelper.BuildWriteByteCommand(1, name, new byte[] { ++marker, 0x20 }).Content;
            check(write(output)[0] == 6 && ls.ReadBool($"{area}X24D", 1).Content is [true],
                $"LS {area} 的串行 SB 写入必须与第 24 字第 13 位一致");
            check(ls.Write($"{area}B65535", new byte[] { 0x56 }).IsSuccess &&
                ls.Read($"{area}B65535", 1).Content is [0x56] && !ls.Write($"{area}B65535", new byte[] { 1, 2 }).IsSuccess,
                $"LS {area} 模拟区最后一字节可写但不能部分覆盖越界请求");
        }
        marker = 0;
        foreach (char area in "FCNKRSLZ")
            check(ls.Read($"{area}B48", 1).Content is [var first] && first == ++marker, $"LS {area} 缓冲必须独立");
        var lower = LSCnetHelper.BuildReadByteCommand(1, "md89", 2);
        check(lower.IsSuccess && Encoding.ASCII.GetString(lower.Content.Single()).Contains("%MB356"),
            "LS Cnet 小写 md89 与 MD89 应定位同一个双字");
        check(LSFastEnet.AnalysisAddress("pB446").Content == "%PB446" &&
            LSFastEnet.AnalysisAddress("db4909", true).Content == "%DB4909" &&
            LSFastEnet.GetDataTypeToAddress("db4909").Content == "Continuous", "LS FastEnet 混合大小写读写保持字节连续访问");
        check(LSCnetHelper.AnalysisAddress("k24.3", true).Content == "%KX243", "LS Cnet 位写只能追加一次位后缀");
    }

    /// <summary>仅暴露内存命令处理入口，确保读写采用驱动编码的实际 46、47 帧。</summary>
    private sealed class FatekProbe : FatekProgramServer
    {
        /// <summary>取状态和原始十六进制载荷，不调用驱动解码器，以免相反的字节序错误相互抵消。</summary>
        /// <param name="request">带站号和校验的完整永宏请求帧。</param>
        /// <returns>状态字符及其后载荷，排除校验和结束标记。</returns>
        public string Body(byte[] request)
        {
            var response = ReadFromCoreServer(null!, request).Content;
            return Encoding.ASCII.GetString(response, 5, response.Length - 8);
        }
    }
}
