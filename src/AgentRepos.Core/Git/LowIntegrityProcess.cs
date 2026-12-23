using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentRepos.Core.Git;

/// <summary>
/// Starts a program that can read the files of the user but cannot change them. Windows refuses each write of a process with
/// low integrity, except in folders that are marked for it. Needs no elevation.
/// Reason: "git merge-tree --write-tree" does not write an object that exists already, but it updates the write time of the
/// object file or of the whole pack, also when the object folder is redirected with GIT_OBJECT_DIRECTORY.
/// </summary>
internal static unsafe partial class LowIntegrityProcess
{
    public sealed record Child(Process Process, StreamWriter In, StreamReader Out, StreamReader Err);

    /// <summary>Makes a folder in which a process with low integrity can write. The parent folder must exist.</summary>
    public static void CreateWritableFolder(string folder)
    {
        using var user = WindowsIdentity.GetCurrent();
        // Full access for the user, SYSTEM and administrators only, and the mark "low" for the folder and everything in it.
        // A mark on an existing folder would need the right to change its owner, which the user does not have everywhere.
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"D:P(A;OICI;FA;;;{user.User})(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)S:(ML;OICI;NW;;;LW)", 1, out nint descriptor, null)) throw new Win32Exception();
        try
        {
            var security = new SecurityAttributes { Size = (uint)sizeof(SecurityAttributes), Descriptor = descriptor };
            if (!CreateDirectory(folder, &security)) throw new Win32Exception();
        }
        finally { LocalFree(descriptor); }
    }

    /// <summary>False: Windows does not refuse the writes there, because the drive stores no access rights or another computer decides about them.</summary>
    public static bool Protects(string folder)
    {
        try
        {
            return Path.GetPathRoot(GitFiles.FinalPath(folder)) is [not '\\', ..] root && new DriveInfo(root) is { DriveType: not DriveType.Network, DriveFormat: "NTFS" or "ReFS" };
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <param name="info">File, arguments, folder and environment. Everything else is fixed.</param>
    public static Child Start(ProcessStartInfo info, bool background)
    {
        var commandLine = ('"' + info.FileName + "\" " + string.Join(' ', info.ArgumentList.Select(Quote)) + '\0').ToCharArray();
        var environment = string.Concat(info.Environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).Select(e => e.Key + "=" + e.Value + "\0")) + "\0";
        using var token = CreateToken();
        var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        try
        {
            var inherited = stackalloc nint[3] { input.ClientSafePipeHandle.DangerousGetHandle(), output.ClientSafePipeHandle.DangerousGetHandle(), error.ClientSafePipeHandle.DangerousGetHandle() };
            nuint size = 0;
            InitializeProcThreadAttributeList(0, 1, 0, ref size);
            var attributes = stackalloc byte[(int)size];
            const nuint handleList = 0x20002;
            if (!InitializeProcThreadAttributeList((nint)attributes, 1, 0, ref size) || !UpdateProcThreadAttribute((nint)attributes, 0, handleList, inherited, (nuint)(3 * sizeof(nint)), 0, 0)) throw new Win32Exception();
            const uint useStdHandles = 0x100, suspended = 4, noWindow = 0x08000000, unicodeEnvironment = 0x400, extendedInfo = 0x80000, belowNormal = 0x4000;
            var start = new StartupInfoEx { Size = (uint)sizeof(StartupInfoEx), Flags = useStdHandles, In = inherited[0], Out = inherited[1], Err = inherited[2], Attributes = (nint)attributes };
            ProcessInfo child;
            bool ok; int code;
            fixed (char* c = commandLine) fixed (char* e = environment)
            {
                ok = CreateProcessAsUser(token, info.FileName, c, 0, 0, true, suspended | noWindow | unicodeEnvironment | extendedInfo | (background ? belowNormal : 0), e, info.WorkingDirectory, &start, &child);
                code = Marshal.GetLastPInvokeError();
            }
            DeleteProcThreadAttributeList((nint)attributes);
            if (!ok) throw new Win32Exception(code);
            Process process;
            // Process cannot open a process that has ended already, so the child waits until there is a handle for it
            try { process = Process.GetProcessById(child.ProcessId); _ = process.SafeHandle; ResumeThread(child.Thread); }
            catch { TerminateProcess(child.Process, 1); throw; }
            finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
            var utf8 = new UTF8Encoding(false);
            return new(process, new(input, utf8), new(output, utf8), new(error, utf8));
        }
        catch { input.Dispose(); output.Dispose(); error.Dispose(); throw; }
        finally
        {
            // Only the child has the other ends now, so that a read ends when the child ends
            foreach (var p in (ReadOnlySpan<AnonymousPipeServerStream>)[input, output, error]) try { p.DisposeLocalCopyOfClientHandle(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Backslashes count double only in front of a quote.</summary>
    internal static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.AsSpan().IndexOfAny(" \t\"") < 0) return arg;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            sb.Append('\\', c == '"' ? 2 * slashes + 1 : slashes).Append(c);
            slashes = 0;
        }
        return sb.Append('\\', 2 * slashes).Append('"').ToString();
    }

    /// <summary>A copy of the token of this process with low integrity.</summary>
    static SafeAccessTokenHandle CreateToken()
    {
        const uint assignPrimary = 1, duplicate = 2, query = 8, adjustDefault = 0x80;
        if (!OpenProcessToken(GetCurrentProcess(), assignPrimary | duplicate | query | adjustDefault, out var own)) throw new Win32Exception();
        using var _ = own;
        if (!DuplicateTokenEx(own, assignPrimary | duplicate | query | adjustDefault, 0, 2, 1, out var token)) throw new Win32Exception(); // SecurityImpersonation, TokenPrimary
        var sid = new SecurityIdentifier("S-1-16-4096");
        var bytes = stackalloc byte[SecurityIdentifier.MaxBinaryLength];
        var managed = new byte[sid.BinaryLength]; sid.GetBinaryForm(managed, 0); managed.CopyTo(new Span<byte>(bytes, managed.Length));
        var label = new TokenLabel { Sid = (nint)bytes, Attributes = 0x20 }; // SE_GROUP_INTEGRITY
        const int integrityLevel = 25;
        if (SetTokenInformation(token, integrityLevel, &label, (uint)(sizeof(TokenLabel) + managed.Length))) return token;
        var x = new Win32Exception(); token.Dispose(); throw x;
    }

    [StructLayout(LayoutKind.Sequential)] struct SecurityAttributes { public uint Size; public nint Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential)] struct TokenLabel { public nint Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] struct ProcessInfo { public nint Process, Thread; public int ProcessId, ThreadId; }
    [StructLayout(LayoutKind.Sequential)] struct StartupInfoEx
    {
        public uint Size; public nint Reserved, Desktop, Title; public uint X, Y, Width, Height, Columns, Rows, Fill, Flags; public ushort Show, Reserved2; public nint Reserved3, In, Out, Err;
        public nint Attributes;
    }

    [LibraryImport("kernel32.dll")] private static partial nint GetCurrentProcess();
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint h);
    [LibraryImport("kernel32.dll")] private static partial nint LocalFree(nint p);
    [LibraryImport("kernel32.dll")] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool InitializeProcThreadAttributeList(nint list, int count, uint flags, ref nuint size);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returnSize);
    [LibraryImport("kernel32.dll")] private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, nint attributes, int level, int type, out SafeAccessTokenHandle copy);
    [LibraryImport("advapi32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetTokenInformation(SafeAccessTokenHandle token, int type, void* info, uint length);
    [LibraryImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUser(SafeAccessTokenHandle token, string file, char* commandLine, nint processAttributes, nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, void* environment, string folder, StartupInfoEx* start, ProcessInfo* info);
    [LibraryImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text, uint revision, out nint descriptor, uint* size);
    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CreateDirectory(string path, SecurityAttributes* security);
}
