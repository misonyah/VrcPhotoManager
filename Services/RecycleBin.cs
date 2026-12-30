using System.ComponentModel;
using System.Runtime.InteropServices;

namespace VrcPhotoManager.Services;

/// <summary>Moves files to the Windows Recycle Bin. Where that isn't possible (some network and removable drives),
/// Windows asks before deleting for good.</summary>
public static class RecycleBin
{
    private const uint Delete = 3;
    private const ushort Silent = 0x4, NoConfirmation = 0x10, AllowUndo = 0x40, WantNukeWarning = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public nint Owner;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool AnyAborted;
        public nint NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref FileOperation operation);

    /// <summary>One undo step in Explorer. Check which files are gone afterwards: some may have been refused.</summary>
    public static void Send(IReadOnlyCollection<string> fullPaths, nint owner)
    {
        if (fullPaths.Count == 0) return;
        var operation = new FileOperation
        {
            Owner = owner, Function = Delete, From = string.Join('\0', fullPaths) + "\0\0",
            Flags = Silent | NoConfirmation | AllowUndo | WantNukeWarning,
        };
        int error = SHFileOperationW(ref operation);
        if (error != 0 && !operation.AnyAborted) throw new Win32Exception(error, $"Windows could not move the files to the Recycle Bin (error {error}).");
    }
}
