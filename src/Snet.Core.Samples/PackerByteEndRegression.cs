using Snet.Core.handler;
using Snet.Core.packer;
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
