using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using LolDesktop.Platform.Common;

namespace LolDesktop.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class Win32ProcessProbe : IProcessLockfileProbe
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;
    private const int StatusSuccess = 0;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int StatusBufferOverflow = unchecked((int)0x80000005);
    private const uint MaxCommandLineBufferBytes = 1024 * 1024;
    private const string LeagueClientUxName = "LeagueClientUx";

    public ProcessProbeInfo? ProbeLeagueClient()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(LeagueClientUxName);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }

        try
        {
            foreach (Process proc in processes)
            {
                int pid;
                try
                {
                    pid = proc.Id;
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                ProcessProbeInfo? info = TryProbePid(pid);
                if (info is not null)
                    return info;
            }
        }
        finally
        {
            foreach (Process proc in processes)
                proc.Dispose();
        }

        return null;
    }

    private static ProcessProbeInfo? TryProbePid(int pid)
    {
        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, (uint)pid);
        if (handle == IntPtr.Zero)
            return null;

        try
        {
            string? exePath = QueryProcessImagePath(handle);
            string? fallbackInstallDir = string.IsNullOrEmpty(exePath) ? null : Path.GetDirectoryName(exePath);
            string? commandLine = QueryProcessCommandLine(handle);
            if (string.IsNullOrWhiteSpace(commandLine))
                return null;

            return ParseCommandLine(commandLine, fallbackInstallDir);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    internal static unsafe string? QueryProcessImagePath(IntPtr processHandle)
    {
        const int InitialChars = 512;
        const int MaxChars = 32768;

        int capacity = InitialChars;
        while (capacity <= MaxChars)
        {
            char[] buffer = new char[capacity];
            uint size = (uint)capacity;
            fixed (char* ptr = buffer)
            {
                if (QueryFullProcessImageNameW(processHandle, 0, ptr, ref size))
                {
                    return size > 0 ? new string(ptr, 0, (int)size) : null;
                }
            }

            int err = Marshal.GetLastPInvokeError();
            if (err != 122) // ERROR_INSUFFICIENT_BUFFER
                return null;

            capacity *= 2;
        }

        return null;
    }

    private static unsafe string? QueryProcessCommandLine(IntPtr processHandle)
    {
        uint requiredLength = 0;
        int status = NtQueryInformationProcess(
            processHandle,
            ProcessCommandLineInformation,
            null,
            0,
            out requiredLength);

        if (status != StatusInfoLengthMismatch &&
            status != StatusBufferTooSmall &&
            status != StatusBufferOverflow)
        {
            return null;
        }

        uint allocSize = Math.Max(requiredLength, 512u);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (allocSize == 0 || allocSize > MaxCommandLineBufferBytes)
                return null;

            void* buffer = NativeMemory.Alloc(allocSize);
            try
            {
                status = NtQueryInformationProcess(
                    processHandle,
                    ProcessCommandLineInformation,
                    buffer,
                    allocSize,
                    out requiredLength);

                if (status == StatusSuccess)
                {
                    if (allocSize < (uint)sizeof(UnicodeString))
                        return null;

                    UnicodeString us = *(UnicodeString*)buffer;
                    if (us.Length == 0 || (us.Length & 1) != 0 || us.Buffer == IntPtr.Zero)
                        return null;

                    nuint start = (nuint)buffer;
                    nuint end = start + allocSize;
                    nuint strStart = (nuint)us.Buffer;
                    if (strStart < start || strStart > end || us.Length > end - strStart)
                        return null;

                    return new string((char*)us.Buffer, 0, us.Length / 2);
                }

                if (status != StatusInfoLengthMismatch &&
                    status != StatusBufferTooSmall &&
                    status != StatusBufferOverflow)
                {
                    return null;
                }

                uint nextSize = Math.Max(requiredLength, allocSize);
                if (nextSize <= allocSize)
                {
                    if (allocSize > MaxCommandLineBufferBytes - 1024)
                        return null;
                    nextSize = allocSize + 1024;
                }
                else if (nextSize <= MaxCommandLineBufferBytes - 256)
                {
                    nextSize += 256;
                }

                allocSize = nextSize;
            }
            finally
            {
                NativeMemory.Free(buffer);
            }
        }

        return null;
    }

    internal static ProcessProbeInfo? ParseCommandLine(string commandLine, string? fallbackInstallDir)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        int port = 0;
        string? password = null;
        int? riotPort = null;
        string? riotAuthToken = null;
        string? platformId = null;
        string? installDir = null;

        foreach (string arg in SplitCommandLine(commandLine))
        {
            if (TryExtractValue(arg, "--app-port=", out string? portStr) &&
                int.TryParse(portStr, out int parsedPort) &&
                parsedPort is > 0 and <= 65535)
            {
                port = parsedPort;
            }
            else if (TryExtractValue(arg, "--remoting-auth-token=", out string? token) &&
                     !string.IsNullOrEmpty(token))
            {
                password = token;
            }
            else if (TryExtractValue(arg, "--riotclient-app-port=", out string? riotPortStr) &&
                     int.TryParse(riotPortStr, out int parsedRiotPort) &&
                     parsedRiotPort is > 0 and <= 65535)
            {
                riotPort = parsedRiotPort;
            }
            else if (TryExtractValue(arg, "--riotclient-auth-token=", out string? riotToken) &&
                     !string.IsNullOrEmpty(riotToken))
            {
                riotAuthToken = riotToken;
            }
            else if (TryExtractValue(arg, "--rso_platform_id=", out string? plat) &&
                     !string.IsNullOrEmpty(plat))
            {
                platformId = plat;
            }
            else if (TryExtractValue(arg, "--install-directory=", out string? dir) &&
                     !string.IsNullOrWhiteSpace(dir))
            {
                installDir = dir.Trim();
            }
        }

        if (port <= 0 || string.IsNullOrEmpty(password))
            return null;

        return new ProcessProbeInfo(
            Port: port,
            Password: password,
            RiotPort: riotPort,
            RiotAuthToken: riotAuthToken,
            PlatformId: platformId,
            InstallDir: installDir ?? fallbackInstallDir);
    }

    private static bool TryExtractValue(string arg, string prefix, out string? value)
    {
        if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            value = arg[prefix.Length..].Trim();
            return true;
        }

        value = null;
        return false;
    }

    internal static List<string> SplitCommandLine(string commandLine)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        bool hasToken = false;
        int i = 0;

        while (i < commandLine.Length)
        {
            char c = commandLine[i];

            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    args.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                i++;
                continue;
            }

            hasToken = true;

            if (c == '\\')
            {
                int backslashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    current.Append('\\', backslashes / 2);
                    if ((backslashes & 1) != 0)
                    {
                        current.Append('"');
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                    i++;
                }
                else
                {
                    current.Append('\\', backslashes);
                }
                continue;
            }

            if (c == '"')
            {
                inQuotes = !inQuotes;
                i++;
                continue;
            }

            current.Append(c);
            i++;
        }

        if (hasToken)
            args.Add(current.ToString());

        return args;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        char* lpExeName,
        ref uint lpdwSize);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        void* processInformation,
        uint processInformationLength,
        out uint returnLength);
}
