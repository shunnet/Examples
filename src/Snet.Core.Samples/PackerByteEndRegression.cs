using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver;
using Snet.Driver.Core.Device;
using Snet.Driver.Profinet.Beckhoff;
using Snet.Driver.Profinet.Siemens;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>按默认内存服务端的字节边界检验 S7 和 ADS 的组包范围，区分错误响应与成功但整段清零的响应。</summary>
internal static class PackerByteEndRegression
{
    /// <summary>在自建内存服务端写入非零值，验证末尾两点与独立高区分批，并检查 ADS 显式索引组映射前后的地址。</summary>
    /// <param name="check">样例入口的断言回调，记录具体的地址窗口及读回结果。</param>
    public static void Run(Action<bool, string> check)
    {
        using var s7 = new SiemensS7Server();
        using var ads = new BeckhoffAdsServer();
        foreach (string prefix in new[] { "M", "I", "Q", "V", "DB1.DBW" })
            VerifyWindow(s7, ProtocolFamily.Siemens, prefix, 0, check);
        VerifyS7FrameEnd(check);
        foreach (string prefix in new[] { "M", "I", "Q", "ig=16416;", "ig=61472;", "ig=61488;" })
            VerifyWindow(ads, ProtocolFamily.Beckhoff, prefix, 0, check);

        foreach (var (prefix, origin) in new[] { ("ig=61472;", 128000), ("ig=0xF030;", 256000) })
        {
            VerifyWindow(ads, ProtocolFamily.Beckhoff, prefix, origin, check);
            string mapped = prefix + origin;
            byte[] sample = { 0x42, 0x17 };
            var input = CreatePair(prefix + (origin - 2), mapped);
            var batches = PackerFactory.GetPacker(ProtocolFamily.Beckhoff)!.Pack(input, 0, DataFormat.ABCD)!.AddressArray;
            var target = batches.SingleOrDefault(b => b.AddressName == mapped.ToUpperInvariant());
            check(ads.Write(mapped, sample).IsSuccess && batches.Count == 2 && target is { Length: 2 }
                && ads.Read(target.AddressName, target.Length).Content.SequenceEqual(sample),
                $"ADS {mapped} 映射至内置区起点，前方的未映射地址不能使其读回零值");
            var router = new PackerHandler().AddressAutoPackOrPassthrough(input, "BeckhoffAdsNetWithAdsRouter")!;
            check(router.AddressArray is [{ AddressDataType: DataType.ByteArray, Length: 4 }],
                $"AdsRouter 保持 {mapped} 附近的原始连续偏移语义");
        }
    }

    /// <summary>使用原生客户端按 212 字节分帧，验证最后一个合法字节及跨越 24 位地址上限的宽类型。</summary>
    /// <param name="check">记录报文中的绝对位号、每帧读长和超界点的透传结果。</param>
    private static void VerifyS7FrameEnd(Action<bool, string> check)
    {
        var packer = PackerFactory.GetPacker(ProtocolFamily.Siemens)!;
        using var client = new S7FrameClient { PDULength = 212 };
        var valid = new Address(new List<AddressDetails> { new("M2096939", DataType.Short), new("M2097151", DataType.Byte) });
        var batch = packer.Pack(valid, 0, DataFormat.ABCD)!.AddressArray.Single();
        foreach (bool asyncRead in new[] { false, true })
        {
            client.Frames.Clear();
            var response = asyncRead ? client.ReadAsync(batch.AddressName, batch.Length).GetAwaiter().GetResult()
                : client.Read(batch.AddressName, batch.Length);
            check(response.IsSuccess && response.Content.Length == 213 && response.Content[^1] == 0x57
                && client.Frames is [(2096939 * 8, 212), (0xFFFFF8, 1)],
                $"S7 {(asyncRead ? "异步" : "同步")}分帧可读至 24 位地址的最后一个完整字节");
        }

        foreach (string prefix in new[] { "M", "I", "Q", "V", "DB2.DBW", "SM", "PIW" })
        {
            // 若错误地组成 213 字节批，第二帧起点为 0x1000000，只保留低 24 位后变成 0。
            var input = CreatePair(prefix + "2096940", prefix + "2097151");
            var requests = packer.Pack(input, 0, DataFormat.ABCD)!.AddressArray;
            check(requests.Count == 2 && ReferenceEquals(requests[1], input.AddressArray[0])
                && requests[0] is { AddressDataType: DataType.ByteArray, Length: 2 },
                $"S7 {prefix} 最后一个字节的 Short 保留单读，不能将前点扩展为回绕批");
        }
    }

    /// <summary>只替代传输层，记录 S7 真实分帧命令并为高区字节读提供内存应答。</summary>
    private sealed class S7FrameClient() : SiemensS7Net(SiemensPLCS.S1200)
    {
        /// <summary>按发送顺序保存报文中的零基位地址和请求字节数。</summary>
        public List<(int Bit, int Length)> Frames { get; } = new();

        /// <summary>解析请求的 24 位起点，模拟一项字节响应，在最后一个合法字节放置固定样本。</summary>
        /// <param name="send">由原生 S7 驱动生成的单项字节读取命令。</param>
        /// <returns>提供给客户端原生解包器的模拟响应。</returns>
        public override OResult<byte[]> ReadFromCoreServer(byte[] send)
        {
            int start = send[28] << 16 | send[29] << 8 | send[30];
            int length = send[23] << 8 | send[24];
            Frames.Add((start, length));
            byte[] reply = new byte[25 + length];
            reply[20] = 1;
            reply[21] = 0xFF;
            reply[22] = 4;
            reply[23] = (byte)(length * 8 >> 8);
            reply[24] = (byte)(length * 8);
            if (start == 0xFFFFF8 && length == 1) reply[25] = 0x57;
            return OResult.CreateSuccessResult(reply);
        }

        /// <summary>异步客户端调用相同的内存应答逻辑，不建立网络连接。</summary>
        /// <param name="send">异步路径生成的原生 S7 请求。</param>
        /// <returns>包含模拟响应的已完成任务。</returns>
        public override Task<OResult<byte[]>> ReadFromCoreServerAsync(byte[] send) =>
            Task.FromResult(ReadFromCoreServer(send));
    }

    /// <summary>逆序输入末尾两个 Short 和高区两个 Short，检查两段均可合批且低区完整读回写入的四个字节。</summary>
    /// <param name="server">本次测试独占的字节区服务端，仅在其默认内存范围内写入。</param>
    /// <param name="family">实际要调用的协议组包器。</param>
    /// <param name="prefix">设备区、DB 块或显式索引组前缀，不含数值偏移。</param>
    /// <param name="origin">对应服务端第一个字节的逻辑地址，显式 I/Q 组另有带基址的访问窗口。</param>
    /// <param name="check">核对批数、长度与非零数据的断言回调。</param>
    private static void VerifyWindow(DeviceServer server, ProtocolFamily family, string prefix, int origin, Action<bool, string> check)
    {
        int end = origin + 65536;
        string low = prefix + (end - 4);
        string high = prefix + end;
        byte[] sample = { 0x13, 0x57, 0x24, 0x68 };
        var input = CreatePair(high, prefix + (end + 2));
        input.AddressArray.AddRange(CreatePair(low, prefix + (end - 2)).AddressArray);
        var batches = PackerFactory.GetPacker(family)!.Pack(input, 0, DataFormat.ABCD)!.AddressArray;
        var lower = batches.SingleOrDefault(b => b.AddressName == low.ToUpperInvariant());
        check(batches.Count == 2 && batches.All(b => b.AddressDataType == DataType.ByteArray && b.Length == 4)
            && batches.Any(b => b.AddressName == high.ToUpperInvariant()),
            $"{family} {low} 和 {high} 各自保留两个点，独立高区仍允许合批");
        check(server.Write(low, sample).IsSuccess && lower is not null
            && server.Read(lower.AddressName, lower.Length) is { IsSuccess: true } read && read.Content.SequenceEqual(sample),
            $"{family} {low} 至窗口末尾的有效数据不受相邻高区影响");
    }

    /// <summary>按地址从大到小构造两个原始点，确保窗口边界由排序后的实际批首决定。</summary>
    /// <param name="first">较小的逻辑地址。</param>
    /// <param name="second">较大的逻辑地址。</param>
    /// <returns>包含两个独立 Short 点的组包输入。</returns>
    private static Address CreatePair(string first, string second) =>
        new(new List<AddressDetails> { new(second, DataType.Short), new(first, DataType.Short) });
}
