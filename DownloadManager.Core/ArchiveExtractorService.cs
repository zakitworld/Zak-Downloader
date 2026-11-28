using System.IO.Compression;

namespace DownloadManager.Core;

public sealed class ArchiveExtractorService
{
    public async Task<string> ExtractAsync(string archivePath, bool deleteAfterSuccess = false, CancellationToken token = default)
    {
        if (!Path.GetExtension(archivePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Archive extraction supports ZIP files.");
        var paths = new SafePathValidator();
        var folder = paths.DirectoryPath(Path.GetDirectoryName(archivePath)!);
        archivePath = paths.Destination(folder, Path.GetFileName(archivePath));
        SafePathValidator.ValidateFile(archivePath);
        var original = new FileInfo(archivePath);
        var originalLength = original.Length;
        var originalWrite = original.LastWriteTimeUtc;
        var originalCreation = original.CreationTimeUtc;
        var destination = paths.Destination(folder, Path.GetFileNameWithoutExtension(archivePath));
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The archive output folder already exists.");
        var staging = paths.Destination(folder, ".zak-extract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                var entries = new Dictionary<string, (ZipArchiveEntry Entry, bool Folder)>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in archive.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    if ((entry.ExternalAttributes >> 16 & 0xf000) == 0xa000 ||
                        (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("The archive contains a link or reparse point.");
                    var name = entry.FullName.Replace('\\', '/');
                    var isDirectory = name.EndsWith('/');
                    var components = (isDirectory ? name[..^1] : name).Split('/');
                    var parent = staging;
                    try
                    {
                        foreach (var component in components)
                            parent = paths.Destination(parent, component);
                    }
                    catch (ArgumentException ex) { throw new InvalidDataException("The archive contains an unsafe entry path.", ex); }
                    if (!entries.TryAdd(parent, (entry, isDirectory)))
                        throw new InvalidDataException("The archive contains duplicate entry paths.");
                }
                foreach (var (path, item) in entries)
                {
                    token.ThrowIfCancellationRequested();
                    var parent = paths.DirectoryPath(Path.GetDirectoryName(path)!);
                    Directory.CreateDirectory(parent);
                    paths.DirectoryPath(parent);
                    SafePathValidator.ValidateFile(path);
                    if (item.Folder)
                    {
                        Directory.CreateDirectory(path);
                        continue;
                    }
                    await using var source = item.Entry.Open();
                    await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        64 * 1024, FileOptions.Asynchronous);
                    await source.CopyToAsync(output, token).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
            }
            token.ThrowIfCancellationRequested();
            paths.DirectoryPath(staging);
            Directory.Move(staging, destination);
            if (deleteAfterSuccess)
            {
                SafePathValidator.ValidateFile(archivePath);
                var current = new FileInfo(archivePath);
                if (!current.Exists || current.Length != originalLength || current.LastWriteTimeUtc != originalWrite ||
                    current.CreationTimeUtc != originalCreation)
                    throw new IOException("The ZIP was extracted, but the source changed before it could be deleted.");
                File.Delete(archivePath);
            }
            return destination;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                paths.DirectoryPath(staging);
                Directory.Delete(staging, recursive: true);
            }
        }
    }
}
