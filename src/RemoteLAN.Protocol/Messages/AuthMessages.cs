using System.IO;
using System.Text;

namespace RemoteLAN.Protocol.Messages;

public sealed class AuthRequest
{
    public string Pin { get; set; } = string.Empty;
    public string ClientMachineName { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(Pin ?? string.Empty);
        writer.Write(ClientMachineName ?? string.Empty);
        writer.Flush();
        return ms.ToArray();
    }

    public static AuthRequest Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var req = new AuthRequest
        {
            Pin = reader.ReadString()
        };
        if (ms.Position < ms.Length)
        {
            req.ClientMachineName = reader.ReadString();
        }
        return req;
    }
}

public sealed class AuthResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public bool IsLockScreenActive { get; set; }

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(Success);
        writer.Write(Message ?? string.Empty);
        writer.Write(ScreenWidth);
        writer.Write(ScreenHeight);
        writer.Write(IsLockScreenActive);
        writer.Flush();
        return ms.ToArray();
    }

    public static AuthResponse Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var resp = new AuthResponse
        {
            Success = reader.ReadBoolean(),
            Message = reader.ReadString(),
            ScreenWidth = reader.ReadInt32(),
            ScreenHeight = reader.ReadInt32()
        };
        if (ms.Position < ms.Length)
        {
            resp.IsLockScreenActive = reader.ReadBoolean();
        }
        return resp;
    }
}
