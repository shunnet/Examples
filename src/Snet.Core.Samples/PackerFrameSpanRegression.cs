using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver;
using Snet.Driver.ModBus;
using Snet.Driver.Profinet.Cimon.Helper;
using Snet.Driver.Profinet.FATEK.Helper;
using Snet.Driver.Profinet.Vigor.Helper;
using Snet.Driver.Profinet.XINJE;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>按消费层原样传入批长度，验证多帧读取的后续起点及固定宽度地址，不打开网络或串口。</summary>
internal static class PackerFrameSpanRegression
{
    /// <summary>覆盖恰好一帧、刚超一帧、仍可安全分帧三个场景，并核对 CIMON 实际命令的固定字段。</summary>
    /// <param name="check">样例入口的断言回调，记录具体协议、输入地址及各项校验结果。</param>
    public static void Run(Action<bool, string> check)
    {
        foreach (var (first, last, type, count) in new[]
        {
            ("RT9960", "RT9991", DataType.Short, 1), ("rt9960", "RT9992", DataType.Short, 2),
            ("RC9935", "RC9967", DataType.Short, 1), ("RC9936", "RC9968", DataType.Short, 2),
            ("M9400", "M9911", DataType.Bool, 1), ("M9400", "M9912", DataType.Bool, 2),
            ("X8975", "X9487", DataType.Bool, 1), ("X8976", "X9488", DataType.Bool, 2),
            ("D9960", "D9992", DataType.Short, 1)
        })
        {
            var batches = PackPair(ProtocolFamily.Fatek, first, last, type);
            check(batches.Count == count && batches.All(b => b.AddressDataType == DataType.ByteArray
                && FatekProgramHelper.BuildReadWordCommand(1, b.AddressName, b.Length).Content.All(frame => frame.Length == 16)),
                $"永宏 {first}/{last} 按实际 46/46W 分帧步进检查每帧地址字段，预期 {count} 批");
        }

        foreach (var (first, last, count) in new[]
        {
            ("D1008960", "SD999991", 1), ("D1008960", "SD999992", 2),
            ("R999935", "R999967", 1), ("R999936", "R999968", 2),
            ("C999967", "C999975", 1), ("c999968", "C999976", 2)
        })
        {
            var batches = PackPair(ProtocolFamily.Vigor, first, last, DataType.Short);
            check(batches.Count == count && batches.All(b => b.AddressDataType == DataType.ByteArray
                && VigorVsHelper.BuildReadCommand(1, b.AddressName, b.Length, false).IsSuccess),
                $"丰炜 {first}/{last} 映射后各帧起点均须可用六位 BCD 表示，预期 {count} 批");
        }

        foreach (var (series, first, last, count) in new[]
        {
            // 单帧和两帧都要检查末字。相同跨度向后平移一个寄存器，帧首仍可编码，帧尾已越界。
            (XinJESeries.XC, "D57148", "D57149", 1), (XinJESeries.XC, "D57149", "D57150", 2),
            (XinJESeries.XC, "D57032", "D57091", 1), (XinJESeries.XC, "D57032", "D57092", 2),
            (XinJESeries.XD, "SD36742", "SD36802", 1), (XinJESeries.XD, "SD36743", "SD36803", 2),
            (XinJESeries.XD, "SD36744", "SD36804", 2),
            (XinJESeries.XD, "Id71880", "ID71940", 2), (XinJESeries.XD, "QD67784", "QD67844", 2)
        })
        {
            var batches = PackPair(ProtocolFamily.XinJE, first, last, DataType.Short);
            check(batches.Count == count && batches.All(b => b.AddressDataType == DataType.ByteArray
                && VerifyXinJeFrames(series, b)), $"信捷 {series} {first}/{last} 各帧起点和读取数量均不得越界，预期 {count} 批");
        }

        // 同一 Modbus 名称还被 Invt 和 WeCon 使用，二者把模型 Length 原样作为字数。逐帧检查线上起点。
        var fileRead = typeof(ModbusInfo).GetMethod("BuildReadFileModbusCommand", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (prefix, first, last, frameSize, count) in new[]
        {
            ("", 65416, 65475, 120, 1), ("", 65416, 65476, 120, 2),
            ("s=1;x=4;", 65416, 65476, 120, 2), ("", 65534, 65535, 120, 2),
            ("file=1;", 65412, 65473, 124, 1), ("file=1;", 65412, 65474, 124, 2)
        })
        {
            var batches = PackPair(ProtocolFamily.Modbus, prefix + first, prefix + last, DataType.Short);
            bool valid = batches.Count == count;
            foreach (var batch in batches)
            {
                ushort start = ushort.Parse(batch.AddressName.Split(';')[^1]);
                if (batch.AddressDataType == DataType.Short)
                {
                    valid &= start == 65535;
                    continue;
                }
                bool file = prefix.StartsWith("file=", StringComparison.Ordinal);
                var frames = file
                    ? (OResult<byte[][]>)fileRead.Invoke(null, new object[] { (ushort)1, start, batch.Length, (byte)1, true })!
                    : ModbusInfo.BuildReadModbusCommand(batch.AddressName, batch.Length, 1, true, 3);
                int field = file ? 6 : 2;
                valid &= frames.IsSuccess && frames.Content.Select((frame, i) =>
                    frame[field] * 256 + frame[field + 1] == start + i * frameSize
                    && start + i * frameSize + frame[field + 2] * 256 + frame[field + 3] <= 65536).All(ok => ok);
            }
            check(valid, $"Modbus {prefix}{first}/{last} 原样传入 Length 时起止寄存器都应可编码，预期 {count} 请求");
        }

        VerifyFileRecords(check);

        var builder = typeof(CimonHelper).GetMethod("PackReadWriteCommand", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (first, expected) in new[] { ("d0000001", "000001"), ("D00000000", "000000") })
        {
            var batch = PackPair(ProtocolFamily.Cimon, first, "D2", DataType.Short).Single();
            var command = (OResult<byte[]>)builder.Invoke(null, new object?[] { (byte)1, (byte)82, batch.AddressName, (int)batch.Length, null })!;
            check(command.IsSuccess && Encoding.ASCII.GetString(command.Content, 15, 6) == expected
                && command.Content[21] * 256 + command.Content[22] == batch.Length
                && batch.AddressExtendParam is List<BytesModel> models && models[0].Address == first,
                $"CIMON {first} 批首只用六位数字，不挤占读取长度并保留原点名");
        }
    }

    /// <summary>
    /// 内置服务端的文件缓冲区只有 65535 字节，最后一个完整的双字节记录编号为 32766。
    /// 对照逐点读取验证两种消费层的实际字数，覆盖单帧、跨 124 字分帧和最后一个有效记录。
    /// </summary>
    /// <param name="check">断言回调，记录批次数量和非零值比对结果。</param>
    private static void VerifyFileRecords(Action<bool, string> check)
    {
        using var server = new FileServer();
        using var client = new FileClient(server) { DataFormat = Snet.Driver.Core.DataFormat.ABCD };
        foreach (var (prefix, first, last, count) in new[]
        {
            ("file=1;", 32763, 32764, 1), ("file=1;", 32764, 32765, 2),
            ("s=1;FILE=1;", 32765, 32766, 2),
            ("file=1;", 32519, 32642, 1), ("file=1;", 32520, 32643, 2)
        })
        {
            string begin = prefix + first, end = prefix + last;
            var batches = PackPair(ProtocolFamily.Modbus, begin, end, DataType.Short);
            bool written = server.Write(begin, new byte[] { 0x12, 0x34 }).IsSuccess
                && server.Write(end, new byte[] { 0x45, 0x67 }).IsSuccess;
            var a = client.ReadInt16(begin);
            var b = client.ReadInt16Async(end).GetAwaiter().GetResult();
            foreach (bool asWords in new[] { true, false })
            {
                var values = new Dictionary<string, short>();
                foreach (var batch in batches)
                {
                    if (batch.AddressDataType == DataType.Short)
                    {
                        var direct = client.ReadInt16(batch.AddressName);
                        if (direct.IsSuccess) values.Add(batch.AddressName, direct.Content);
                        continue;
                    }
                    if (batch.AddressExtendParam is not List<BytesModel> models) continue;
                    ushort length = asWords ? (ushort)((batch.Length + 1) / 2) : batch.Length;
                    var read = client.ReadAsync(batch.AddressName, length).GetAwaiter().GetResult();
                    if (!read.IsSuccess) continue;
                    var decoded = new BytesHandler().Transform(read.Content, DateTime.Now, models);
                    if (decoded.Status && decoded.ResultData is ConcurrentDictionary<string, AddressValue> data)
                        foreach (var value in data.Values)
                            if (value.ResultValue is short number) values.Add(value.AddressName, number);
                }
                check(written && a.IsSuccess && a.Content == 0x1234 && b.IsSuccess && b.Content == 0x4567
                    && values.Count == 2 && values.GetValueOrDefault(begin) == a.Content && values.GetValueOrDefault(end) == b.Content
                    && batches.Count == count, $"FC20 {prefix}{first}/{last} {(asWords ? "Modbus" : "Invt/WeCon")} "
                    + $"预期 {count} 个请求，两处非零值与单点一致");
            }
        }

        var boundary = PackPair(ProtocolFamily.Modbus, "file=1;32766", "file=1;32767", DataType.Short);
        check(boundary.Count == 2 && boundary.Any(b => b.AddressName == "file=1;32766" && b.AddressDataType == DataType.Short)
            && PackPair(ProtocolFamily.Modbus, "file=1;32767", "file=1;32768", DataType.Short).Single().Length == 4
            && PackPair(ProtocolFamily.Modbus, "32766", "32767", DataType.Short).Single().Length == 4,
            "FC20 末字保留单读，独立高区与相同编号的普通寄存器仍可分别合批");
    }

    /// <summary>仅在内存中处理 Modbus 核心命令，复用实际 FC20 分派、文件缓冲区与响应构造逻辑。</summary>
    private sealed class FileServer : ModbusTcpServer
    {
        /// <summary>执行单帧文件请求，取出客户端需要的子响应。</summary>
        /// <param name="frame">包含站号、文件号、起始记录和字数的核心请求。</param>
        /// <returns>生产客户端按记录长度继续解码的响应数据。</returns>
        public OResult<byte[]> Exchange(byte[] frame) => ModbusInfo.ExtractActualData(ReadFromModbusCore(frame));
    }

    /// <summary>保留原生文件地址解析、分帧与响应拼接，仅将末端传输交给内存服务端。</summary>
    /// <param name="server">本轮测试独占的文件记录服务端。</param>
    private sealed class FileClient(FileServer server) : ModbusTcpNet
    {
        /// <summary>同步读取直接交给本地服务端，不打开网络连接。</summary>
        /// <param name="send">单帧核心命令。</param>
        /// <returns>内存服务端生成的子响应。</returns>
        public override OResult<byte[]> ReadFromCoreServer(byte[] send) => server.Exchange(send);

        /// <summary>异步读取使用与同步读取相同的文件缓冲区。</summary>
        /// <param name="send">异步客户端生成的单帧核心命令。</param>
        /// <returns>携带实际命令处理结果的已完成任务。</returns>
        public override Task<OResult<byte[]>> ReadFromCoreServerAsync(byte[] send) => Task.FromResult(server.Exchange(send));
    }

    /// <summary>按信捷串口和串口透传的地址翻译路径生成 Modbus 命令，逐帧核对起点、数量和实际末字。</summary>
    /// <param name="series">地址对应的 XC 或 XD 系列，决定基址和分段方式。</param>
    /// <param name="batch">消费层拿到的字节批，其长度将直接作为原生读取数量。</param>
    /// <returns>帧间连续、每帧读取量正确、全部请求均在寄存器范围内且恰好覆盖批长度时返回真。</returns>
    private static bool VerifyXinJeFrames(XinJESeries series, AddressDetails batch)
    {
        var translated = XinJEHelper.PraseXinJEAddress(series, batch.AddressName, 3);
        if (!translated.IsSuccess || !int.TryParse(translated.Content, out int start)) return false;
        var commands = ModbusInfo.BuildReadModbusCommand(translated.Content, batch.Length, 1, true, 3);
        if (!commands.IsSuccess || batch.Length == 0) return false;
        int remaining = batch.Length;
        foreach (var frame in commands.Content)
        {
            if (frame.Length != 6 || frame[1] != 3) return false;
            int frameStart = frame[2] * 256 + frame[3];
            int count = frame[4] * 256 + frame[5];
            if (frameStart != start || count == 0 || count != Math.Min(remaining, 120)
                || frameStart + count > 65536) return false;
            start += count;
            remaining -= count;
        }
        return remaining == 0;
    }

    /// <summary>将后一点放在前面，确保分帧限值取自排序后的真实批首，按默认上限覆盖日常采集场景。</summary>
    /// <param name="family">生产组包器所属的协议族。</param>
    /// <param name="first">排序后位于批首的逻辑地址。</param>
    /// <param name="last">决定批跨度的末点地址。</param>
    /// <param name="type">两点的原始数据类型，区分位流与字读取。</param>
    /// <returns>生产组包生成的全部请求，保留未组包点供断言发现误降级。</returns>
    private static List<AddressDetails> PackPair(ProtocolFamily family, string first, string last, DataType type) =>
        PackerFactory.GetPacker(family)!.Pack(new Address(new List<AddressDetails> { new(last, type), new(first, type) }),
            0, DataFormat.ABCD)!.AddressArray;
}
