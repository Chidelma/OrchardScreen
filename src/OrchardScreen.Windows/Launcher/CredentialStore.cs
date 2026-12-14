using System.Runtime.InteropServices;
using System.Text;

namespace OrchardScreen.Windows;

/// <summary>Mac passwords in Windows Credential Manager (generic credentials, per Windows user).</summary>
public static partial class CredentialStore
{
    private const int Generic = 1, PersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public int Flags, Type;
        public nint TargetName, Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public nint CredentialBlob;
        public int Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredRead(string target, int type, int flags, out nint credential);

    [LibraryImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredWrite(in Credential credential, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CredDelete(string target, int type, int flags);

    [LibraryImport("advapi32.dll", EntryPoint = "CredFree")]
    private static partial void CredFree(nint buffer);

    private static string Target(SavedHost host) => $"OrchardScreen:{host.Key}";

    public static string? Read(SavedHost host)
    {
        if (!CredRead(Target(host), Generic, 0, out nint pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally { CredFree(pointer); }
    }

    public static void Write(SavedHost host, string password)
    {
        byte[] blob = Encoding.Unicode.GetBytes(password);
        nint target = Marshal.StringToHGlobalUni(Target(host)), user = Marshal.StringToHGlobalUni(host.User);
        nint data = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, data, blob.Length);
            var credential = new Credential
            {
                Type = Generic, TargetName = target, UserName = user, Persist = PersistLocalMachine,
                CredentialBlob = data, CredentialBlobSize = blob.Length,
            };
            if (!CredWrite(credential, 0)) throw new System.ComponentModel.Win32Exception();
        }
        finally
        {
            Marshal.Copy(new byte[blob.Length], 0, data, blob.Length);
            Array.Clear(blob);
            Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(target);
            Marshal.FreeHGlobal(user);
        }
    }

    public static void Delete(SavedHost host) => CredDelete(Target(host), Generic, 0);
}
