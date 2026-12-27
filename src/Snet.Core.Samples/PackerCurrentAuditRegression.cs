using Snet.Core.handler;
using Snet.Core.packer;
using Snet.Driver;
using Snet.Driver.Core.Address;
using Snet.Driver.ModBus;
using Snet.Driver.Profinet.Beckhoff.Helper;
using Snet.Driver.Profinet.Cimon.Helper;
using Snet.Driver.Profinet.GE;
using Snet.Driver.Profinet.Melsec.Helper;
using Snet.Driver.Profinet.Siemens;
using Snet.Driver.Profinet.Vigor;
using Snet.Driver.Profinet.Vigor.Helper;
using Snet.Model.data;
using Snet.Model.@enum;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text;

namespace Snet.Core.Samples;

/// <summary>2026年10月29日全协议复查回归，独立比较原生文本读取、命令字段边界及批首解析结果。</summary>
internal static class PackerCurrentAuditRegression
{
    /// <summary>运行新增缺陷回归，沿用样例入口的断言计数和非零失败退出码。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    internal static void Run(Action<bool, string> assert)
    {
        Console.WriteLine("--- 2026-10-29 原生单位与报文字段回归 ---");
        VerifyVigorText(assert);
        VerifyAddressFields(assert);
        VerifyCanonicalHeads(assert);
        VerifyModbusBits(assert);
        VerifyS7WordOnlyAreas(assert);
        VerifyWireTruncation(assert);
        VerifyReadRouting(assert);
        VerifyFamilyNamesAndXinJeHeads(assert);
        VerifyAdsWireCoordinates(assert);
    }

    /// <summary>
    /// 验证数字或组合名称不能误选协议族，并用 Internal 与 XD 两条驱动路径检查信捷批首。
    /// 规范化只作用于读请求，批内模型与输入点均须保留原名。
    /// </summary>
    /// <param name="assert">记录各入口的路由、物理地址和偏移校验结果，失败时输出原始输入。</param>
    private static void VerifyFamilyNamesAndXinJeHeads(Action<bool, string> assert)
    {
        var handler = new PackerHandler();
        var source = new Address(new List<AddressDetails> { new("D100", DataType.Short) });
        foreach (string name in new[] { "0", " 1 ", "+2", "Modbus,Mitsubishi", "Siemens,Siemens" })
        {
            assert(PackerFactory.GetPacker(name) is null && !PackerHandler.CanAutoPack(name),
                $"协议名 {name} 不能按数字或按位或结果选择组包器");
            assert(handler.AddressAutoPack(source, name) is null
                && handler.AddressAutoPackAsync(source, name).GetAwaiter().GetResult() is null
                && ReferenceEquals(handler.AddressAutoPackOrPassthrough(source, name), source)
                && ReferenceEquals(handler.AddressAutoPackOrPassthroughAsync(source, name).GetAwaiter().GetResult(), source),
                $"协议名 {name} 的同步、异步入口应执行各自的未命中契约");
        }
        foreach (var family in PackerFactory.GetRegisteredFamilies())
            assert(ReferenceEquals(PackerFactory.GetPacker(" " + family.ToString().ToLowerInvariant() + " "), PackerFactory.GetPacker(family)),
                $"{family} 兼容名称两端空白和大小写");
        foreach (var (head, expected) in new[] { ("Id10", "20490"), ("qD10", "24586"), ("hD10", "41098"), ("sd10", "28682") })
        {
            var first = new AddressDetails(head, DataType.Short);
            var next = new AddressDetails(head[..2].ToUpperInvariant() + "11", DataType.Short);
            var batch = Pack(ProtocolFamily.XinJE, next, first).Single();
            var native = XinJEAddress.ParseFrom(batch.AddressName, 1);
            var xd = Snet.Driver.Profinet.XINJE.XinJEHelper.PraseXinJEAddress(
                Snet.Driver.Profinet.XINJE.XinJESeries.XD, batch.AddressName, 3);
            assert(native.IsSuccess && native.Content.AddressStart == 10 && xd.IsSuccess && xd.Content == expected
                && first.AddressName == head && batch.AddressExtendParam is List<BytesModel> models && models.Count == 2
                && models[0].Address == head && models[0].StartBit == 0 && models[1].StartBit == 2,
                $"信捷 {head} 批首可由 Internal 和 XD 路由，原始名称及相邻字偏移不变");
        }
    }

    /// <summary>
    /// 检查 ADS 两个消费入口的共同寻址范围。旧驱动按八进制提取前导零组号，
    /// AdsRouter 按十进制读取，存在歧义时不得与合法内存组合批。位地址还需计入 I/Q 区基址。
    /// </summary>
    /// <param name="assert">校验原生 IndexGroup、位偏移及越界时保留的原始点位。</param>
    private static void VerifyAdsWireCoordinates(Action<bool, string> assert)
    {
        var legacy = AdsHelper.AnalysisAddress("ig=016416;100", false);
        assert(legacy.IsSuccess && legacy.Content1 == Convert.ToUInt32("016416", 8) && legacy.Content1 != 16416,
            "ADS 原生旧驱动把 016416 解释为八进制，不能按十进制内存组处理");
        foreach (string name in new[] { "ig=016416;100", "ig=061472;100", "ig=061488;100", "ig= 16416;100", "IG=0x4020 ;100" })
        {
            var point = new AddressDetails(name, DataType.Short);
            var valid = new AddressDetails("ig=16416;102", DataType.Short);
            var result = Pack(ProtocolFamily.Beckhoff, point, valid);
            assert(result.Count == 2 && result.Any(a => ReferenceEquals(a, point)) && result.Any(a => IsBatch(a) && a.AddressName == "IG=16416;102"),
                $"ADS 组号 {name} 含歧义前导零或空白，不能改变合法邻点的路由");
        }
        foreach (var (prefix, bias) in new[] { ("M", 0), ("I", 128000), ("Q", 256000) })
        {
            long lastByte = uint.MaxValue / 8L - bias;
            var last = new AddressDetails($"{prefix}{lastByte}.7", DataType.Bool);
            var beyond = new AddressDetails($"{prefix}{lastByte + 1}.0", DataType.Bool);
            var end = AdsHelper.AnalysisAddress(last.AddressName, true);
            var result = Pack(ProtocolFamily.Beckhoff, last, beyond);
            assert(end.IsSuccess && end.Content2 == uint.MaxValue && result.Any(IsBatch) && result.Any(a => ReferenceEquals(a, beyond)),
                $"ADS {prefix} 位偏移须计入区域基址，最高位可读，下一位不能回绕");
            assert(IsBatch(Pack(ProtocolFamily.Beckhoff, new AddressDetails($"{prefix}{lastByte + 1}", DataType.Short)).Single()),
                $"ADS {prefix} 字节地址不受位偏移上限误伤");
        }
    }

    /// <summary>用相邻合法点检查定长报文字段和读路由，验证不能表示的地址保留原对象，避免影响同批其他点。</summary>
    /// <param name="assert">沿用全量样例入口的断言计数，失败时附带协议和点名。</param>
    private static void VerifyReadRouting(Action<bool, string> assert)
    {
        foreach (var (family, name, type) in new (ProtocolFamily, string, DataType)[]
        {
            (ProtocolFamily.Fatek, "RC10000", DataType.Short), (ProtocolFamily.Fatek, "M10000", DataType.Bool),
            (ProtocolFamily.MitsubishiFx, "X10000", DataType.Bool), (ProtocolFamily.MitsubishiFx, "TS1000", DataType.Bool),
            (ProtocolFamily.MitsubishiFx, "s= 1;D0", DataType.Short), (ProtocolFamily.Toyota, "prg= 1;K0", DataType.Short),
            (ProtocolFamily.Fuji_SPB, "D10000", DataType.Short), (ProtocolFamily.Fuji_SPB, "M10000.4", DataType.Bool),
            (ProtocolFamily.Fuji_SPB, "m100", DataType.Bool), (ProtocolFamily.Fuji_SPB, "Tc100", DataType.Bool),
            (ProtocolFamily.Modbus, "file=1;10H", DataType.Short), (ProtocolFamily.Modbus, "10;file=1", DataType.Short),
            (ProtocolFamily.Modbus, "file=1;file=2;10", DataType.Int), (ProtocolFamily.Modbus, "file= 1;10", DataType.Short),
            (ProtocolFamily.Modbus, " x=3;s=1;1995", DataType.Short),
            (ProtocolFamily.Modbus, "10.1;s=2", DataType.Bool), (ProtocolFamily.Modbus, "10;format=DCBA", DataType.Int),
            (ProtocolFamily.Modbus, "format=ABCD;format=DCBA;10", DataType.Int), (ProtocolFamily.Modbus, "format= DCBA;10", DataType.Int),
            (ProtocolFamily.Omron, "EMB0.1", DataType.Short), (ProtocolFamily.Omron, "CF1", DataType.Short),
            (ProtocolFamily.Panasonic, "DT99999", DataType.Short), (ProtocolFamily.Panasonic, "K10000", DataType.Short)
        })
        {
            var point = new AddressDetails(name, type);
            assert(ReferenceEquals(point, Pack(family, point).Single()), $"{family} 的 {name}/{type} 无法保持直接读取语义，保留原点");
        }
        foreach (var (family, name, type) in new (ProtocolFamily, string, DataType)[]
        {
            (ProtocolFamily.Fatek, "D10000", DataType.Short), (ProtocolFamily.Fatek, "RT9999", DataType.Short),
            (ProtocolFamily.MitsubishiFx, "X7777", DataType.Bool), (ProtocolFamily.MitsubishiFx, "D10000", DataType.Short),
            (ProtocolFamily.Fuji_SPB, "M65535", DataType.Bool), (ProtocolFamily.Fuji_SPB, "D9999", DataType.Short),
            (ProtocolFamily.Fuji_SPB, "m100.1", DataType.Bool), (ProtocolFamily.Omron, "EMA.100", DataType.Short),
            (ProtocolFamily.Modbus, "s=010;10", DataType.Short), (ProtocolFamily.Panasonic, "DT99998", DataType.Short)
        })
            assert(IsBatch(Pack(family, new AddressDetails(name, type)).Single()), $"{family} 合法边界 {name}/{type} 仍可组包");

        foreach (var (family, first, next) in new[] {
            (ProtocolFamily.Toyota, "prg=010;K100", "prg=10;K101"),
            (ProtocolFamily.Modbus, "file=010;100", "file=10;101"),
            (ProtocolFamily.Modbus, "s=010;file=1;100", "s=10;file=1;101") })
            assert(Pack(family, new(first, DataType.Short), new(next, DataType.Short)).Count == 2,
                $"{family} 原生八进制路由 010 与十进制 10 隔离");
        var limits = Pack(ProtocolFamily.Panasonic, new("DT99996", DataType.Short), new("DT99998", DataType.Short));
        assert(limits.Count == 2 && limits.All(IsBatch), "松下按批首可编码的结束字号拆批，两次独立读取都能成功");
        var upper = Snet.Driver.Profinet.Fuji.FujiSPBHelper.BuildReadBoolCommand(1, "M100", 1);
        var lower = Snet.Driver.Profinet.Fuji.FujiSPBHelper.BuildReadBoolCommand(1, "m100", 1);
        assert(upper.IsSuccess && lower.IsSuccess && !upper.Content.SequenceEqual(lower.Content)
            && upper.ErrorCode == 4 && lower.ErrorCode == 0, "富士 SPB 原生大小写选择字 6 位 4 和字 100 位 0");
        var program = ToyoPucAddress.ParseFrom("prg=010;K100", 1, false);
        assert(program.IsSuccess && program.Content.PRG == 8, "Toyo 原生参数提取把 010 解作程序 8");
    }

    /// <summary>比较生产 Driver 的同步、异步 ReadString 与组包解码，覆盖普通字和32位计数器，数据按实际设备坐标生成。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyVigorText(Action<bool, string> assert)
    {
        using var device = new AuditVigorDevice();
        foreach (string first in new[] { "D100", "C100", "C200", "C300" })
            foreach (var encoding in new[] { EncodingType.UTF8, EncodingType.Unicode })
            {
                string next = first[0] + (int.Parse(first[1..]) + 1).ToString();
                var points = new[] { new AddressDetails(first, DataType.String, 4, encoding), new AddressDetails(next, DataType.String, 2, encoding) };
                var batch = Pack(ProtocolFamily.Vigor, points).Single();
                var models = (List<BytesModel>)batch.AddressExtendParam!;
                Encoding codec = encoding == EncodingType.Unicode ? Encoding.Unicode : Encoding.UTF8;
                var response = device.Read(batch.AddressName, batch.Length);
                var decoded = new BytesHandler().Transform(response.Content, DateTime.Now, models);
                var values = (ConcurrentDictionary<string, AddressValue>)decoded.ResultData!;
                var asyncDecoded = new BytesHandler().TransformAsync(response.Content, DateTime.Now, models).GetAwaiter().GetResult();
                var asyncValues = (ConcurrentDictionary<string, AddressValue>)asyncDecoded.ResultData!;
                foreach (var point in points)
                {
                    var direct = device.ReadString(point.AddressName, point.Length, codec);
                    var asyncDirect = device.ReadStringAsync(point.AddressName, point.Length, codec).GetAwaiter().GetResult();
                    assert(decoded.Status && direct.IsSuccess && Equals(values.Values.Single(v => v.AddressName == point.AddressName).ResultValue, direct.Content),
                        $"Vigor {point.AddressName}/{encoding} 组包文本与原生 ReadString 完全一致");
                    assert(asyncDecoded.Status && asyncDirect.IsSuccess && Equals(asyncValues.Values.Single(v => v.AddressName == point.AddressName).ResultValue, asyncDirect.Content),
                        $"Vigor {point.AddressName}/{encoding} 异步组包文本与原生 ReadStringAsync 完全一致");
                }
            }
        var oversized = new AddressDetails("C200", DataType.String, 4);
        var limited = PackerFactory.GetPacker(ProtocolFamily.Vigor)!.Pack(new Address(oversized), 8, DataFormat.ABCD)!;
        assert(ReferenceEquals(limited.AddressArray.Single(), oversized), "Vigor C200 文本需16字节，8字节上限时完整透传原点");
        var command = VigorVsHelper.BuildReadCommand(0, "C200", 4, false);
        assert(command.IsSuccess && command.Content.Count == 1 && command.Content[0][6] == 173 && command.Content[0][10] == 4,
            "Vigor 真实命令 DataCode173 的数量4表示四个32位计数器，不是四个16位字");
    }

    /// <summary>校验报文实际字段可表达的最大地址及其下一项；非法点必须保留对象身份，不污染相邻合法批。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyAddressFields(Action<bool, string> assert)
    {
        var cases = new (ProtocolFamily Family, string Last, string Overflow, DataType Type)[]
        {
            (ProtocolFamily.Siemens, "M2097151.7", "M2097152", DataType.Bool),
            (ProtocolFamily.Siemens, "DB1.DBB2097151", "DB1.DBB2097152", DataType.Byte),
            (ProtocolFamily.Mitsubishi, "D999999", "D1000000", DataType.Short),
            (ProtocolFamily.Mitsubishi, "WFFFFFF", "W1000000", DataType.Short),
            (ProtocolFamily.Mitsubishi, "ZR16777215", "ZR16777216", DataType.Short),
            (ProtocolFamily.Mitsubishi, "M999999", "M1000000", DataType.Bool),
            (ProtocolFamily.Keyence, "DM999999", "DM1000000", DataType.Short),
            (ProtocolFamily.Keyence, "EM899999", "EM900000", DataType.Short),
            (ProtocolFamily.Keyence, "ZRFFFFFF", "ZR1000000", DataType.Short),
            (ProtocolFamily.Keyence, "ZF16777215", "ZF16777216", DataType.Short),
            (ProtocolFamily.GE, "R65536", "R65537", DataType.Short),
            (ProtocolFamily.GE, "M65536", "M65537", DataType.Bool),
            (ProtocolFamily.Toyota, "DEFFF", "DF000", DataType.Short),
            (ProtocolFamily.Toyota, "EB1FFFF", "EB20000", DataType.Short),
            (ProtocolFamily.Toyota, "prg=255;K100", "prg=256;K100", DataType.Short),
            (ProtocolFamily.Vigor, "R999999", "R1000000", DataType.Short),
            (ProtocolFamily.Vigor, "D1008999", "D1009000", DataType.Short),
            (ProtocolFamily.Cimon, "D999999", "D1000000", DataType.Short),
        };
        foreach (var c in cases)
        {
            var p = PackerFactory.GetPacker(c.Family)!;
            var invalid = new AddressDetails(c.Overflow, c.Type) { AddressExtendParam = new object() };
            var output = Pack(c.Family, new(c.Last, c.Type), invalid);
            assert(p.ParseAddress(c.Last).ByteIndex >= 0 && output.Any(IsBatch), $"{c.Family} 报文字段末端 {c.Last} 仍能组包");
            assert(p.ParseAddress(c.Overflow).ByteIndex < 0 && output.Any(v => ReferenceEquals(v, invalid)),
                $"{c.Family} 超出字段 {c.Overflow} 原样保留，禁止截断或回绕后合批");
        }
        foreach (var (prefix, last, cv) in new[] { ("CNT", 32767, false), ("IR", 65279, false),
            ("DR", 65023, false), ("AR", 62719, true), ("A", 62719, true) })
        {
            var legal = new AddressDetails(prefix + last, DataType.Short);
            var beyond = new AddressDetails(prefix + (last + 1), DataType.Short);
            var native = OmronFinsAddress.ParseFrom(beyond.AddressName, 1, cv
                ? Snet.Driver.Profinet.Omron.OmronPlcType.CV : Snet.Driver.Profinet.Omron.OmronPlcType.CSCJ);
            var bytes = Snet.Driver.Profinet.Omron.OmronFinsNetHelper.BuildReadCommand(native.Content, 1, false);
            var result = Pack(ProtocolFamily.Omron, legal, beyond);
            assert(native.Content.AddressStart / 16 == 65536 && bytes[3] == 0 && bytes[4] == 0
                && result.Any(IsBatch) && result.Any(b => ReferenceEquals(b, beyond)), $"FINS {prefix} 区基址叠加后禁止回绕到字号 0");
        }
        // 同一套 Packer 对接 XC、XD 和内部协议；用各系列真实翻译器独立确定物理寄存器的最后一项。
        foreach (var (series, code, last) in new[] {
            (Snet.Driver.Profinet.XINJE.XinJESeries.XC, "D", 57151),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XC, "T", 53247),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XC, "C", 51199),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XD, "SD", 36863),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XD, "SFD", 6975),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XD, "ID", 71999),
            (Snet.Driver.Profinet.XINJE.XinJESeries.XD, "QD", 67903) })
        {
            var point = new AddressDetails(code + (last + 1), DataType.Short);
            var translated = Snet.Driver.Profinet.XINJE.XinJEHelper.PraseXinJEAddress(series, point.AddressName, 3);
            // 65534 起读 Short 组包后会按两个字下发，恰好读到 65535。
            // 65535 仍可原生单读一个字，但不能当作两个字的字节批；65536 则连起点都无法编码。
            var safe = new AddressDetails(code + (last - 1), DataType.Short);
            var terminal = new AddressDetails(code + last, DataType.Short);
            var result = Pack(ProtocolFamily.XinJE, point, terminal, safe);
            assert(translated.IsSuccess && translated.Content == "65536" && result.Count == 3
                && result.Any(b => b.AddressName == safe.AddressName && IsBatch(b) && b.Length == 2)
                && result.Any(b => ReferenceEquals(b, terminal)) && result.Any(b => ReferenceEquals(b, point)),
                $"信捷 {series}/{code} 从 65534 组包恰好到末字，65535 和越界点均保留原始读取");
        }
        // T/C 的元素编号仍按 24 位字段校验（仅解析诊断；组包一律降级，见 VerifyS7WordOnlyAreas）
        var s7 = PackerFactory.GetPacker(ProtocolFamily.Siemens)!;
        foreach (string area in new[] { "T", "C" })
            assert(s7.ParseAddress(area + "16777215").ByteIndex >= 0 && s7.ParseAddress(area + "16777216").ByteIndex < 0,
                $"S7 {area} 元素号按 24 位字段校验，超出一位即拒绝");
        foreach (string name in new[] { "T1.0", "C1.0" })
        {
            var point = new AddressDetails(name, DataType.Short);
            assert(ReferenceEquals(Pack(ProtocolFamily.Siemens, point).Single(), point), $"S7 {name} 的 Driver 点号规则不同于纯元素编号，不合入普通 T/C 批");
        }
        var ge = GeHelper.BuildReadCommand("R65536", 2, false);
        var wrapped = GeHelper.BuildReadCommand("R65537", 2, false);
        assert(ge.IsSuccess && wrapped.IsSuccess && ge.Content[44] == 255 && ge.Content[45] == 255 && wrapped.Content[44] == 0 && wrapped.Content[45] == 0,
            "GE 真实命令证明16位地址字段溢出回绕，Packer 必须在合批前拒绝");
    }

    /// <summary>对 Packer 接受的混合大小写地址运行真实 Driver 解析器，确保批首合法且模型保留原始地址。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyCanonicalHeads(Action<bool, string> assert)
    {
        foreach (var c in new (ProtocolFamily Family, string Address, Func<string, bool> Valid)[]
        {
            (ProtocolFamily.GE, "Ai100", a => GeSRTPAddress.ParseFrom(a, 2, false).IsSuccess),
            (ProtocolFamily.GE, "aQ100", a => GeSRTPAddress.ParseFrom(a, 2, false).IsSuccess),
            (ProtocolFamily.GE, "sA100", a => GeSRTPAddress.ParseFrom(a, 2, false).IsSuccess),
            (ProtocolFamily.Vigor, "Sd100", a => VigorAddress.ParseFrom(a, 2, false).IsSuccess),
            (ProtocolFamily.Beckhoff, "Ig=0x4020;100", a => AdsHelper.AnalysisAddress(a, false).IsSuccess),
            (ProtocolFamily.Cimon, "d100", CanBuildCimonRead),
        })
        {
            var type = c.Address == "sA100" ? DataType.Bool : DataType.Short;
            var batch = Pack(c.Family, new AddressDetails(c.Address, type)).Single();
            assert(IsBatch(batch) && c.Valid(batch.AddressName) && ((List<BytesModel>)batch.AddressExtendParam!).Single().Address == c.Address,
                $"{c.Family} {c.Address} 批首符合 Driver 大小写要求，原点名称保留");
        }
    }

    /// <summary>沿生产 ReadBool 路径核对四种全局字节序，避免组包器固定交换寄存器字节而改变单点读取结果。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyModbusBits(Action<bool, string> assert)
    {
        using var device = new AuditModbusDevice();
        foreach (DataFormat format in new[] { DataFormat.ABCD, DataFormat.BADC, DataFormat.CDAB, DataFormat.DCBA })
        {
            device.DataFormat = (Snet.Driver.Core.DataFormat)format;
            var points = new[] { 0, 7, 8, 15 }.Select(bit => new AddressDetails("100." + bit, DataType.Bool)).ToList();
            var batch = PackerFactory.GetPacker(ProtocolFamily.Modbus)!.Pack(new Address(points), 0, format)!.AddressArray.Single();
            var models = (List<BytesModel>)batch.AddressExtendParam!;
            var response = device.Read(batch.AddressName, batch.Length).Content;
            var result = new BytesHandler().Transform(response, DateTime.Now, models);
            var values = (ConcurrentDictionary<string, AddressValue>)result.ResultData!;
            var asyncResult = new BytesHandler().TransformAsync(response, DateTime.Now, models).GetAwaiter().GetResult();
            var asyncValues = (ConcurrentDictionary<string, AddressValue>)asyncResult.ResultData!;
            foreach (var point in points)
            {
                var direct = device.ReadBool(point.AddressName);
                var asyncDirect = device.ReadBoolAsync(point.AddressName).GetAwaiter().GetResult();
                assert(direct.IsSuccess && Equals(values.Values.Single(v => v.AddressName == point.AddressName).ResultValue, direct.Content),
                    $"Modbus {format}/{point.AddressName} 组包位值与生产 ReadBool 一致");
                assert(asyncDirect.IsSuccess && Equals(asyncValues.Values.Single(v => v.AddressName == point.AddressName).ResultValue, asyncDirect.Content),
                    $"Modbus {format}/{point.AddressName} 异步组包位值与生产 ReadBoolAsync 一致");
            }
        }
        foreach (var point in new[]
        {
            new AddressDetails("x=3;100", DataType.Bool), new AddressDetails("x=4;100", DataType.Bool),
            new AddressDetails("file=1;100", DataType.Bool), new AddressDetails("format=BADC;100.1", DataType.Bool),
            new AddressDetails("format=BADC;100", DataType.Short), new AddressDetails("format=BADC;100", DataType.String, 4),
            new AddressDetails("100.1", DataType.Int), new AddressDetails("file=1;100.1", DataType.Short)
        })
            assert(ReferenceEquals(Pack(ProtocolFamily.Modbus, point).Single(), point),
                $"Modbus {point.AddressName}/{point.AddressDataType} 不将不兼容原生类型读取伪装为成功批");
        var oldModel = new BytesModel("100.0", "", 0, 2, DataType.Bool, boolIndex: 8);
        var rawPoint = new AddressDetails("100", DataType.ByteArray, 2) { AddressExtendParam = new List<BytesModel> { oldModel } };
        var rawOutput = PackerFactory.GetPacker(ProtocolFamily.Modbus)!.Pack(new Address(rawPoint), 0, DataFormat.BADC)!;
        assert(ReferenceEquals(rawOutput.AddressArray.Single(), rawPoint) && oldModel.BoolIndex == 8,
            "Modbus 字节序修正不修改原样透传点的历史扩展模型");
    }

    /// <summary>
    /// 校验 S7 T/C/AI/AQ 一律单点读取：Driver 对这些区的多元素响应解析不可靠（定时器 5 字节/计数器 3 字节元素靠“能否被 3 整除”猜测，
    /// 元素数为 3 的倍数的定时器解出错值；膨胀后的响应超过 PDU 时整批失败；AI/AQ 奇数字节批抛越界异常），
    /// 回环 S7 服务端对真实命令的逐长度探测见 PackerLoopbackRegression。
    /// </summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyS7WordOnlyAreas(Action<bool, string> assert)
    {
        foreach (string region in new[] { "T", "C", "AI", "AQ" })
        {
            foreach (var point in new[]
            {
                new AddressDetails(region + "100", DataType.Byte), new AddressDetails(region + "100", DataType.Short),
                new AddressDetails(region + "100", DataType.Int), new AddressDetails(region + "100", DataType.String, 3),
                new AddressDetails(region + "100", DataType.String, 4)
            })
                assert(ReferenceEquals(Pack(ProtocolFamily.Siemens, point).Single(), point),
                    $"S7 {region} {point.AddressDataType}/{point.Length} 保留原生单点读取，不合入多元素批");
            var pair = Pack(ProtocolFamily.Siemens, new AddressDetails(region + "100", DataType.Short), new AddressDetails(region + "101", DataType.Short));
            assert(pair.Count == 2 && pair.All(a => !IsBatch(a)), $"S7 {region} 相邻两点也不合批");
        }
        assert(IsBatch(Pack(ProtocolFamily.Siemens, new AddressDetails("M100", DataType.String, 3)).Single()),
            "S7 普通字节内存仍支持奇数字节文本");
        foreach (string region in new[] { "M", "I", "Q", "V" })
            assert(IsBatch(Pack(ProtocolFamily.Siemens, new AddressDetails(region + "100", DataType.Short), new AddressDetails(region + "104", DataType.Int))[0]),
                $"S7 {region} 字节内存继续组包");
    }

    /// <summary>使用真实命令生成器独立证明字段截断和数量取整，避免测试只复述 Packer 自己定义的上限。</summary>
    /// <param name="assert">接收断言结果及中文说明的回调。</param>
    private static void VerifyWireTruncation(Action<bool, string> assert)
    {
        var mcDecimal = McAddressData.ParseMelsecFrom("D1000000", 1, false).Content;
        var mcHex = McAddressData.ParseMelsecFrom("ZR16777216", 1, false).Content;
        var keyence = McAddressData.ParseKeyenceFrom("EM900000", 1, false).Content;
        assert(Encoding.ASCII.GetString(McAsciiHelper.BuildAsciiReadMcCoreCommand(mcDecimal, false), 10, 6) == "100000",
            "三菱真实 ASCII 命令将七位十进制地址截为前六位，不能继续自动合批");
        assert(McBinaryHelper.BuildReadMcCoreCommand(mcHex, false).Skip(4).Take(3).All(b => b == 0),
            "三菱真实 Binary 命令的24位地址溢出到零");
        assert(Encoding.ASCII.GetString(McAsciiHelper.BuildAsciiReadMcCoreCommand(keyence, false), 10, 6) == "100000",
            "基恩士 EM 先加100000后再进入六位 ASCII 字段，不能只检查输入数字");
        foreach (string area in new[] { "T", "C", "AI", "AQ" })
        {
            var parsed = S7AddressData.ParseFrom(area + "100", 3).Content;
            var command = SiemensS7Net.BuildReadCommand(new[] { parsed }, 1).Content;
            assert(command[23] == 0 && command[24] == 1,
                $"S7 {area} 真实命令将3字节编码为1个字，Packer 奇数文本必须保留直接读取");
        }
        var badModifier = ModbusInfo.BuildReadModbusCommand("format=BADC;100", 1, 1, true, 3);
        assert(!badModifier.IsSuccess, "Modbus 真实原始读命令不接受 format=，仅支持的数值类型可剥除该修饰符");
        assert(!ModbusInfo.BuildReadModbusCommand("100.1", 2, 1, true, 3).IsSuccess,
            "Modbus 真实字读命令不能解析点号，非Bool点必须保留原始读取契约");
    }

    /// <summary>只调用生产 CIMON 内部命令生成器，验证大小写要求，不连接 PLC。</summary>
    /// <param name="address">待验证的生产批首地址。</param>
    /// <returns>生产命令生成器认可该地址时为真。</returns>
    private static bool CanBuildCimonRead(string address)
    {
        var builder = typeof(CimonHelper).GetMethod("PackReadWriteCommand", BindingFlags.Static | BindingFlags.NonPublic)!;
        return ((OResult<byte[]>)builder.Invoke(null, new object?[] { (byte)1, (byte)82, address, 1, null })!).IsSuccess;
    }

    /// <summary>通过生产组包入口构造批次，使用显式大上限暴露仅默认长度测试看不到的边界。</summary>
    /// <param name="family">协议模式。</param>
    /// <param name="points">原始点位集合。</param>
    /// <returns>全部优化批和原样透传点。</returns>
    private static List<AddressDetails> Pack(ProtocolFamily family, params AddressDetails[] points) =>
        PackerFactory.GetPacker(family)!.Pack(new Address(points.ToList()), 10000, DataFormat.ABCD)!.AddressArray;

    /// <summary>通过模型和类型识别优化批，避免把原样点误当成优化成功。</summary>
    /// <param name="point">组包输出点。</param>
    /// <returns>携带生产解包模型的字节批时为真。</returns>
    private static bool IsBatch(AddressDetails point) => point.AddressDataType == DataType.ByteArray && point.AddressExtendParam is List<BytesModel>;
}

/// <summary>仅替代通信层的离线 Vigor 夹具，保留生产 ReadString、ReadStringAsync 和文本变换；不打开网络或串口。</summary>
internal sealed class AuditVigorDevice : VigorSerialOverTcp
{
    /// <summary>根据生产地址解析器选择16/32位元素，生成稳定的字节内容；与 Packer 模型无依赖。</summary>
    /// <param name="address">生产文本读取传入的原始地址。</param>
    /// <param name="length">原始 Driver 读取的元素数。</param>
    /// <returns>指定设备坐标起连续元素的响应字节；解析失败时返回 Driver 错误。</returns>
    public override OResult<byte[]> Read(string address, ushort length)
    {
        var parsed = VigorAddress.ParseFrom(address, length, false);
        if (!parsed.IsSuccess) return OResult.CreateFailedResult<byte[]>(parsed);
        int width = parsed.Content.DataCode == 173 ? 4 : 2;
        return OResult.CreateSuccessResult(Enumerable.Range(0, length * width)
            .Select(i => (byte)('A' + (parsed.Content.AddressStart * width + i) % 26)).ToArray());
    }

    /// <summary>复用同一离线存储响应，让生产异步文本读取完成原有解码路径。</summary>
    /// <param name="address">生产异步文本读取传入的地址。</param>
    /// <param name="length">读取元素数。</param>
    /// <returns>已完成的离线响应任务。</returns>
    public override Task<OResult<byte[]>> ReadAsync(string address, ushort length) => Task.FromResult(Read(address, length));
}

/// <summary>替代 Modbus 通信读取，ReadBool 及其字节序判断仍由生产 Driver 执行；固定两个字节故意使用不同位模式。</summary>
internal sealed class AuditModbusDevice : ModbusTcpNet
{
    /// <summary>返回高字节最低位置位、低字节最高位置位的寄存器，以区分是否交换字节。</summary>
    /// <param name="address">原生位读取传入的无点号寄存器地址。</param>
    /// <param name="length">请求寄存器数量。</param>
    /// <returns>长度匹配原生字读取的固定响应。</returns>
    public override OResult<byte[]> Read(string address, ushort length) =>
        OResult.CreateSuccessResult(Enumerable.Range(0, length * 2).Select(i => (byte)(i % 2 == 0 ? 1 : 128)).ToArray());

    /// <summary>为生产异步位读取提供相同寄存器响应，不创建外部连接。</summary>
    /// <param name="address">寄存器地址。</param>
    /// <param name="length">请求寄存器数量。</param>
    /// <returns>已完成的离线响应任务。</returns>
    public override Task<OResult<byte[]>> ReadAsync(string address, ushort length) => Task.FromResult(Read(address, length));
}
