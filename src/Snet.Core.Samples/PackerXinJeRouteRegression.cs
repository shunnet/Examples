using Snet.Core.packer;
using Snet.Driver;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.XINJE;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>用生产信捷 TCP 客户端生成实际读命令，只替换最后一步传输，验证多读不会意外切换到内部协议。</summary>
internal static class PackerXinJeRouteRegression
{
    /// <summary>从 Driver 取得每个软元件的临界地址，核对临界值以下、恰好到边界及以上的同步和异步路由。</summary>
    /// <param name="check">样例断言回调，按系列和设备区报告实际命令的检查结果。</param>
    public static void Run(Action<bool, string> check)
    {
        foreach (var series in new[] { XinJESeries.XC, XinJESeries.XD, XinJESeries.XL })
        {
            using var client = new RecordingClient { Series = series, Station = 7, AddressStartWithZero = true };
            string[] areas = series == XinJESeries.XC ? ["D", "T", "C"]
                : ["D", "SD", "TD", "CD", "SFD", "HD", "FD", "HSD", "HTD", "HCD"];
            foreach (string area in areas)
            {
                int boundary = XinJEAddress.ParseFrom(area + "0", client.Station).Content.CriticalAddress;
                string label = $"信捷 {series} {area}{boundary}";
                var first = new AddressDetails(area + (boundary - 3), DataType.Short);
                var second = new AddressDetails(area + (boundary - 2), DataType.Short);
                var last = new AddressDetails(area + (boundary - 1), DataType.Short);
                var exact = Pack(new(area + (boundary - 4), DataType.Short), first);
                check(exact.Count == 1 && exact[0].Length == 4 && MatchesRoute(client, exact[0], 3),
                    $"{label} 低区四字读取恰到临界值，不提前拆批");

                var split = Pack(first, second);
                check(MatchesRoute(client, first, 3) && MatchesRoute(client, second, 3)
                    && split.Count == 2 && split.All(b => b.AddressDataType == DataType.ByteArray
                        && b.Length == 2 && MatchesRoute(client, b, 3)),
                    $"{label} 两个低区单读合批后不额外发送内部命令 32");

                var terminal = Pack(second, last);
                check(terminal.Count == 2 && terminal.Any(b => ReferenceEquals(b, last))
                    && terminal.All(b => MatchesRoute(client, b, 3)),
                    $"{label} 低区末字保留原始单点及 Modbus 读法");

                var high = Pack(new(area + boundary, DataType.Short), new(area + (boundary + 1), DataType.Short));
                check(high.Count == 1 && high[0].Length == 4 && MatchesRoute(client, high[0], 32),
                    $"{label} 从临界值开始的高区仍可用内部协议组包");
                CheckCaseRoutes(client, area, check);
            }
            if (series != XinJESeries.XC)
                foreach (string area in new[] { "ID", "QD", "ETD", "HSCD" })
                    CheckCaseRoutes(client, area, check);
        }
    }

    /// <summary>
    /// 逐一验证字区前缀的大小写组合。原生 TCP 客户端先识别大写内部地址，识别失败再尝试
    /// Modbus 翻译；同一逻辑编号可能分别发送功能码 3 和 32。检查非标准拼写在批首和批内均保留原路由。
    /// </summary>
    /// <param name="client">当前系列的生产客户端，仅用内存响应替代最终传输。</param>
    /// <param name="area">当前系列支持的规范大写字区代码。</param>
    /// <param name="check">断言回调，失败消息包含系列、原始拼写及其所在分区。</param>
    private static void CheckCaseRoutes(RecordingClient client, string area, Action<bool, string> check)
    {
        int boundary = XinJEAddress.ParseFrom(area + "0", client.Station).Content.CriticalAddress;
        for (int mask = 1; mask < 1 << area.Length; mask++)
        {
            char[] letters = area.ToCharArray();
            for (int i = 0; i < letters.Length; i++)
                if ((mask & (1 << i)) != 0) letters[i] = char.ToLowerInvariant(letters[i]);
            string prefix = new(letters);
            string label = $"信捷 {client.Series} {prefix}";
            if (boundary > 0)
            {
                var low = new AddressDetails(prefix + "10", DataType.Short);
                var batches = Pack(low, new(area + "11", DataType.Short));
                check(MatchesRoute(client, low, 3) && batches.Count == 1 && batches[0].AddressName == area + "10"
                    && batches[0].Length == 4 && MatchesRoute(client, batches[0], 3),
                    $"{label} 低区大小写归一后仍合批读取相同的 Modbus 寄存器");
            }
            if (boundary == int.MaxValue) continue; // HSCD 在可组包范围内只走 Modbus。

            var first = new AddressDetails(prefix + boundary, DataType.Short);
            var next = new AddressDetails(area + (boundary + 1), DataType.Short);
            var head = Pack(first, next);
            if (area is "ID" or "QD" && prefix != area.ToLowerInvariant())
            {
                check(!XinJEAddress.ParseFrom(first.AddressName, client.Station).IsSuccess
                    && !XinJEHelper.PraseXinJEAddress(client.Series, first.AddressName, 3).IsSuccess
                    && head.Count == 1 && head[0].AddressName == area + boundary && head[0].Length == 4
                    && MatchesRoute(client, head[0], 32),
                    $"{label} 混合大小写原生两条路径都不识别，保留大写批首兼容性");
                continue;
            }

            var upper = new AddressDetails(area + boundary, DataType.Short);
            var lower = new AddressDetails(prefix + (boundary + 1), DataType.Short);
            var tail = Pack(upper, lower);
            var same = Pack(upper, first);
            check(MatchesRoute(client, first, 3) && MatchesRoute(client, upper, 32)
                && head.Count == 2 && head.Any(point => ReferenceEquals(point, first))
                && tail.Count == 2 && tail.Any(point => ReferenceEquals(point, lower)) && MatchesRoute(client, lower, 3)
                && same.Count == 2 && same.Any(point => ReferenceEquals(point, first))
                && same.Any(point => point.AddressDataType == DataType.ByteArray && MatchesRoute(client, point, 32)),
                $"{label}{boundary} 原读 Modbus 的地址在批首、批内和同编号混用时均不改发内部命令");
        }
    }

    /// <summary>将后一个点放在前面，确保限制根据排序后的逻辑批首而非输入顺序决定。</summary>
    /// <param name="first">排序后的第一个短整型点。</param>
    /// <param name="second">同一区域的下一个短整型点。</param>
    /// <returns>生产组包器生成的全部字节批及需原样读取的点。</returns>
    private static List<AddressDetails> Pack(AddressDetails first, AddressDetails second) =>
        PackerFactory.GetPacker(ProtocolFamily.XinJE)!.Pack(
            new Address(new List<AddressDetails> { second, first }), 0, DataFormat.ABCD)!.AddressArray;

    /// <summary>按消费层实际读取单位调用客户端，要求同步与异步各发一帧，且站号、功能码、起点及数量完全一致。</summary>
    /// <param name="client">记录每帧核心命令的生产客户端派生实例。</param>
    /// <param name="point">字节批将模型长度作为字数，单个 Short 则只读一字。</param>
    /// <param name="function">预期核心功能码，低区为 3，高区为 32。</param>
    /// <returns>两条读取路径均成功并且只走预期路由时返回真。</returns>
    private static bool MatchesRoute(RecordingClient client, AddressDetails point, byte function)
    {
        ushort length = point.AddressDataType == DataType.ByteArray ? point.Length : (ushort)1;
        client.Frames.Clear();
        var sync = client.Read(point.AddressName, length);
        var asyncRead = client.ReadAsync(point.AddressName, length).GetAwaiter().GetResult();
        if (!sync.IsSuccess || !asyncRead.IsSuccess || client.Frames.Count != 2) return false;
        byte[] frame = client.Frames[0];
        if (!frame.SequenceEqual(client.Frames[1]) || frame[0] != client.Station || frame[1] != function
            || frame[^2] * 256 + frame[^1] != length) return false;
        if (function == 3)
        {
            var address = XinJEHelper.PraseXinJEAddress(client.Series, point.AddressName, function);
            return address.IsSuccess && frame.Length == 6 && int.TryParse(address.Content, out int register)
                && frame[2] * 256 + frame[3] == register;
        }
        var native = XinJEAddress.ParseFrom(point.AddressName, client.Station);
        return native.IsSuccess && frame.Length == 8 && frame[2] == native.Content.DataCode
            && frame[3] * 65536 + frame[4] * 256 + frame[5] == native.Content.AddressStart;
    }

    /// <summary>只在最终单帧传输处记录命令，保留原生地址翻译、临界值判断和分帧逻辑，不连接网络。</summary>
    private sealed class RecordingClient : XinJETcpNet
    {
        /// <summary>本次同步和异步读取实际产生的核心命令，按调用顺序保存。</summary>
        public List<byte[]> Frames { get; } = new();

        /// <summary>保存原始读命令，按其末两字节表示的字数返回模拟数据。</summary>
        /// <param name="send">客户端完成路由选择后生成的单帧读命令。</param>
        /// <returns>与读字数匹配的模拟有效载荷，不包含传输头。</returns>
        public override OResult<byte[]> ReadFromCoreServer(byte[] send)
        {
            Frames.Add(send);
            return OResult.CreateSuccessResult(new byte[(send[^2] * 256 + send[^1]) * 2]);
        }

        /// <summary>异步路径同样只替换单帧传输，在内存中立即完成响应。</summary>
        /// <param name="send">异步读取路径生成的核心命令。</param>
        /// <returns>已记录当前命令并包含模拟有效载荷的完成任务。</returns>
        public override Task<OResult<byte[]>> ReadFromCoreServerAsync(byte[] send) =>
            Task.FromResult(ReadFromCoreServer(send));
    }
}
