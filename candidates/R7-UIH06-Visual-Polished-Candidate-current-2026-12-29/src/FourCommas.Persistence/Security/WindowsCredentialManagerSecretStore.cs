using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;

namespace FourCommas.Persistence.Security;

/// <summary>
/// Uses Generic Credentials in Windows Credential Manager. Returned byte arrays are caller-owned
/// and should be cleared with CryptographicOperations.ZeroMemory when no longer needed.
/// </summary>
public sealed class WindowsCredentialManagerSecretStore : ISecretStore
{
    private const uint Generic = 1;
    private const uint PersistLocalMachine = 2;
    private const int ErrorNotFound = 1168;

    public void Put(string environment, string name, ReadOnlySpan<byte> secret)
    {
        EnsureWindows();
        if (secret.IsEmpty)
        {
            throw new ArgumentException("Secret must not be empty.", nameof(secret));
        }

        var target = BuildTarget(environment, name);
        var blob = secret.ToArray();
        var blobPointer = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, blobPointer, blob.Length);
            var credential = new NativeCredential
            {
                Type = Generic,
                TargetName = target,
                CredentialBlobSize = checked((uint)blob.Length),
                CredentialBlob = blobPointer,
                Persist = PersistLocalMachine,
                UserName = Environment.UserName
            };

            if (!CredWrite(ref credential, 0))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows Credential Manager write failed.");
            }
        }
        finally
        {
            for (var index = 0; index < blob.Length; index++)
            {
                Marshal.WriteByte(blobPointer, index, 0);
            }

            Marshal.FreeHGlobal(blobPointer);
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    public byte[]? Get(string environment, string name)
    {
        EnsureWindows();
        var target = BuildTarget(environment, name);
        if (!CredRead(target, Generic, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                return null;
            }

            throw new Win32Exception(error, "Windows Credential Manager read failed.");
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlobSize > 5120)
            {
                throw new SecurityException("Stored credential blob size is invalid.");
            }

            var result = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, result, 0, result.Length);
            return result;
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    public bool Remove(string environment, string name)
    {
        EnsureWindows();
        if (CredDelete(BuildTarget(environment, name), Generic, 0))
        {
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        if (error == ErrorNotFound)
        {
            return false;
        }

        throw new Win32Exception(error, "Windows Credential Manager delete failed.");
    }

    private static string BuildTarget(string environment, string name)
    {
        if (environment is not ("development" or "simulation" or "production"))
        {
            throw new ArgumentException("Environment must be development, simulation or production.", nameof(environment));
        }

        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
        {
            throw new ArgumentException("Credential name is invalid.", nameof(name));
        }

        return $"4COMMAS/{environment}/{name}";
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Credential Manager storage requires Windows.");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}
