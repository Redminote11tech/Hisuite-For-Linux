using System.Buffers.Binary;

namespace HiSuitePort.Core;

// Media module — shapes from i0/v3.java, i0/z.java case 3, i0/y3.java (350),
// i0/b6.java (351), k0/f.java media types (1 images, 2 video, 3 audio, 4 docs).

public sealed record MediaEntry(long Id, string Path, long Size, string Mime,
    string Title, long DateAdded, long DateModified, long DateTaken,
    long Duration, long Width, long Height);

public sealed record MediaThumb(long MediaId, string ThumbPath);

public sealed record MediaListResult(int MediaType, IReadOnlyList<MediaEntry> Items,
    IReadOnlyList<MediaThumb> Thumbs);

public static class Media
{
    public const int Images = 1;
    public const int Video = 2;
    public const int Audio = 3;
    public const int Docs = 4;

    /// <summary>cmd 353 (i0.v3: f2 = type, f4 = filter string) -> reply 352
    /// (i0.z(3)): f2 = type, f3 = repeated y3 items, f4 = repeated b6 thumbs.
    /// k0/a.java:1019-1090.</summary>
    public static MediaListResult List(this Session s, int mediaType, string filter = "")
    {
        var req = PbWriter.Concat(
            PbWriter.Varint(1, 353),
            PbWriter.Varint(2, (ulong)mediaType));
        if (filter.Length > 0) req = PbWriter.Concat(req, PbWriter.String(4, filter));
        var reply = s.Request(353, req, expect: 352);
        var items = new List<MediaEntry>();
        var thumbs = new List<MediaThumb>();
        int type = (int)PbReader.GetVarint(reply.Body, 2, fallback: mediaType);
        var r = new PbReader(reply.Body);
        while (r.Next())
        {
            if (r.FieldNumber == 3 && r.WireType == 2)
            {
                byte[] e = r.ReadBytes();
                items.Add(new MediaEntry(
                    Id: PbReader.GetVarint(e, 2),
                    Path: Pim.Str(e, 3),
                    Size: PbReader.GetVarint(e, 4),
                    Mime: Pim.Str(e, 5),
                    Title: Pim.Str(e, 6),
                    DateAdded: PbReader.GetVarint(e, 7),
                    DateModified: PbReader.GetVarint(e, 8),
                    DateTaken: PbReader.GetVarint(e, 9),
                    Duration: PbReader.GetVarint(e, 10),
                    Width: PbReader.GetVarint(e, 11),
                    Height: PbReader.GetVarint(e, 12)));
            }
            else if (r.FieldNumber == 4 && r.WireType == 2)
            {
                byte[] t = r.ReadBytes();
                thumbs.Add(new MediaThumb(
                    MediaId: PbReader.GetVarint(t, 2),
                    ThumbPath: Pim.Str(t, 3)));
            }
            else r.Skip();
        }
        return new MediaListResult(type, items, thumbs);
    }

    /// <summary>cmd 358 (i0.w3: f2 = type, f3 = packed long[] ids) -> reply 359
    /// (i0.x3): f2 = type, f3 = requested, f4 = deleted.</summary>
    public static (long Requested, long Deleted) Delete(this Session s, int mediaType,
        IReadOnlyList<long> ids)
    {
        var parts = new List<byte[]> { PbWriter.Varint(1, 358), PbWriter.Varint(2, (ulong)mediaType) };
        foreach (var id in ids) parts.Add(PbWriter.Varint(3, (ulong)id));
        var reply = s.Request(358, PbWriter.Concat(parts.ToArray()), expect: 359);
        return (PbReader.GetVarint(reply.Body, 3), PbReader.GetVarint(reply.Body, 4));
    }

    /// <summary>cmd 360 (i0.g6: f2 = image id) -> reply 361 (i0.h(1)): f3 =
    /// status 1 ok / 2 not found / 3 file error / 4 io-oom (k0/g.java:90-169).</summary>
    public static void SetWallpaper(this Session s, long imageId)
    {
        var req = PbWriter.Concat(PbWriter.Varint(1, 360), PbWriter.Varint(2, (ulong)imageId));
        var reply = s.Request(360, req, expect: 361);
        long status = PbReader.GetVarint(reply.Body, 3, fallback: 2);
        if (status != 1)
            throw new PimStatusException($"set wallpaper failed (status={status})");
    }

    /// <summary>Look up the thumbnail path for a media item from a list result.</summary>
    public static string? ThumbPathFor(MediaListResult list, long mediaId) =>
        list.Thumbs.FirstOrDefault(t => t.MediaId == mediaId)?.ThumbPath;
}

// ---- screenshot (cmd 50 -> reply 51, e0/c.java:21-25, m0/a.java:423-441) ----

public static class Screen
{
    /// <summary>cmd 50 -> i0.t1(2) type 51: f2 = JPEG bytes, f3 = status.</summary>
    public static byte[] ScreenshotJpeg(this Session s)
    {
        var reply = s.Request(50, PbWriter.Varint(1, 50), expect: 51);
        long status = PbReader.GetVarint(reply.Body, 3, fallback: 2);
        if (status != 1)
            throw new PimStatusException($"screenshot failed (status={status})");
        return PbReader.GetBytes(reply.Body, 2)
            ?? throw new PimStatusException("screenshot reply had no JPEG data");
    }
}

// ---- OTA authorization chain (com/huawei/hisuite/n.java + j0/*.java) ----

public sealed record UpdateAuthInfo(long Status, string DeviceId, string UpdateToken);
public sealed record DeviceCert(string PubkHash, string Data, string SignCert, string Signature);
public sealed record OtaPki(string KeyAttestation, string DeviceCertificate);

public static class OtaAuth
{
    /// <summary>cmd465/466: original UDID. Stock accepts statuses0 and1;
    /// status1 includes the agent's all-zero UDID case. Status0 is omitted.
    /// This identifier is distinct from cmd453's update authorization identity.</summary>
    public static string GetOriginalUdid(this Session s)
    {
        var reply = s.Request(465, PbWriter.Varint(1, 465), expect: 466);
        return PbReader.GetVarint(reply.Body, 2) is 0 or 1 ? Pim.Str(reply.Body, 3) : "";
    }

    /// <summary>cmd469/470: o0.t obtains key attestation and device certificate
    /// from OEM info or HwAttestationUtils. This is separate from cmd620.</summary>
    public static OtaPki GetOtaPki(this Session s)
    {
        var reply = s.Request(469, PbWriter.Varint(1, 469), expect: 470);
        return new(DecodePkiFrame(Pim.Str(reply.Body, 2)), DecodePkiFrame(Pim.Str(reply.Body, 3)));
    }

    // HiSuite.exe 0x6c7258/0x6c7445 parses four hex characters, then takes
    // exactly that many characters starting at offset4. OEM strings may carry
    // padding after the payload. Sending the prefix corrupts the HTTP PKI.
    internal static string DecodePkiFrame(string frame)
    {
        if (frame.Length == 0 || frame == "OEM_INFO_READ_FAILED") return "";
        if (frame.Length <= 4 || frame.Length > 65539 ||
            !frame.AsSpan(0, 4).ToArray().All(Uri.IsHexDigit) ||
            !int.TryParse(frame.AsSpan(0, 4), System.Globalization.NumberStyles.AllowHexSpecifier,
                System.Globalization.CultureInfo.InvariantCulture, out int length) ||
            length <= 0 || length > frame.Length - 4)
            throw new ProtocolException("The phone returned invalid length-prefixed OTA PKI.");
        return frame.Substring(4, length);
    }

    /// <summary>cmd 453 (i0.d3: f2 = bool) -> reply 454 (i0.e3(0)): f2 = status,
    /// f3 = deviceId, f4 = updateToken (n.java:66-73, j0/b.java:307-325).</summary>
    public static UpdateAuthInfo GetUpdateAuthInfo(this Session s, bool useProtectedParams = false)
    {
        var req = PbWriter.Concat(PbWriter.Varint(1, 453), PbWriter.Varint(2, useProtectedParams ? 1ul : 0ul));
        var reply = s.Request(453, req, expect: 454);
        return new UpdateAuthInfo(
            PbReader.GetVarint(reply.Body, 2),
            Pim.Str(reply.Body, 3),
            Pim.Str(reply.Body, 4));
    }

    /// <summary>cmd 618 -> reply 619 (i0.o2(1)): f2 = RPMB nonce string
    /// (n.java:137-149, InteractRpmbEx.getUpdataCheckValue).</summary>
    public static string GetRpmbNonce(this Session s)
    {
        var reply = s.Request(618, PbWriter.Varint(1, 618), expect: 619);
        return Pim.Str(reply.Body, 2);
    }

    /// <summary>cmd 620 -> reply 621 (i0.f0(1)): f2 = pubkHash, f3 = data,
    /// f4 = signCert, f5 = signature (n.java:151-157).</summary>
    public static DeviceCert GetDeviceCert(this Session s)
    {
        var reply = s.Request(620, PbWriter.Varint(1, 620), expect: 621);
        return new DeviceCert(
            Pim.Str(reply.Body, 2),
            Pim.Str(reply.Body, 3),
            Pim.Str(reply.Body, 4),
            Pim.Str(reply.Body, 5));
    }

    /// <summary>cmd 614 -> reply 615 (i0.o2(3)): f2 = getUpdateParams(4) JSON
    /// string (n.java:120-126).</summary>
    public static string GetUpdateParams4(this Session s)
    {
        var reply = s.Request(614, PbWriter.Varint(1, 614), expect: 615);
        return Pim.Str(reply.Body, 2);
    }

    /// <summary>cmd 455 (i0.e6): f2 = auth data (string bytes), f4 = target
    /// path, f6 = use saveUpdateFile(0) instead of saveUpdateAuth. Reply 456
    /// (i0.q(13)): f2 = status, 0 = success (j0/b.java:361-385 — on success
    /// the agent also chmods {path}/updateauth and {path}/update_auth.sa).</summary>
    public static void SaveUpdateAuth(this Session s, string authorizationEnvelope,
        string targetPath, bool useSaveUpdateFile = false)
    {
        var req = PbWriter.Concat(
            PbWriter.Varint(1, 455),
            PbWriter.Bytes(2, System.Text.Encoding.UTF8.GetBytes(authorizationEnvelope)),
            PbWriter.String(4, targetPath),
            PbWriter.Varint(6, useSaveUpdateFile ? 1ul : 0ul));
        var reply = s.Request(455, req, expect: 456);
        long status = PbReader.GetVarint(reply.Body, 2, fallback: -1);
        if (status != 0)
            throw new PimStatusException($"saveUpdateAuth failed (status={status})");
    }

    /// <summary>cmd 622 (i0.h5): f2 = json bytes, f3 = path ->
    /// saveUpdateFile(3, json, path). Reply 623 (i0.q(12)): f2 = status.</summary>
    public static void SaveUpdateFile622(this Session s, string json, string path)
    {
        var req = PbWriter.Concat(
            PbWriter.Varint(1, 622),
            PbWriter.Bytes(2, System.Text.Encoding.UTF8.GetBytes(json)),
            PbWriter.String(3, path));
        var reply = s.Request(622, req, expect: 623);
        long status = PbReader.GetVarint(reply.Body, 2, fallback: -1);
        if (status != 0)
            throw new PimStatusException($"saveUpdateFile(622) failed (status={status})");
    }
}
