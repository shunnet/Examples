using Snet.Core.packer;
using Snet.Driver.Core.Device;
using Snet.Driver.Profinet.Cimon;
using Snet.Driver.Profinet.FATEK;
using Snet.Driver.Profinet.Vigor;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>向内置服务端的最后四个字写入非零样本，检查组包多读是否使合法单点被整段零值覆盖。</summary>
internal static class PackerWordEndRegression
{
    /// <summary>直接使用生产服务端内存区，不开启监听。分别验证物理末字、区偏移和高地址兼容性。</summary>
    /// <param name="check">样例入口的断言回调，记录协议、设备区及具体失败条件。</param>
    public static void Run(Action<bool, string> check)
    {
        using var fatek = new FatekProgramServer();
        using var vigor = new VigorServer();
        using var cimon = new CimonServer();
        foreach (var prefix in new[] { "D", "R" })
            VerifyArea(check, ProtocolFamily.Fatek, fatek, prefix, 65536);
        foreach (var prefix in new[] { "SD", "R" })
            VerifyArea(check, ProtocolFamily.Vigor, vigor, prefix, 65536);
        foreach (var (prefix, capacity) in new[]
        {
            ("D", 65536), ("X", 65536), ("Y", 64536), ("M", 63536), ("K", 62536),
            ("L", 61536), ("C", 60536), ("T", 59536), ("F", 25536), ("S", 23536)
        })
            VerifyArea(check, ProtocolFamily.Cimon, cimon, prefix, capacity);

        // VigorServer.Read(string, ...) 不翻译别名，单独核对客户端 D9000 → SD0 的物理边界。
        var alias = Pack(ProtocolFamily.Vigor, new("d74533", DataType.Short), new("SD65534", DataType.Short));
        check(alias.Count == 2 && alias.All(b => b.AddressDataType == DataType.ByteArray && b.Length == 2),
            "丰炜 D74533 映射到 SD65533，不能与 SD65534 合成跨末字的四字请求");
    }

    /// <summary>相邻 Short 组包会读四字，起点在倒数第四字时恰好可读，后移一字则必须拆分。</summary>
    /// <param name="check">接收每一个边界条件的实测结果。</param>
    /// <param name="family">与服务端对应的协议族。</param>
    /// <param name="server">保留本次写入内容的原生内存服务端。</param>
    /// <param name="prefix">服务端直接识别的字区名称。</param>
    /// <param name="capacity">扣除服务端区域偏移后，从零开始可读取的字数。</param>
    private static void VerifyArea(Action<bool, string> check, ProtocolFamily family, DeviceServer server,
        string prefix, int capacity)
    {
        byte[] sample = [11, 12, 21, 22, 31, 32, 41, 42];
        var written = server.Write(prefix + (capacity - 4), sample);
        foreach (int distance in new[] { 4, 3 })
        {
            int start = capacity - distance;
            var batches = Pack(family, new(prefix + (start + 1), DataType.Short), new(prefix + start, DataType.Short));
            int expected = distance == 4 ? 1 : 2;
            var names = new HashSet<string>(StringComparer.Ordinal);
            bool valid = written.IsSuccess;
            foreach (var batch in batches)
            {
                if (batch.AddressDataType != DataType.ByteArray || batch.AddressExtendParam is not List<BytesModel> models)
                {
                    valid = false;
                    continue;
                }
                var read = server.Read(batch.AddressName, batch.Length);
                foreach (var model in models)
                {
                    var direct = server.Read(model.Address, 1);
                    valid &= read.IsSuccess && direct.IsSuccess && names.Add(model.Address)
                        && direct.Content.Any(value => value != 0) && model.Length == 2
                        && model.StartBit >= 0 && model.StartBit + 2 <= read.Content.Length
                        && read.Content.AsSpan(model.StartBit, 2).SequenceEqual(direct.Content);
                }
            }
            check(valid && batches.Count == expected && names.SetEquals([prefix + start, prefix + (start + 1)]),
                $"{family} {prefix}{start} 两点生成 {expected} 批，实际响应切片与非零单读值一致");
        }

        var last = new AddressDetails(prefix + (capacity - 1), DataType.Short);
        var terminal = Pack(family, last, new(prefix + (capacity - 2), DataType.Short));
        check(terminal.Count == 2 && terminal.Any(item => ReferenceEquals(item, last))
            && terminal.Any(item => item.AddressDataType == DataType.ByteArray && item.Length == 2),
            $"{family} {last.AddressName} 保留原始单点，前一字仍可组包");

        if (family == ProtocolFamily.Fatek) return;
        var high = Pack(family, new(prefix + capacity, DataType.Short), new(prefix + (capacity + 1), DataType.Short));
        check(high.Count == 1 && high[0].AddressDataType == DataType.ByteArray && high[0].Length == 4,
            $"{family} {prefix}{capacity} 以上的设备地址仍可独立合批");
    }

    /// <summary>按生产默认上限组包，保留原始点对象以便检查末字是否降级。</summary>
    /// <param name="family">本次检查的生产组包器类型。</param>
    /// <param name="first">第一个输入点，可以位于第二个点之后。</param>
    /// <param name="second">与第一个点相邻的同区短整型点。</param>
    /// <returns>消费层将按实际类型分别读取的字节批和原始单点。</returns>
    private static List<AddressDetails> Pack(ProtocolFamily family, AddressDetails first, AddressDetails second) =>
        PackerFactory.GetPacker(family)!.Pack(new Address(new List<AddressDetails> { first, second }),
            0, DataFormat.ABCD)!.AddressArray;
}
