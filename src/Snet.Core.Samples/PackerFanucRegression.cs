using Snet.Core.packer;
using Snet.Driver.Robot.FANUC;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>用独立的 FANUC 内存服务端和实际命令字段，核对一基字号、别名换算和批量读取的末端边界。</summary>
internal static class PackerFanucRegression
{
    /// <summary>
    /// 在三个底层字区写入非零样本并回读，覆盖恰好读到末尾、合并后越界、单点必须直读及高区继续合批。
    /// 仅在内存中操作自建服务端，不监听端口，也不向真实设备发送命令。
    /// </summary>
    /// <param name="check">样例入口提供的断言回调，接收检查结果及对应的 FANUC 地址。</param>
    public static void Run(Action<bool, string> check)
    {
        using var server = new FanucRobotServer();
        foreach (string area in new[] { "D", "AI", "AQ", "GI", "GO" })
        {
            // GO 的高段逻辑号先减 6000 再编码，与 AI 使用相同的底层字区。
            int start = area == "GO" ? 38765 : 32765;
            string first = area + start;
            string second = area + (start + 1);
            string third = area + (start + 2);
            string last = area + (start + 3);
            byte[] data = { 1, 2, 3, 4, 5, 6, 7, 8 };
            check(server.Write(first, data).IsSuccess && server.Read(first, 4).Content.SequenceEqual(data),
                $"FANUC {first} 至 {last} 写入并读回四个非零字");
            VerifyPair(server, first, second, 1, check);
            VerifyPair(server, second, third, 2, check);

            var single = new AddressDetails(last, DataType.Short);
            var requests = Pack(single);
            check(requests.Count == 1 && ReferenceEquals(requests[0], single)
                && server.Read(last, 1).Content.SequenceEqual(new byte[] { 7, 8 }),
                $"FANUC {last} 仅剩一字，保留原始 Short 直读");
        }

        var high = Pack(new("D32770", DataType.Short), new("D32769", DataType.Short));
        check(high.Count == 1 && high[0].AddressName == "D32769" && high[0].AddressDataType == DataType.ByteArray
            && high[0].Length == 4, "FANUC 超出内置服务端容量的独立高区仍可按驱动地址范围合批");
    }

    /// <summary>按实际消费层将批长度作为字数构造请求，再逐点比对批读结果和独立单字读取，捕获越界仍返回成功的整段零值。</summary>
    /// <param name="server">已在尾部写入不同非零字的离线 FANUC 服务端。</param>
    /// <param name="first">排序后位于批首的逻辑点名，可能包含别名偏移。</param>
    /// <param name="second">与批首相邻的下一个字号。</param>
    /// <param name="expectedCount">恰好覆盖末尾时为一批，越过末尾时为两批。</param>
    /// <param name="check">记录批数、命令范围和逐点读取结果的断言回调。</param>
    private static void VerifyPair(FanucRobotServer server, string first, string second, int expectedCount, Action<bool, string> check)
    {
        var batches = Pack(new(second, DataType.Short), new(first, DataType.Short));
        var remaining = new HashSet<string> { first, second };
        check(batches.Count == expectedCount, $"FANUC {first}/{second} 预期 {expectedCount} 批");
        foreach (var batch in batches)
        {
            if (batch.AddressDataType != DataType.ByteArray || batch.AddressExtendParam is not List<BytesModel> models)
                continue;
            var parsed = FanucHelper.AnalysisFanucAddress(batch.AddressName, false);
            byte[] command = FanucHelper.BulidReadData(parsed.Content1, parsed.Content2, batch.Length);
            ushort words = BitConverter.ToUInt16(command, 46);
            check(parsed.IsSuccess && BitConverter.ToUInt16(command, 44) + words <= 32768,
                $"FANUC {batch.AddressName} 命令中的零基起点加字数未越过内置服务端末尾");
            var raw = server.Read(batch.AddressName, words);
            foreach (var model in models)
            {
                var direct = server.Read(model.Address, 1);
                check(remaining.Remove(model.Address) && raw.IsSuccess && direct.IsSuccess && model.Length == 2
                    && raw.Content.AsSpan(model.StartBit, model.Length).SequenceEqual(direct.Content),
                    $"FANUC {model.Address} 批读的两个字节与单字直读一致");
            }
        }
        check(remaining.Count == 0, $"FANUC {first}/{second} 两个点均包含在实际字批内");
    }

    /// <summary>通过生产工厂选择 FANUC 组包器，保留原始点引用，以便验证末字降级时的类型与元数据。</summary>
    /// <param name="points">按测试指定顺序传入的单点或相邻点对。</param>
    /// <returns>默认长度限制下的全部实际请求，包括不能安全合批的原始点。</returns>
    private static List<AddressDetails> Pack(params AddressDetails[] points) =>
        PackerFactory.GetPacker(ProtocolFamily.Fanuc)!.Pack(new Address(points.ToList()), 0, DataFormat.ABCD)!.AddressArray;
}
