using System.IO;
using System.Security.Cryptography;
using System.Text;
using CableDrop.Models;
using CableDrop.Protocol;

namespace CableDrop.Services;

public static class TransferStorage
{
    private const string PartialFolderName = ".cabledrop_partial";

    public static string SanitizeRelativePath(string rawPath)
    {
        string normalized = rawPath.Replace('\\', '/');
        string[] rawParts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanParts = new List<string>(rawParts.Length);
        char[] invalidChars = Path.GetInvalidFileNameChars();

        foreach (string part in rawParts)
        {
            if (part is "." or "..")
            {
                continue;
            }

            var sb = new StringBuilder(part.Length);
            foreach (char c in part)
            {
                sb.Append(Array.IndexOf(invalidChars, c) >= 0 ? '_' : c);
            }

            string sanitized = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(sanitized))
            {
                cleanParts.Add(sanitized);
            }
        }

        if (cleanParts.Count == 0)
        {
            throw new InvalidOperationException($"Invalid relative path: {rawPath}");
        }

        return string.Join('/', cleanParts);
    }

    public static string GetPartialFilePath(string destinationRoot, string relativePath, ulong fileSize, long modifiedUnixMs)
    {
        string partialDir = Path.Combine(destinationRoot, PartialFolderName);
        Directory.CreateDirectory(partialDir);
        try
        {
            var dirInfo = new DirectoryInfo(partialDir);
            if ((dirInfo.Attributes & FileAttributes.Hidden) == 0)
            {
                dirInfo.Attributes |= FileAttributes.Hidden;
            }
        }
        catch
        {
            // Ignore attribute failure on non-standard filesystems.
        }

        string keyInput = $"{relativePath}|{fileSize}|{modifiedUnixMs}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(keyInput));
        string keyHex = Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
        return Path.Combine(partialDir, $"{keyHex}.cdpart");
    }

    public static async Task<(IncrementalHash Hasher, byte[] Digest)> ComputePrefixSha256Async(
        string filePath,
        ulong length,
        CancellationToken ct)
    {
        var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: WireProtocol.DefaultChunkSize,
                useAsync: true);

            byte[] buffer = new byte[WireProtocol.DefaultChunkSize];
            ulong remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(remaining, (ulong)buffer.Length);
                int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, read);
                remaining -= (ulong)read;
            }

            byte[] digest = hasher.GetCurrentHash();
            return (hasher, digest);
        }
        catch
        {
            hasher.Dispose();
            throw;
        }
    }

    public static string CreateSubdirectory(string destinationRoot, string sanitizedRelativePath)
    {
        string relativeOsPath = sanitizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string fullPath = Path.GetFullPath(Path.Combine(destinationRoot, relativeOsPath));
        string rootFull = Path.GetFullPath(destinationRoot);
        if (!fullPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Path escapes destination directory.");
        }

        Directory.CreateDirectory(fullPath);
        return fullPath;
    }

    public static string FinalizeReceivedFile(
        string destinationRoot,
        string partialPath,
        string sanitizedRelativePath,
        long modifiedUnixMs)
    {
        string relativeOsPath = sanitizedRelativePath.Replace('/', Path.DirectorySeparatorChar);
        string desiredPath = Path.GetFullPath(Path.Combine(destinationRoot, relativeOsPath));
        string rootFull = Path.GetFullPath(destinationRoot);
        if (!desiredPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Path escapes destination directory.");
        }

        string? parentDir = Path.GetDirectoryName(desiredPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        string finalPath = GetUniqueDestinationPath(desiredPath);
        File.Move(partialPath, finalPath);

        if (modifiedUnixMs > 0)
        {
            try
            {
                DateTime utcMod = DateTimeOffset.FromUnixTimeMilliseconds(modifiedUnixMs).UtcDateTime;
                File.SetLastWriteTimeUtc(finalPath, utcMod);
            }
            catch
            {
                // Ignore non-fatal timestamp errors.
            }
        }

        return finalPath;
    }

    private static string GetUniqueDestinationPath(string desiredPath)
    {
        if (!File.Exists(desiredPath))
        {
            return desiredPath;
        }

        string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);

        int counter = 2;
        while (true)
        {
            string candidate = Path.Combine(dir, $"{stem} ({counter}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
            counter++;
        }
    }

    public static List<OutgoingFileSpec> ExpandDroppedPaths(IEnumerable<string> paths)
    {
        var specs = new List<OutgoingFileSpec>();

        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            if (File.Exists(rawPath))
            {
                var info = new FileInfo(rawPath);
                specs.Add(new OutgoingFileSpec
                {
                    SourcePath = info.FullName,
                    RelativePath = info.Name,
                    FileSize = (ulong)Math.Max(0, info.Length),
                    ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                    IsDirectory = false
                });
            }
            else if (Directory.Exists(rawPath))
            {
                var rootDir = new DirectoryInfo(rawPath);
                string rootName = rootDir.Name;
                bool addedAnyFile = false;

                foreach (string filePath in Directory.EnumerateFiles(rootDir.FullName, "*", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(filePath);
                    string relFromRoot = Path.GetRelativePath(rootDir.FullName, info.FullName).Replace('\\', '/');
                    specs.Add(new OutgoingFileSpec
                    {
                        SourcePath = info.FullName,
                        RelativePath = $"{rootName}/{relFromRoot}",
                        FileSize = (ulong)Math.Max(0, info.Length),
                        ModifiedUnixMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        IsDirectory = false
                    });
                    addedAnyFile = true;
                }

                if (!addedAnyFile)
                {
                    specs.Add(new OutgoingFileSpec
                    {
                        SourcePath = rootDir.FullName,
                        RelativePath = rootName,
                        FileSize = 0,
                        ModifiedUnixMs = new DateTimeOffset(rootDir.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        IsDirectory = true
                    });
                }
            }
        }

        return specs;
    }
}