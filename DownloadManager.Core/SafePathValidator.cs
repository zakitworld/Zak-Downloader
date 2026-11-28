using System.Text.RegularExpressions;

namespace DownloadManager.Core;

public sealed partial class SafePathValidator(bool allowUnc = false, bool allowReparsePoints = false)
{
    private const int MaxPath = 259;
    internal const int StagingSuffixLength = 38;

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeviceName();

    public static string FileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name[^1] is '.' or ' ' ||
            name.Any(ch => char.IsControl(ch) || "<>:\"/\\|?*".Contains(ch)) ||
            DeviceName().IsMatch(name.Split('.')[0].Trim()))
            throw new ArgumentException("Enter a valid Windows file name without directory components.");
        return name;
    }

    public static string SuggestedName(string? suggestion)
    {
        try { return FileName(suggestion ?? "download"); }
        catch (ArgumentException) { return "download"; }
    }

    public string DirectoryPath(string directory)
    {
        var windowsPath = directory.Replace('/', '\\');
        if (!Path.IsPathFullyQualified(directory) || windowsPath.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            windowsPath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            (!allowUnc && windowsPath.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new ArgumentException("Choose a fully qualified download folder allowed by the path settings.");
        foreach (var part in directory[Path.GetPathRoot(directory)!.Length..]
                     .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            FileName(part);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (full.Length > MaxPath) throw new PathTooLongException("The download folder is too long.");
        if (!allowReparsePoints)
        {
            for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
            {
                try
                {
                    if ((File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException("Download paths cannot traverse a Windows reparse point.");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }
        return full;
    }

    public string Destination(string directory, string name)
    {
        return DestinationInDirectory(DirectoryPath(directory), name);
    }

    internal static string DestinationInDirectory(string root, string name)
    {
        var path = Path.GetFullPath(Path.Combine(root, FileName(name)));
        if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The file must stay inside the selected download folder.");
        if (path.Length + StagingSuffixLength > MaxPath ||
            name.Length + StagingSuffixLength > 255)
            throw new PathTooLongException("The download name leaves insufficient space for its staging suffix.");
        return path;
    }

    internal void ValidateStored(DownloadState state)
    {
        var directory = Path.GetDirectoryName(state.Path) ?? throw new ArgumentException("Missing download folder.");
        if (!string.Equals(Destination(directory, Path.GetFileName(state.Path)), state.Path, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid stored download path.");
        ValidateFile(state.Path);
        ValidateFile(state.PartialPath);
    }

    internal static void ValidateFile(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A download file cannot be a reparse point.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    internal string Reserve(string directory, string name, Guid id, Func<string, bool>? alreadyAssigned = null)
    {
        Directory.CreateDirectory(DirectoryPath(directory));
        for (var suffix = 0; ; suffix++)
        {
            var candidate = suffix == 0 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({suffix}){Path.GetExtension(name)}";
            var path = Destination(directory, candidate);
            if (alreadyAssigned?.Invoke(path) == true || File.Exists(path) || Directory.Exists(path)) continue;
            try
            {
                ReserveMarker(path, id);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 80 or 183) { continue; }
            if (!File.Exists(path) && !Directory.Exists(path)) return path;
            Release(path, id);
        }
    }

    internal string ReserveOverwrite(string directory, string name, Guid id)
    {
        var path = Destination(directory, name);
        ValidateFile(path);
        if (!File.Exists(path)) throw new IOException("The existing file is no longer available.");
        ReserveMarker(path, id);
        return path;
    }

    private static void ReserveMarker(string path, Guid id)
    {
        using var reservation = new FileStream(path + ".zak-reservation", FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        reservation.Write(id.ToByteArray());
        reservation.Flush(flushToDisk: true);
    }

    internal static void Release(string path, Guid id)
    {
        var marker = path + ".zak-reservation";
        try
        {
            if ((File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0) return;
            using (var stream = File.OpenRead(marker))
            {
                Span<byte> owner = stackalloc byte[16];
                if (stream.Length != owner.Length) return;
                stream.ReadExactly(owner);
                if (new Guid(owner) != id) return;
            }
            File.Delete(marker);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
