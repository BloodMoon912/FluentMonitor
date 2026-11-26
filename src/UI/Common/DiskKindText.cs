using System;

namespace FluentMonitor
{
    /// <summary>
    /// Display text for a <see cref="DiskKind"/> in the detail pages (SSD / HDD / USB / SD /
    /// SCM / 未知). The bare acronyms are identical in every language; only the two
    /// spelled-out kinds go through the catalogue (<c>unit.disk-kind.*</c>), so English reads
    /// "SD card" instead of "SD 卡".
    /// </summary>
    internal static class DiskKindText
    {
        internal static string Text(DiskKind kind) => kind switch
        {
            DiskKind.Ssd => "SSD",
            DiskKind.Hdd => "HDD",
            DiskKind.Scm => "SCM",
            DiskKind.Usb => "USB",
            DiskKind.Sd => Loc.T("unit.disk-kind.sd-card"),
            _ => Loc.T("unit.disk-kind.unknown"),
        };
    }
}
