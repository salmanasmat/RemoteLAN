using System.IO;
using System.Security.Cryptography;
using System.Text;
using RemoteLAN.Protocol.Messages;

namespace RemoteLAN.Clipboard;

/// <summary>
/// Helpers for hashing clipboard payloads, scanning copied files/folders,
/// safely resolving staged destination paths (preventing path traversal),
/// and managing temporary clipboard staging directories.
/// </summary>
public static class ClipboardStagingHelper
{
    public static string BaseStagingRoot =>
        Path.Combine(Path.GetTempPath(), "RemoteLAN", "Clipboard");

    public static string ComputeTextHash(string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static string ComputeBytesHash(byte[] bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    public static string ComputePathsHash(IReadOnlyList<string> paths)
    {
        var sb = new StringBuilder();
        foreach (string p in paths.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append(p);
            try
            {
                if (File.Exists(p))
                {
                    var fi = new FileInfo(p);
                    sb.Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks);
                }
                else if (Directory.Exists(p))
                {
                    var di = new DirectoryInfo(p);
                    sb.Append("|DIR|").Append(di.LastWriteTimeUtc.Ticks);
                }
            }
            catch { }
            sb.Append('\n');
        }
        return ComputeTextHash(sb.ToString());
    }

    public static string ComputeOfferHash(ClipboardFileOfferPayload offer)
    {
        var sb = new StringBuilder();
        sb.Append(offer.TotalBytes).Append('\n');
        foreach (var e in offer.Entries)
        {
            sb.Append(e.RelativePath)
              .Append('|').Append(e.IsDirectory ? 'D' : 'F')
              .Append('|').Append(e.SizeBytes)
              .Append('|').Append(e.LastWriteUtcMs)
              .Append('\n');
        }
        return ComputeTextHash(sb.ToString());
    }

    public sealed record FileOfferBuildResult(
        ClipboardFileOfferPayload? Offer,
        List<string> SourcePathsByEntryIndex,
        string? ErrorMessage);

    /// <summary>
    /// Recursively scans copied file/folder paths into a ClipboardFileOfferPayload,
    /// skipping reparse points/symlinks and enforcing entry count and total byte limits.
    /// </summary>
    public static FileOfferBuildResult BuildOfferFromPaths(
        IReadOnlyList<string> paths,
        long maxTotalBytes,
        string? transferId = null)
    {
        var entries = new List<ClipboardFileEntry>();
        var sourcePaths = new List<string>();
        long totalBytes = 0;
        var usedTopLevelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                continue;
            }

            if (File.Exists(fullPath))
            {
                var fi = new FileInfo(fullPath);
                if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

                string topName = MakeUniqueName(fi.Name, usedTopLevelNames);
                totalBytes += fi.Length;
                if (totalBytes > maxTotalBytes)
                {
                    return new FileOfferBuildResult(null, new List<string>(),
                        $"Copied files exceed maximum clipboard size ({FormatSize(maxTotalBytes)}).");
                }

                if (entries.Count >= ClipboardFileOfferPayload.MaxEntries)
                {
                    return new FileOfferBuildResult(null, new List<string>(),
                        $"Copied items exceed maximum file count ({ClipboardFileOfferPayload.MaxEntries}).");
                }

                entries.Add(new ClipboardFileEntry
                {
                    RelativePath = topName,
                    IsDirectory = false,
                    SizeBytes = fi.Length,
                    LastWriteUtcMs = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                });
                sourcePaths.Add(fullPath);
            }
            else if (Directory.Exists(fullPath))
            {
                var rootDir = new DirectoryInfo(fullPath);
                if (rootDir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

                string topName = MakeUniqueName(rootDir.Name, usedTopLevelNames);
                if (string.IsNullOrWhiteSpace(topName)) continue;

                entries.Add(new ClipboardFileEntry
                {
                    RelativePath = topName,
                    IsDirectory = true,
                    SizeBytes = 0,
                    LastWriteUtcMs = new DateTimeOffset(rootDir.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                });
                sourcePaths.Add(fullPath);

                var stack = new Stack<(DirectoryInfo Dir, string RelPrefix)>();
                stack.Push((rootDir, topName));

                while (stack.Count > 0)
                {
                    var (currentDir, prefix) = stack.Pop();

                    IEnumerable<FileSystemInfo> children;
                    try
                    {
                        children = currentDir.EnumerateFileSystemInfos();
                    }
                    catch
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

                        if (entries.Count >= ClipboardFileOfferPayload.MaxEntries)
                        {
                            return new FileOfferBuildResult(null, new List<string>(),
                                $"Copied items exceed maximum file count ({ClipboardFileOfferPayload.MaxEntries}).");
                        }

                        string childRel = $"{prefix}/{child.Name}";
                        if (child is DirectoryInfo subDir)
                        {
                            entries.Add(new ClipboardFileEntry
                            {
                                RelativePath = childRel,
                                IsDirectory = true,
                                SizeBytes = 0,
                                LastWriteUtcMs = new DateTimeOffset(subDir.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                            });
                            sourcePaths.Add(subDir.FullName);
                            stack.Push((subDir, childRel));
                        }
                        else if (child is FileInfo subFile)
                        {
                            totalBytes += subFile.Length;
                            if (totalBytes > maxTotalBytes)
                            {
                                return new FileOfferBuildResult(null, new List<string>(),
                                    $"Copied files exceed maximum clipboard size ({FormatSize(maxTotalBytes)}).");
                            }

                            entries.Add(new ClipboardFileEntry
                            {
                                RelativePath = childRel,
                                IsDirectory = false,
                                SizeBytes = subFile.Length,
                                LastWriteUtcMs = new DateTimeOffset(subFile.LastWriteTimeUtc).ToUnixTimeMilliseconds()
                            });
                            sourcePaths.Add(subFile.FullName);
                        }
                    }
                }
            }
        }

        if (entries.Count == 0)
        {
            return new FileOfferBuildResult(null, new List<string>(), "No readable files found on clipboard.");
        }

        var offer = new ClipboardFileOfferPayload
        {
            TransferId = transferId ?? Guid.NewGuid().ToString("N")[..12],
            TotalBytes = totalBytes,
            Entries = entries
        };

        return new FileOfferBuildResult(offer, sourcePaths, null);
    }

    private static string MakeUniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;

        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        int i = 2;
        while (true)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate)) return candidate;
            i++;
        }
    }

    /// <summary>
    /// Validates a relative path from a remote peer and resolves it under stagingRoot.
    /// Throws InvalidDataException if the path attempts directory traversal, absolute rooting,
    /// drive-letter injection, or NTFS alternate data streams.
    /// </summary>
    public static string ValidateAndResolveSafePath(string stagingRoot, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new InvalidDataException("Clipboard file relative path cannot be empty.");
        }

        if (relativePath.Contains(':') || relativePath.Contains('\0'))
        {
            throw new InvalidDataException($"Unsafe characters in clipboard file path: '{relativePath}'.");
        }

        if (relativePath.StartsWith('/') || relativePath.StartsWith('\\'))
        {
            throw new InvalidDataException($"Rooted path is not allowed: '{relativePath}'.");
        }

        string[] segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        foreach (string seg in segments)
        {
            if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
            {
                throw new InvalidDataException($"Invalid path segment in clipboard file path: '{relativePath}'.");
            }
        }

        string normalizedRoot = Path.GetFullPath(stagingRoot);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            normalizedRoot += Path.DirectorySeparatorChar;
        }

        string combined = Path.Combine(normalizedRoot, Path.Combine(segments));
        string resolved = Path.GetFullPath(combined);

        if (!resolved.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Path escapes staging root: '{relativePath}'.");
        }

        return resolved;
    }

    /// <summary>
    /// Extracts the distinct top-level staged file/folder paths to place onto CF_HDROP.
    /// </summary>
    public static List<string> ResolveTopLevelStagedPaths(string transferRoot, IEnumerable<ClipboardFileEntry> entries)
    {
        var topLevelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();

        foreach (var entry in entries)
        {
            string topName = entry.RelativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
            if (string.IsNullOrEmpty(topName) || !topLevelNames.Add(topName)) continue;

            string fullPath = ValidateAndResolveSafePath(transferRoot, topName);
            if (File.Exists(fullPath) || Directory.Exists(fullPath))
            {
                result.Add(fullPath);
            }
        }

        return result;
    }

    public static string CreateSessionStagingRoot(string sessionId)
    {
        string path = Path.Combine(BaseStagingRoot, sessionId);
        Directory.CreateDirectory(path);
        return path;
    }

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch { }
    }

    public static void PruneStaleStagingFolders(TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(BaseStagingRoot)) return;
            DateTime cutoff = DateTime.UtcNow - maxAge;
            foreach (string dir in Directory.EnumerateDirectories(BaseStagingRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.0} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
    }
}
