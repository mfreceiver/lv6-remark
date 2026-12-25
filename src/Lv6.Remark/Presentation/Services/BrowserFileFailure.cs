using Lv6.Remark.Localization;

namespace Lv6.Remark.Presentation.Services;

internal static class BrowserFileFailure
{
    internal static bool Handles(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException;

    internal static string Reason(Exception ex) => ex switch
    {
        BrowserTransferDirectory.UnsupportedTarget => Strings.Transfer_LocalTargetRequired,
        BrowserTransferDirectory.DirectoryChangedException => Strings.Transfer_DirectoryChanged,
        UnauthorizedAccessException => Strings.Transfer_Permission,
        FileNotFoundException or DirectoryNotFoundException => Strings.Transfer_Missing,
        PathTooLongException => Strings.Transfer_PathTooLong,
        _ => ex.HResult switch
        {
            unchecked((int)0x80070005) => Strings.Transfer_Permission,
            unchecked((int)0x80070027) or unchecked((int)0x80070070) => Strings.Transfer_DiskFull,
            unchecked((int)0x80070020) or unchecked((int)0x80070021) => Strings.Transfer_Sharing,
            unchecked((int)0x80070002) or unchecked((int)0x80070003) => Strings.Transfer_Missing,
            unchecked((int)0x800700CE) => Strings.Transfer_PathTooLong,
            unchecked((int)0x80070050) or unchecked((int)0x800700B7) => Strings.Transfer_TargetChanged,
            17 when OperatingSystem.IsLinux() => Strings.Transfer_TargetChanged,
            28 or 122 when OperatingSystem.IsLinux() => Strings.Transfer_DiskFull,
            _ => Strings.Transfer_IoFailed
        }
    };
}
