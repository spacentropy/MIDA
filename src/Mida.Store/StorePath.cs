using System.Runtime.InteropServices;

namespace Mida.Store;

internal static partial class StorePath
{
    public static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Keys and manifest paths come from the store, which is not trusted to stay inside <paramref name="root"/>.</summary>
    public static string Contained(string root, string relative)
    {
        if (relative.Contains('\0', StringComparison.Ordinal))
        {
            throw new InvalidDataException($"A path under {root} holds a NUL");
        }

        var fullRoot = Path.GetFullPath(root);
        var full = Path.GetFullPath(relative, fullRoot);
        return full.StartsWith(Path.EndsInDirectorySeparator(fullRoot) ? fullRoot : fullRoot + Path.DirectorySeparatorChar, PathComparison)
            ? full
            : throw new InvalidDataException($"{relative} is outside {fullRoot}");
    }

    internal static bool TryCreateHardLink(string destinationFile, string targetFile)
    {
#if NET11_0_OR_GREATER
        File.CreateHardLink(destinationFile, targetFile);
        return true;
#else
        return OperatingSystem.IsLinux() && Link(targetFile, destinationFile) == 0;
#endif
    }

#if !NET11_0_OR_GREATER
    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Link(string oldPath, string newPath);
#endif
}
