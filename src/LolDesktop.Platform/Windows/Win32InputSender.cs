using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LolDesktop.Platform.Common;

namespace LolDesktop.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class Win32InputSender : IInputSender
{
    private const string GameExecutableName = "League of Legends.exe";
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const uint KeyEventFUnicode = 0x0004;
    private const uint KeyEventFScanCode = 0x0008;
    private const ushort VkReturn = 0x0D;
    private const ushort DefaultEnterScanCode = 0x1C;
    private const uint MapVkToVsc = 0;
    private const int SwRestore = 9;

    private const int MinIntervalMs = 65;
    private const int MaxIntervalMs = 3500;
    private const int TrailingSleepMs = 150;
    private const int KeyStepDelayMs = 20;
    private const int ModifierPollAttempts = 100;
    private const int ModifierPollIntervalMs = 10;

    private static readonly int[] ModifierVirtualKeys =
    [
        0x10, 0xA0, 0xA1, // Shift, LShift, RShift
        0x11, 0xA2, 0xA3, // Ctrl, LCtrl, RCtrl
        0x12, 0xA4, 0xA5, // Alt, LAlt, RAlt
        0x5B, 0x5C        // LWin, RWin
    ];

    private readonly SemaphoreSlim _sendGate = new(1, 1);

    public async Task<(bool Ok, string? Error)> SendLinesAsync(
        IReadOnlyList<string> lines,
        int intervalMs,
        CancellationToken ct = default)
    {
        if (lines is null)
            return (false, "InvalidLines");

        if (!_sendGate.Wait(0))
            return (false, "SendInProgress");

        try
        {
            var sendable = new List<string>(lines.Count);
            foreach (string line in lines)
            {
                if (line is null)
                    continue;

                foreach (char ch in line)
                {
                    if (ch < 0x20 || ch == 0x7F)
                        return (false, "InvalidControlChar");
                }

                if (line.Length > 0)
                    sendable.Add(line);
            }

            if (sendable.Count == 0)
                return (true, null);

            if (ct.IsCancellationRequested)
                return (false, "Cancelled");

            if (!await EnsureGameForegroundAsync(ct).ConfigureAwait(false))
                return (false, "GameNotForeground");

            if (!await WaitForModifiersReleasedAsync(ct).ConfigureAwait(false))
                return (false, "ModifiersHeld");

            int clampedInterval = Math.Clamp(intervalMs, MinIntervalMs, MaxIntervalMs);
            ushort enterScan = (ushort)MapVirtualKeyW(VkReturn, MapVkToVsc);
            if (enterScan == 0)
                enterScan = DefaultEnterScanCode;

            for (int i = 0; i < sendable.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                if (!IsForegroundGame())
                    return (false, "GameNotForeground");

                if (!await SendEnterAsync(enterScan, ct).ConfigureAwait(false))
                    return (false, "SendInputFailed");

                await Task.Delay(KeyStepDelayMs, ct).ConfigureAwait(false);

                if (!SendUnicodeTextAtomic(sendable[i]))
                    return (false, "SendInputFailed");

                await Task.Delay(KeyStepDelayMs, ct).ConfigureAwait(false);

                if (!await SendEnterAsync(enterScan, ct).ConfigureAwait(false))
                    return (false, "SendInputFailed");

                if (i + 1 < sendable.Count)
                    await Task.Delay(clampedInterval, ct).ConfigureAwait(false);
            }

            await Task.Delay(TrailingSleepMs, ct).ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException)
        {
            return (false, "Cancelled");
        }
        finally
        {
            _sendGate.Release();
        }
    }

    private static async Task<bool> EnsureGameForegroundAsync(CancellationToken ct)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        _ = GetWindowThreadProcessId(fg, out uint fgPid);
        if (IsGameProcess(fgPid))
            return true;

        // Only restore/focus the game window if foreground currently belongs to our own process.
        if (fgPid != (uint)Environment.ProcessId)
            return false;

        IntPtr gameHwnd = FindGameWindow();
        if (gameHwnd == IntPtr.Zero)
            return false;

        if (IsIconic(gameHwnd))
            _ = ShowWindow(gameHwnd, SwRestore);

        _ = SetForegroundWindow(gameHwnd);

        for (int i = 0; i < 20; i++)
        {
            await Task.Delay(10, ct).ConfigureAwait(false);
            if (IsForegroundGame())
                return true;
        }

        return false;
    }

    private static bool IsForegroundGame()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero)
            return false;

        _ = GetWindowThreadProcessId(fg, out uint fgPid);
        return IsGameProcess(fgPid);
    }

    private static bool IsGameProcess(uint pid)
    {
        if (pid == 0)
            return false;

        IntPtr handle = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, pid);
        if (handle == IntPtr.Zero)
            return false;

        try
        {
            string? exePath = Win32ProcessProbe.QueryProcessImagePath(handle);
            if (string.IsNullOrEmpty(exePath))
                return false;

            string fileName = Path.GetFileName(exePath);
            return string.Equals(fileName, GameExecutableName, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static unsafe IntPtr FindGameWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows(&EnumWindowsCallback, (IntPtr)(&found));
        return found;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int EnumWindowsCallback(IntPtr hwnd, IntPtr lParam)
    {
        if (!IsWindowVisible(hwnd))
            return 1;

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (IsGameProcess(pid))
        {
            *(IntPtr*)lParam = hwnd;
            return 0;
        }

        return 1;
    }

    private static async Task<bool> WaitForModifiersReleasedAsync(CancellationToken ct)
    {
        for (int i = 0; i < ModifierPollAttempts; i++)
        {
            if (!AnyModifierDown())
                return true;

            await Task.Delay(ModifierPollIntervalMs, ct).ConfigureAwait(false);
        }

        return !AnyModifierDown();
    }

    private static bool AnyModifierDown()
    {
        foreach (int vk in ModifierVirtualKeys)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                return true;
        }

        return false;
    }

    private static async Task<bool> SendEnterAsync(ushort scanCode, CancellationToken ct)
    {
        bool enterDown = false;
        bool upOk = false;
        try
        {
            if (!SendScanKey(scanCode, keyUp: false))
                return false;

            enterDown = true;
            await Task.Delay(KeyStepDelayMs, ct).ConfigureAwait(false);
        }
        finally
        {
            if (enterDown)
                upOk = SendScanKey(scanCode, keyUp: true);
        }

        return upOk;
    }

    private static unsafe bool SendScanKey(ushort scanCode, bool keyUp)
    {
        Input input = new()
        {
            Type = InputKeyboard,
            Data = new InputUnion
            {
                Ki = new KeyboardInput
                {
                    WVk = 0,
                    WScan = scanCode,
                    DwFlags = keyUp ? (KeyEventFScanCode | KeyEventFKeyUp) : KeyEventFScanCode,
                    Time = 0,
                    DwExtraInfo = UIntPtr.Zero
                }
            }
        };

        return SendInput(1, &input, sizeof(Input)) == 1;
    }

    private static unsafe bool SendUnicodeTextAtomic(string text)
    {
        if (text.Length == 0)
            return true;

        int count = checked(text.Length * 2);
        Input[] inputs = new Input[count];
        for (int i = 0; i < text.Length; i++)
        {
            ushort unit = text[i];
            int idx = i * 2;
            inputs[idx] = new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Ki = new KeyboardInput
                    {
                        WVk = 0,
                        WScan = unit,
                        DwFlags = KeyEventFUnicode,
                        Time = 0,
                        DwExtraInfo = UIntPtr.Zero
                    }
                }
            };
            inputs[idx + 1] = new Input
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Ki = new KeyboardInput
                    {
                        WVk = 0,
                        WScan = unit,
                        DwFlags = KeyEventFUnicode | KeyEventFKeyUp,
                        Time = 0,
                        DwExtraInfo = UIntPtr.Zero
                    }
                }
            };
        }

        fixed (Input* ptr = inputs)
        {
            return SendInput((uint)count, ptr, sizeof(Input)) == (uint)count;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mi;
        [FieldOffset(0)] public KeyboardInput Ki;
        [FieldOffset(0)] public HardwareInput Hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint DwFlags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort WVk;
        public ushort WScan;
        public uint DwFlags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint UMsg;
        public ushort WParamL;
        public ushort WParamH;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial uint SendInput(uint cInputs, Input* pInputs, int cbSize);

    [LibraryImport("user32.dll")]
    private static partial uint MapVirtualKeyW(uint uCode, uint uMapType);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(IntPtr hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool EnumWindows(
        delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int> lpEnumFunc,
        IntPtr lParam);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(
        uint dwDesiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint dwProcessId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr hObject);
}
