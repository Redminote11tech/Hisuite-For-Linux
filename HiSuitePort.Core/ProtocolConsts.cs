namespace HiSuitePort.Core;

/// <summary>Wire constants transcribed verbatim from the decompiled agent
/// (o0/c.java, o0/i0.java, com/huawei/hisuite/*). See ../PROTOCOL.md.</summary>
public static class ProtocolConsts
{
    public const int DevicePort = 9987;

    public const byte FlagEncrypted = 0x01;   // body AES-CBC/PKCS7 + 16B IV
    public const byte FlagAuth = 0x02;        // 64-byte ascii-hex HMAC trailer

    public const int MaxBody = 20_971_520;    // i0.d() length bound
    public const int MacBodyPrefix = 260;     // only body[:260] is MACed
    public const int StreamBlock = 8192;      // f0.java chunk size

    public const string AtSetProto = "AT^SETPROTO";
    public const string AtSetStream = "AT^SETSTREAM";
    public const string AtOk = "\r\nOK\r\n";

    // AuthWb strings (spellings verbatim from the decompile)
    public const string AuthRequset = "REQ AUTHENTICREQUSET";
    public const string AuthPcIdent = "REQ AUTHENTICPCIDENT";
    public const string AuthRes = "REQ AUTHENTICRES1000";
    public const string AuthConfirm = "REQ AUTHENTICCONFIRM";
    public const string AuthAbort = "REQ AUTHENTICEXABORT";

    // Hardcoded Huawei RSA public key (o0/c.java:201)
    public const string RsaModulusHex =
        "9EC8B46E34A61D5990D283D8F23A3A5A4258030C163846D85AD3A057953C77E" +
        "4088672D18D9BFFBDCE33A11122027D19CC65E0212392A301E2451FFDB58429" +
        "FDFBE6A8E4A2FB3C4AE71FFAF4B2E22347CF2601A1C57D3AB9458C5858055F4" +
        "BF2360F6E6526CF1EB1BFFE834671DD5BA92964B82B4DB91004FA9316BBB355" +
        "4766CB5C798C36CF80CA1551E8C0C3BE060B750896A67ACF2360C0D8CA9EC93" +
        "411C9CF770B4A4E2C82F923964C58DD52476148285755A6C3A3433D9979ED6F" +
        "4DAF4D452A51EAE6DE275A658DF14F2AFD84E66EAAFAADA82D9C3274B1DBD3C" +
        "8ECBE71CAE244EE8A9859D0C7E672862FD0EAED98ABE20F9601799F8C3C0D3F" +
        "665DACF3";
    public const long RsaExponent = 0x010001;

    public static readonly byte[] DeriveOne = new string('1', 32).ToAsciiBytes(); // token1
    public static readonly byte[] DeriveTwo = new string('2', 32).ToAsciiBytes(); // aes key

    // Command ids (j.java registry)
    public const int CmdHeartbeat = 10;
    public const int CmdHeartbeatAck = 11;
    public const int CmdStreamRequest = 17;
    public const int CmdStreamRequestAck = 18;
    public const int CmdKeyExchange = 21;
    public const int CmdKeyExchangeAck = 22;
    public const int CmdDisconnectErr = 23;
    public const int CmdPasswordVerify = 71;
    public const int CmdPasswordAck = 72;
    public const int CmdShowUi = 73;
    public const int CmdAuthExchange = 75;
    public const int CmdAuthExchangeAck = 76;
    public const int CmdConnectionAuthReport = 82;
    public const int CmdPcDisconnect = 200;
    public const int CmdDeviceInfoAck = 201;   // s4 snapshot reply
    public const int CmdHmosHeartbeat = 202;
    public const int CmdHmosHeartbeatAck = 203;
    public const int CmdStorageInfo = 205;     // device-info request (k.java)
    public const int CmdGenericAck = 239;
    public const int CmdOtaInstall = 451;
    public const int CmdOtaInstallAck = 452;
    public const int CmdHmosRollback = 634;
    public const int CmdHmosRollbackReport = 635;
    public const int CmdModuleRomDir = 355;     // l.w: resolve agent-managed dirs
    public const int CmdModuleRomDirAck = 356;

    // cmd 355 dir types (p4.f2127c); the agent creates + chmods these dirs
    public const int RomDirOta = 5;             // <updatedir>/HiSuiteOUC — OTA packages

    /// <summary>cmd 451 reply statuses (j0.b.a): 1 ok · 6 package file missing
    /// on device · 7 path is not a .zip/.app · 8 could not write
    /// /cache/recovery/command.</summary>
    public static string DescribeOta451(long status) => status switch
    {
        1 => "accepted — device reboots into recovery",
        6 => "package file missing on device (push failed or wrong path)",
        7 => "device wants a .zip or .app path",
        8 => "agent could not write /cache/recovery/command",
        _ => $"status {status}",
    };
}

public static class ByteArrayExtensions
{
    public static byte[] ToAsciiBytes(this string s) => System.Text.Encoding.ASCII.GetBytes(s);
    public static string ToHex(this byte[] bytes) => Convert.ToHexString(bytes);
    public static byte[] FromHex(this string hex) => Convert.FromHexString(hex);
}
