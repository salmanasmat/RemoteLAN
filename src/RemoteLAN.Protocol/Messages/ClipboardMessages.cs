using System.IO;
using System.Text;

namespace RemoteLAN.Protocol.Messages;

/// <summary>
/// Plain/Unicode text clipboard synchronization payload.
/// </summary>
public sealed class ClipboardTextPayload
{
    public const int MaxTextLength = 2 * 1024 * 1024; // 2M chars (~2-4 MB UTF-8)

    public string TransferId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        if (Text.Length > MaxTextLength)
        {
            throw new InvalidDataException($"Clipboard text exceeds maximum allowed length of {MaxTextLength} characters.");
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(Text ?? string.Empty);
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardTextPayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var payload = new ClipboardTextPayload
        {
            TransferId = reader.ReadString(),
            Text = reader.ReadString()
        };

        if (payload.Text.Length > MaxTextLength)
        {
            throw new InvalidDataException($"Clipboard text exceeds maximum allowed length of {MaxTextLength} characters.");
        }

        return payload;
    }
}

/// <summary>
/// PNG-encoded image clipboard synchronization payload.
/// </summary>
public sealed class ClipboardImagePayload
{
    public const int MaxImageBytes = 10 * 1024 * 1024; // 10 MB PNG limit

    public string TransferId { get; set; } = string.Empty;
    public byte[] PngBytes { get; set; } = Array.Empty<byte>();

    public byte[] Serialize()
    {
        if (PngBytes.Length > MaxImageBytes)
        {
            throw new InvalidDataException($"Clipboard image exceeds maximum allowed size of {MaxImageBytes} bytes.");
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(PngBytes.Length);
        writer.Write(PngBytes);
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardImagePayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        string transferId = reader.ReadString();
        int len = reader.ReadInt32();
        if (len < 0 || len > MaxImageBytes)
        {
            throw new InvalidDataException($"Invalid clipboard image payload length: {len} bytes.");
        }

        byte[] pngBytes = reader.ReadBytes(len);
        if (pngBytes.Length != len)
        {
            throw new EndOfStreamException("Truncated clipboard image payload.");
        }

        return new ClipboardImagePayload
        {
            TransferId = transferId,
            PngBytes = pngBytes
        };
    }
}

/// <summary>
/// Describes a single file or directory in a clipboard file transfer batch.
/// </summary>
public sealed class ClipboardFileEntry
{
    /// <summary>Relative path using '/' separators, anchored at the top-level copied item name.</summary>
    public string RelativePath { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public long SizeBytes { get; set; }
    public long LastWriteUtcMs { get; set; }
}

/// <summary>
/// Announces a batch of files and/or folders copied to the clipboard.
/// </summary>
public sealed class ClipboardFileOfferPayload
{
    public const int MaxEntries = 10_000;

    public string TransferId { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public List<ClipboardFileEntry> Entries { get; set; } = new();

    public byte[] Serialize()
    {
        if (Entries.Count > MaxEntries)
        {
            throw new InvalidDataException($"Clipboard file offer exceeds maximum allowed entry count of {MaxEntries}.");
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(TotalBytes);
        writer.Write(Entries.Count);
        foreach (var entry in Entries)
        {
            writer.Write(entry.RelativePath ?? string.Empty);
            writer.Write(entry.IsDirectory);
            writer.Write(entry.SizeBytes);
            writer.Write(entry.LastWriteUtcMs);
        }
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardFileOfferPayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var payload = new ClipboardFileOfferPayload
        {
            TransferId = reader.ReadString(),
            TotalBytes = reader.ReadInt64()
        };

        if (payload.TotalBytes < 0)
        {
            throw new InvalidDataException($"Invalid clipboard file offer total size: {payload.TotalBytes}.");
        }

        int count = reader.ReadInt32();
        if (count < 0 || count > MaxEntries)
        {
            throw new InvalidDataException($"Invalid clipboard file offer entry count: {count}.");
        }

        payload.Entries = new List<ClipboardFileEntry>(count);
        for (int i = 0; i < count; i++)
        {
            var entry = new ClipboardFileEntry
            {
                RelativePath = reader.ReadString(),
                IsDirectory = reader.ReadBoolean(),
                SizeBytes = reader.ReadInt64(),
                LastWriteUtcMs = reader.ReadInt64()
            };
            if (entry.SizeBytes < 0)
            {
                throw new InvalidDataException($"Invalid file entry size: {entry.SizeBytes}.");
            }
            payload.Entries.Add(entry);
        }

        return payload;
    }
}

/// <summary>
/// Streams a chunk of file bytes for an active clipboard file transfer.
/// </summary>
public sealed class ClipboardFileChunkPayload
{
    public const int DefaultChunkSize = 256 * 1024; // 256 KB — keeps video & input responsive
    public const int MaxChunkSize = 1024 * 1024;    // 1 MB hard cap

    public string TransferId { get; set; } = string.Empty;
    public int EntryIndex { get; set; }
    public long Offset { get; set; }
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public byte[] Serialize()
    {
        if (Data.Length > MaxChunkSize)
        {
            throw new InvalidDataException($"Clipboard file chunk exceeds maximum size of {MaxChunkSize} bytes.");
        }

        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(EntryIndex);
        writer.Write(Offset);
        writer.Write(Data.Length);
        writer.Write(Data);
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardFileChunkPayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        string transferId = reader.ReadString();
        int entryIndex = reader.ReadInt32();
        long offset = reader.ReadInt64();
        int len = reader.ReadInt32();

        if (entryIndex < 0 || offset < 0 || len < 0 || len > MaxChunkSize)
        {
            throw new InvalidDataException($"Invalid clipboard file chunk metadata: index={entryIndex}, offset={offset}, len={len}.");
        }

        byte[] chunkData = reader.ReadBytes(len);
        if (chunkData.Length != len)
        {
            throw new EndOfStreamException("Truncated clipboard file chunk payload.");
        }

        return new ClipboardFileChunkPayload
        {
            TransferId = transferId,
            EntryIndex = entryIndex,
            Offset = offset,
            Data = chunkData
        };
    }
}

/// <summary>
/// Signals completion of a clipboard file transfer batch.
/// </summary>
public sealed class ClipboardFileCompletePayload
{
    public string TransferId { get; set; } = string.Empty;
    public bool Success { get; set; } = true;
    public string ErrorMessage { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(Success);
        writer.Write(ErrorMessage ?? string.Empty);
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardFileCompletePayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        return new ClipboardFileCompletePayload
        {
            TransferId = reader.ReadString(),
            Success = reader.ReadBoolean(),
            ErrorMessage = reader.ReadString()
        };
    }
}

/// <summary>
/// Signals cancellation of an in-flight clipboard file transfer from either peer.
/// </summary>
public sealed class ClipboardFileCancelPayload
{
    public string TransferId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(TransferId ?? string.Empty);
        writer.Write(Reason ?? string.Empty);
        writer.Flush();
        return ms.ToArray();
    }

    public static ClipboardFileCancelPayload Deserialize(byte[] data)
    {
        using var ms = new MemoryStream(data);
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        return new ClipboardFileCancelPayload
        {
            TransferId = reader.ReadString(),
            Reason = reader.ReadString()
        };
    }
}
