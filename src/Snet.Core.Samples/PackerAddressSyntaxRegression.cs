using Snet.Core.packer;
using Snet.Driver;
using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.YASKAWA;
using Snet.Model.data;
using Snet.Model.@enum;

namespace Snet.Core.Samples;

/// <summary>按驱动实际坐标核验 MC 设备码，并通过 Memobus 的原始读命令验证参数和数字边界。</summary>
internal static class PackerAddressSyntaxRegression
{
    /// <summary>逐个测试两个 MC 驱动的一字母和双字母设备，另测十六进制数字、前导零、重叠前缀及安川空白符。</summary>
    /// <param name="check">样例入口提供的检查函数，记录每条驱动地址及失败位置。</param>
    public static void Run(Action<bool, string> check)
    {
        VerifyMc(check, ProtocolFamily.Mitsubishi,
            "M X Y D DX DY W L F V B R S SN SS SC SM SD SB SW Z ZR TN TS TC CN CS CC",
            ["WABC", "XAF", "SBFF", "SWFE", "DX010", "DY010", "ZR100"]);
        VerifyMc(check, ProtocolFamily.Keyence,
            "DM EM FM R MR D W M X Y B L SM SD ZR ZF TN TS TC CN CS CC LR CR CM",
            ["MR112", "CR101", "LR203", "XAF", "WABC", "ZRABC", "ZF110"]);
        VerifyMemobus(check);
    }

    /// <summary>以真实 MC 字读解析结果为准，把触点编号拆为字节和位号，把字号映射回独立区域内的字节偏移。</summary>
    /// <param name="check">核对每个设备的区域键、驱动坐标和大小写归一化结果。</param>
    /// <param name="family">用于区分三菱和基恩士两套地址语法。</param>
    /// <param name="prefixes">该驱动应支持的全部设备代码。</param>
    /// <param name="special">需要单独校验进制和复合编号的原始点名。</param>
    private static void VerifyMc(Action<bool, string> check, ProtocolFamily family, string prefixes, string[] special)
    {
        var packer = PackerFactory.GetPacker(family)!;
        foreach (string text in prefixes.Split(' ').Select(code => code + "110").Concat(special))
        {
            var native = family == ProtocolFamily.Mitsubishi
                ? McAddressData.ParseMelsecFrom(text, 1, false)
                : McAddressData.ParseKeyenceFrom(text, 1, false);
            string lower = text.ToLowerInvariant();
            string region = packer.GetRegionKey(lower);
            bool match = native.IsSuccess && region.Length is 1 or 2 && text.StartsWith(region, StringComparison.Ordinal);
            if (match)
            {
                bool isBit = native.Content.McDataType.DataType == 1;
                int index = native.Content.AddressStart - (region == "EM" ? 100000 : 0);
                var expected = isBit ? (index / 8, index % 8) : (index * 2, 0);
                var point = new AddressDetails(lower, isBit ? DataType.Bool : DataType.Short);
                var batch = packer.Pack(new Address(point), 0, DataFormat.ABCD)!.AddressArray.Single();
                // 三菱会大写批首，基恩士沿用驱动能识别的原始大小写。用实际请求再解析一次并核对设备码和物理地址。
                var sent = family == ProtocolFamily.Mitsubishi
                    ? McAddressData.ParseMelsecFrom(batch.AddressName, batch.Length, false)
                    : McAddressData.ParseKeyenceFrom(batch.AddressName, batch.Length, false);
                match = packer.ParseAddress(lower) == expected && sent.IsSuccess
                    && batch.AddressName == (family == ProtocolFamily.Mitsubishi ? text : lower)
                    && sent.Content.McDataType.DataCode == native.Content.McDataType.DataCode
                    && sent.Content.AddressStart == native.Content.AddressStart
                    && batch.AddressExtendParam is List<BytesModel> models && models.Single().Address == lower;
            }
            check(match, $"{family} {text} 与 MC 原生命令的设备类型、坐标及批首一致");
        }
        foreach (string invalid in new[] { "", "M", "ZZ", "XYZ100", "M1?", "D123.1", "WGG" })
            check(packer.ParseAddress(invalid).ByteIndex < 0 && packer.GetRegionKey(invalid).Length == 0,
                $"{family} 残缺或非法设备名 {invalid} 拒绝组包");
    }

    /// <summary>通过生产 Memobus 读路径记录实际命令。普通数值空白可读，非数字空白留在原名中会导致构帧失败。</summary>
    /// <param name="check">核对命令能否构造、主子功能码、异常点引用以及相邻可读点。</param>
    private static void VerifyMemobus(Action<bool, string> check)
    {
        using var client = new RecordingMemobus();
        var packer = PackerFactory.GetPacker(ProtocolFamily.Yaskawa)!;
        foreach (string invalid in new[] { "\u00A0100", "100\u3000", "\u2003mfc=32;100", "x=3;\u00A0100" })
        {
            var bad = new AddressDetails(invalid, DataType.Short);
            var good = new AddressDetails("101", DataType.Short);
            var output = packer.Pack(new Address(new List<AddressDetails> { bad, good }), 0, DataFormat.ABCD)!.AddressArray;
            var direct = client.Read(invalid, 1);
            check(!direct.IsSuccess && output.Count == 2 && output.Any(b => ReferenceEquals(b, bad))
                && output.Any(b => b.AddressName == "101" && b.AddressDataType == DataType.ByteArray),
                $"Memobus 拒绝 Unicode 空白时保留 {invalid} 原对象，不污染相邻的 101");
        }
        foreach (var (name, function) in new[] { (" 100\t", 3), ("\tmfc=32;x=4;100", 4), ("x=0x09; 100", 9), ("X=10;MFC=32;100", 10) })
        {
            var request = packer.Pack(new Address(new AddressDetails(name, DataType.Short)), 0, DataFormat.ABCD)!.AddressArray.Single();
            var result = client.ReadAsync(request.AddressName, request.Length).GetAwaiter().GetResult();
            check(request.AddressDataType == DataType.ByteArray && result.IsSuccess
                && client.Command[2] == 32 && client.Command[3] == function && result.Content.Length == 4,
                $"Memobus 合法地址 {name} 的原生异步读取使用 MFC32 和 SFC{function}");
        }
    }

    /// <summary>仅替换传输步骤，使用实际客户端解析参数并构造命令，测试过程不向外发起连接。</summary>
    private sealed class RecordingMemobus : MemobusTcpNet
    {
        /// <summary>保存最近一次成功构造并提交传输的命令，供测试核对子功能码。</summary>
        public byte[] Command { get; private set; } = [];

        /// <summary>记录请求，按标准及扩展寄存器响应头长度模拟本组两个字的返回数据。</summary>
        /// <param name="send">驱动构造的 Memobus 核心请求。</param>
        /// <returns>保留原始主子功能码并附加四字节数据的内存响应。</returns>
        public override OResult<byte[]> ReadFromCoreServer(byte[] send)
        {
            Command = send;
            byte[] response = new byte[(send[3] is 9 or 10 ? 8 : 5) + 4];
            send.AsSpan(0, 4).CopyTo(response);
            return OResult.CreateSuccessResult(response);
        }

        /// <summary>复用内存响应，覆盖异步客户端自己的参数提取和命令构造步骤。</summary>
        /// <param name="send">异步路径构造的核心请求。</param>
        /// <returns>已完成的传输任务，不接触真实设备。</returns>
        public override Task<OResult<byte[]>> ReadFromCoreServerAsync(byte[] send) =>
            Task.FromResult(ReadFromCoreServer(send));
    }
}
