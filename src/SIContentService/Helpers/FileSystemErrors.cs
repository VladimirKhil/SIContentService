namespace SIContentService.Helpers;

internal static class FileSystemErrors
{
    internal static bool IsDiskFull(IOException exception)
    {
        var code = exception.HResult & 0xFFFF;
        return OperatingSystem.IsWindows()
            ? code is 39 or 112
            : code == 28 || (OperatingSystem.IsLinux() && code == 122);
    }
}
