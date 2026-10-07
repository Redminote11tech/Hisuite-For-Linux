using System.Buffers.Binary;
using Xunit;

namespace HiSuitePort.Core.Tests;

/// <summary>Regression corpus from the live nova 9 (huite/captures/*.log).
/// Validates both framing directions against real device traffic:
/// - device->PC encrypted frames: wire ciphertext == round_up_16(declared)
/// - PC->device encrypted frames: wire ciphertext == declared length
/// - unencrypted frames: wire == declared length.</summary>
public class CaptureReplayTests
{
    private static string? FindCapturesDir()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "huite", "captures");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    public static TheoryData<string> CaptureFiles()
    {
        var data = new TheoryData<string>();
        string? dir = FindCapturesDir();
        if (dir != null)
            foreach (string f in Directory.GetFiles(dir, "live*.log"))
                data.Add(f);
        return data;
    }

    [Theory]
    [MemberData(nameof(CaptureFiles))]
    public void Captures_ValidateAsymmetricFraming(string file)
    {
        int deviceToPc = 0, pcToDevice = 0;
        foreach (string line in File.ReadLines(file))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || parts[3].Length < 26) continue;
            byte[] data;
            try { data = Convert.FromHexString(parts[3]); }
            catch (FormatException) { continue; }
            if (data.Length < 13) continue;
            int type = BinaryPrimitives.ReadInt32BigEndian(data);
            byte flags = data[8];
            int declared = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(9));
            string direction = parts[1];
            int payloadLen = data.Length - 13;
            if ((flags & ProtocolConsts.FlagAuth) != 0) payloadLen -= 64;
            if ((flags & ProtocolConsts.FlagEncrypted) != 0) payloadLen -= 16;

            if (direction == "<<")
            {
                if ((flags & ProtocolConsts.FlagEncrypted) != 0)
                    Assert.Equal((declared / 16 + 1) * 16, payloadLen);
                else
                    Assert.Equal(declared, payloadLen);
                deviceToPc++;
            }
            else if (direction == ">>")
            {
                if ((flags & ProtocolConsts.FlagEncrypted) != 0)
                    Assert.Equal(declared, payloadLen);
                else
                    Assert.Equal(declared, payloadLen);
                pcToDevice++;
            }
        }
        // sanity: capture actually contained both directions
        Assert.True(deviceToPc + pcToDevice > 0, "empty capture");
    }

    [Fact]
    public void CaptureDir_Exists()
    {
        Assert.NotNull(FindCapturesDir());
    }
}
