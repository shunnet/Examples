using Snet.Driver.Core.Address;
using Snet.Driver.Profinet.Omron;
using Snet.Driver.Robot.FANUC;

namespace Snet.Core.Samples;

/// <summary>
/// 用固定设备码、地址和位偏移验证混合大小写。直接调用驱动，避免组包器预先转大写后掩盖单读错误。
/// </summary>
internal static class PackerMixedCaseDriverRegression
{
    /// <summary>逐个复现扩区回环中的 ZR、CIO、SD、AI 和 AQ，并核对横河 TN、CN，检查同一解析分支上的计数器与位设备。</summary>
    /// <param name="check">样例入口的断言回调，每个输入使用一条独立断言。</param>
    public static void Run(Action<bool, string> check)
    {
        foreach (var (name, code, start) in new[] { ("Tn100", 33, 100), ("tN12", 33, 12), ("cN5", 49, 5), ("Cn23", 49, 23) })
        {
            var address = YokogawaLinkAddress.ParseFrom(name, 1);
            check(address.IsSuccess && address.Content.DataCode == code && address.Content.AddressStart == start,
                $"横河 {name} 必须匹配双字母设备码 {code}，不能回退到 T 或 C 位区");
        }

        foreach (string name in new[] { "ZR335", "zR335", "Zr335", "zr335" })
        {
            var address = McAddressData.ParseMelsecFrom(name, 1, false);
            check(address.IsSuccess && address.Content.McDataType.DataCode == 176 && address.Content.AddressStart == 335,
                $"三菱 {name} 以十进制解析 ZR 设备编号，不能退回 Z 区");
        }

        foreach (var (name, bit, code, start) in new[]
        {
            ("sD1096", false, 161, 1096), ("Sd20", false, 161, 20), ("sM21", true, 148, 21),
            ("tS9", true, 153, 9), ("Tc9", true, 152, 9), ("cS12", true, 157, 12), ("Cc12", true, 156, 12)
        })
        {
            var address = VigorAddress.ParseFrom(name, 1, bit);
            check(address.IsSuccess && address.Content.DataCode == code && address.Content.AddressStart == start,
                $"丰炜 {name} 匹配完整的双字符区域码 {code}，保留点号 {start}");
        }

        foreach (var (name, bit, code, start) in new[]
        {
            ("aI2894", false, 10, 2894), ("aQ1291", false, 12, 1291), ("Ai3", false, 10, 3),
            ("Aq4", false, 12, 4), ("sDi8", true, 72, 8), ("RdI12", true, 72, 5012)
        })
        {
            var address = FanucHelper.AnalysisFanucAddress(name, bit);
            check(address.IsSuccess && address.Content1 == code && address.Content2 == start,
                $"FANUC {name} 必须落在设备 {code} 的 {start}，不能被首字母分支截获");
        }

        foreach (var (name, code, word, offset) in new[]
        {
            ("ciO1929.05", 48, 1929, 5), ("cIo0.15", 48, 0, 15), ("TiM4", 9, 4, 0), ("CnT5", 9, 32773, 0),
            ("wR17", 49, 17, 0), ("Hr20", 50, 20, 0), ("aR7", 51, 7, 0), ("dM21.9", 2, 21, 9)
        })
        {
            var result = OmronFinsNetHelper.BuildReadCommand(OmronPlcType.CSCJ, name, 1, true);
            check(result.IsSuccess && result.Content is [var frame] && frame.Length == 8 && frame[2] == code
                && (frame[3] << 8 | frame[4]) == word && frame[5] == offset,
                $"FINS {name} 应发送区域 {code}、字号 {word}、位号 {offset}");
        }

        check(!FanucHelper.AnalysisFanucAddress("aK2", false).IsSuccess
            && !OmronFinsAddress.ParseFrom("ciP2").IsSuccess && !VigorAddress.ParseFrom("sP2", 1, false).IsSuccess,
            "只放开已支持设备码的大小写组合，未定义的相邻前缀仍然失败");
    }
}
