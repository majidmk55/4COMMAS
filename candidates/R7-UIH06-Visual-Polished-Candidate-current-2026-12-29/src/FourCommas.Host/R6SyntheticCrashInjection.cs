using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FourCommas.Host;

/// <summary>Disabled in normal builds. Test crashes are confined to an explicitly named disposable temp root.</summary>
internal static class R6SyntheticCrashInjection
{
    private const uint GenericWrite = 0x40000000;
    private const uint FileReadAttributes = 0x00000080;
    private const uint FileListDirectory = 0x00000001;
    private const uint FileAddFile = 0x00000002;
    private const uint Synchronize = 0x00100000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint ObjCaseInsensitive = 0x00000040;
    private const uint FileCreate = 2;
    private const uint FileNonDirectoryFile = 0x00000040;
    private const uint FileSynchronousIoNonAlert = 0x00000020;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;

    private static readonly HashSet<string> Boundaries = new(StringComparer.Ordinal)
    {
        "after-deal-persisted",
        "after-coordinator-intent-persisted",
        "after-w5-projection",
        "after-w5-operation-prepared",
        "after-c-reservation-persisted",
        "after-dispatch-claim-unknown",
        "after-acknowledgement-persisted",
        "after-fill-persisted",
        "after-first-b06-event-persisted",
        "after-averaging-first-b06-event-persisted",
        "after-settlement-persisted",
        "after-deal-open-persisted",
        "after-averaging-deal-version-persisted",
        "before-averaging-partial-fill",
        "before-averaging-terminal-fill",
        "before-averaging-partial-b06",
        "before-averaging-terminal-b06",
        "after-averaging-partial-b06",
        "after-averaging-terminal-b06-before-projection",
        "after-exit-fill-persisted",
        "after-exit-b06-before-receipt",
        "after-exit-receipt-before-projection",
        "after-exit-projection-persisted",
        "after-exit-continuation-fill-persisted",
        "after-exit-continuation-b06-before-receipt",
        "after-exit-continuation-receipt-before-projection",
        "after-exit-continuation-projection-persisted"
    };

    public static void Hit(string boundary, Guid dealId, Guid? intentId, Guid? operationId)
    {
#if R6_SYNTHETIC_CRASH_TESTING
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"), "Development", StringComparison.Ordinal) ||
            !string.Equals(Environment.GetEnvironmentVariable("OfflineBcd__Enabled"), "true", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Environment.GetEnvironmentVariable("FOURCOMMAS_R6_CRASH_TESTING"), "enabled", StringComparison.Ordinal) ||
            !Boundaries.Contains(boundary) ||
            !string.Equals(Environment.GetEnvironmentVariable("FOURCOMMAS_R6_CRASH_AT"), boundary, StringComparison.Ordinal))
            return;

        var rootValue = Environment.GetEnvironmentVariable("LocalDataRoot");
        if (string.IsNullOrWhiteSpace(rootValue)) return;
        using var root = OpenAuthorizedRoot(rootValue);
        var markerName = $".4commas-r6-crash-{boundary}-{Environment.ProcessId}.json";
        var marker = CreateRelativeFile(root, markerName);
        var record = JsonSerializer.SerializeToUtf8Bytes(new
        {
            boundary,
            reached = true,
            processId = Environment.ProcessId,
            recordedAtUtc = DateTimeOffset.UtcNow,
            dealId,
            intentId,
            operationId,
            dataRoot = GetFinalPath(root)
        });
        using (var stream = new FileStream(marker, FileAccess.Write, 4096, isAsync: false))
        {
            stream.Write(record);
            stream.Flush(flushToDisk: true);
        }
        Process.GetCurrentProcess().Kill();
#endif
    }

#if R6_SYNTHETIC_CRASH_TESTING
    private static SafeFileHandle OpenAuthorizedRoot(string configuredRoot)
    {
        var rootPath = Path.GetFullPath(configuredRoot);
        var tempPath = Path.GetFullPath(Path.GetTempPath());
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(rootPath));
        var relativeToTemp = Path.GetRelativePath(tempPath, rootPath);
        if (!(leaf.StartsWith("4Commas-R6-Disposable-", StringComparison.OrdinalIgnoreCase) ||
              leaf.StartsWith("4Commas-R7-Disposable-", StringComparison.OrdinalIgnoreCase)) ||
            relativeToTemp == "." || relativeToTemp == ".." ||
            relativeToTemp.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativeToTemp))
            throw new InvalidOperationException("Process-crash testing requires a disposable R6/R7 data directory below the system temp root.");
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException("R6 disposable data root must already exist.");
        EnsureNoReparseComponents(rootPath);

        var root = CreateFile(rootPath, FileAddFile | FileReadAttributes,
            ShareRead | ShareWrite, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (root.IsInvalid)
        {
            root.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not open R6 disposable data root.");
        }
        if (!GetFileInformationByHandle(root, out var info) ||
            (info.FileAttributes & FileAttributeDirectory) == 0 ||
            (info.FileAttributes & FileAttributeReparsePoint) != 0)
        {
            root.Dispose();
            throw new InvalidOperationException("R6 disposable data root is not a plain directory.");
        }

        var rootFinal = NormalizeFinalPath(GetFinalPath(root));
        var tempFinal = NormalizeFinalPath(tempPath);
        var relativeFinal = Path.GetRelativePath(tempFinal, rootFinal);
        if (relativeFinal == ".." || relativeFinal.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativeFinal))
        {
            root.Dispose();
            throw new InvalidOperationException("R6 disposable data root resolves outside the system temp directory.");
        }
        return root;
    }

    private static void EnsureNoReparseComponents(string path)
    {
        var full = Path.GetFullPath(path);
        var volume = Path.GetPathRoot(full) ?? throw new InvalidOperationException("R6 root volume is missing.");
        var current = volume;
        foreach (var segment in full[volume.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("R6 crash testing refuses a root path containing a symlink, junction or reparse point.");
        }
    }

    private static SafeFileHandle CreateRelativeFile(SafeFileHandle root, string fileName)
    {
        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(Path.DirectorySeparatorChar) || fileName.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException("R6 crash marker name is invalid.");

        var nameBuffer = Marshal.StringToHGlobalUni(fileName);
        var unicodeName = new UnicodeString
        {
            Length = checked((ushort)(fileName.Length * sizeof(char))),
            MaximumLength = checked((ushort)((fileName.Length + 1) * sizeof(char))),
            Buffer = nameBuffer
        };
        var unicodeNamePointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var objectAttributes = new ObjectAttributes
        {
            Length = Marshal.SizeOf<ObjectAttributes>(),
            RootDirectory = root.DangerousGetHandle(),
            ObjectName = unicodeNamePointer,
            Attributes = ObjCaseInsensitive
        };
        Marshal.StructureToPtr(unicodeName, unicodeNamePointer, false);
        SafeFileHandle? marker = null;
        try
        {
            var status = NtCreateFile(out marker, GenericWrite | FileReadAttributes | Synchronize,
                ref objectAttributes, out IoStatusBlock _, IntPtr.Zero, 0, 0, FileCreate,
                FileNonDirectoryFile | FileSynchronousIoNonAlert | FileOpenReparsePoint,
                IntPtr.Zero, 0);
            if (status < 0 || marker is null || marker.IsInvalid)
            {
                marker?.Dispose();
                throw new Win32Exception(status, "R6 crash marker creation failed or an existing marker was preserved.");
            }
            if (!GetFileInformationByHandle(marker, out var info) ||
                (info.FileAttributes & FileAttributeDirectory) != 0 ||
                (info.FileAttributes & FileAttributeReparsePoint) != 0)
                throw new InvalidOperationException("R6 crash marker handle is not a newly created plain file.");

            var rootFinal = NormalizeFinalPath(GetFinalPath(root));
            var markerFinal = NormalizeFinalPath(GetFinalPath(marker));
            var relative = Path.GetRelativePath(rootFinal, markerFinal);
            if (relative != Path.GetFileName(relative) || relative == ".." || Path.IsPathRooted(relative))
                throw new InvalidOperationException("R6 crash marker handle resolved outside the verified disposable root.");
            return marker;
        }
        catch
        {
            marker?.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(unicodeNamePointer);
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private static string GetFinalPath(SafeFileHandle handle)
    {
        var buffer = new StringBuilder(1024);
        var count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
        if (count == 0 || count >= buffer.Capacity)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resolve R6 crash-test handle path.");
        return buffer.ToString();
    }

    private static string NormalizeFinalPath(string path) => Path.GetFullPath(path.Replace("\\\\?\\", string.Empty,
        StringComparison.Ordinal)).TrimEnd(Path.DirectorySeparatorChar);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint pathLength, uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle fileHandle, uint desiredAccess,
        ref ObjectAttributes objectAttributes, out IoStatusBlock ioStatusBlock, IntPtr allocationSize,
        uint fileAttributes, uint shareAccess, uint createDisposition, uint createOptions,
        IntPtr extendedAttributes, uint extendedAttributesLength);
#endif
}

