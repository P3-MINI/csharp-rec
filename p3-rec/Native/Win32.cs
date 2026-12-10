using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]

namespace p3_rec;

/// <summary>user32/kernel32/advapi32 entry points (Windows only; the app ships x64 builds, so the *Ptr variants always exist).</summary>
internal static partial class Win32
{
    public const int GwlExStyle = -20;
    public const uint WsExTransparent = 0x00000020;
    public const uint WsExToolWindow = 0x00000080;
    public const uint WsExLayered = 0x00080000;
    public const uint WsExNoRedirectionBitmap = 0x00200000;
    public const uint WsExNoActivate = 0x08000000;
    public const uint LwaAlpha = 0x00000002;
    public const uint SwpNoZOrder = 0x0004;
    public const uint SwpNoActivate = 0x0010;
    public const uint SwpFrameChanged = 0x0020;
    public const uint SwpShowWindow = 0x0040;
    public const uint AttachParentProcess = 0xFFFFFFFF;
    public const uint LoadLibrarySearchDefaultDirs = 0x00001000;
    public static readonly nint HwndTopMost = new(-1);

    // Win32 HKEY_LOCAL_MACHINE is ((HKEY)(ULONG_PTR)((LONG)0x80000002)) — sign-extended to 0xFFFFFFFF80000002 on 64-bit.
    private static readonly nint HkeyLocalMachine = new(unchecked((int)0x80000002));
    private const uint KeyQueryValue = 0x0001;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    private const uint GenericWrite = 0x40000000;
    // Required by GetFileInformationByHandle (NtQueryInformationFile); GENERIC_WRITE alone omits it.
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileShareRead = 0x00000001;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FileFlagWriteThrough = 0x80000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileAttributeReparsePoint = 0x0400;
    private const uint FileAttributeDirectory = 0x0010;
    private const uint FileAttributeDevice = 0x0040;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static partial nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    /// <summary>Shows <paramref name="reason"/> on the "apps are preventing shutdown" screen while the recording is saved.</summary>
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonCreate(nint hWnd, string reason);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShutdownBlockReasonDestroy(nint hWnd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AttachConsole(uint dwProcessId);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetDefaultDllDirectories(uint directoryFlags);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "RegOpenKeyExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyEx(nint hKey, string subKey, uint options, uint samDesired, out nint phkResult);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll", EntryPoint = "RegQueryValueExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueEx(nint hKey, string valueName, nint reserved, out uint type, byte[]? data, ref uint dataLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint GetFileType(SafeFileHandle hFile);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

    // Matches the exact 52-byte Win32 BY_HANDLE_FILE_INFORMATION ABI (FILETIME is two 4-byte DWORDs).
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    /// <summary>Reads the raw, unexpanded HKLM Machine PATH registry string (immune to process env-var spoofing).</summary>
    [SupportedOSPlatform("windows")]
    public static string? ReadRawMachinePath()
    {
        const string subKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
        if (RegOpenKeyEx(HkeyLocalMachine, subKey, 0, KeyQueryValue, out nint hKey) != 0)
        {
            return null;
        }

        try
        {
            uint size = 0;
            if (RegQueryValueEx(hKey, "Path", nint.Zero, out uint type, null, ref size) != 0 ||
                size == 0 ||
                (type != RegSz && type != RegExpandSz))
            {
                return null;
            }

            byte[] buffer = new byte[size];
            if (RegQueryValueEx(hKey, "Path", nint.Zero, out type, buffer, ref size) != 0)
            {
                return null;
            }

            return System.Text.Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    /// <summary>
    /// Opens an existing regular file on Windows with FILE_FLAG_OPEN_REPARSE_POINT and validates
    /// on the open handle that it is a regular disk file (eliminating leaf symlink TOCTOU).
    /// Throws <see cref="InvalidOperationException"/> when the target is not a regular file.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SafeFileHandle OpenRegularFileForWriteNoFollow(string fullPath, bool writeThrough)
    {
        uint flags = FileFlagOverlapped | FileFlagOpenReparsePoint | (writeThrough ? FileFlagWriteThrough : 0);
        SafeFileHandle handle = CreateFile(
            fullPath,
            GenericWrite | FileReadAttributes,
            FileShareRead,
            nint.Zero,
            OpenExisting,
            flags,
            nint.Zero);

        if (handle.IsInvalid)
        {
            int err = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw err switch
            {
                2 => new FileNotFoundException("File not found."),
                3 => new DirectoryNotFoundException("Directory not found."),
                5 => new UnauthorizedAccessException("Access denied."),
                _ => new IOException("Failed to open file.", unchecked((int)(0x80070000 | (uint)err)))
            };
        }

        try
        {
            if (GetFileType(handle) != FileTypeDisk ||
                !GetFileInformationByHandle(handle, out ByHandleFileInformation info) ||
                (info.FileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory | FileAttributeDevice)) != 0)
            {
                handle.Dispose();
                throw new InvalidOperationException("Target path is not a regular disk file.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
