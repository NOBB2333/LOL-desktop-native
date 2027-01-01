using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using LolDesktop.Platform.Common;

namespace LolDesktop.Platform.Windows;

[SupportedOSPlatform("windows")]
public sealed partial class Win32GlobalHotkeyService : IGlobalHotkeyService
{
    private const int WhKeyboardLl = 13;
    private const int HcAction = 0;
    private const uint WmQuit = 0x0012;
    private const uint WmKeyDown = 0x0100;
    private const uint WmKeyUp = 0x0101;
    private const uint WmSysKeyDown = 0x0104;
    private const uint WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x10;
    private const uint PmNoRemove = 0x0000;

    private const uint ModCtrl = 1 << 0;
    private const uint ModAlt = 1 << 1;
    private const uint ModShift = 1 << 2;
    private const uint ModWin = 1 << 3;

    private const int RingCapacity = 32;

    [ThreadStatic]
    private static Win32GlobalHotkeyService? t_instance;

    private readonly Lock _stateLock = new();
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _hookThread;
    private readonly HashSet<uint> _pressedKeys = [];
    private readonly string[] _ringBuffer = new string[RingCapacity];

    private int _ringHead;
    private int _ringCount;
    private CompiledBinding[] _bindings = [];
    private bool _captureMode;
    private int _sendingDepth;
    private string? _pendingId;
    private uint _threadId;
    private IntPtr _hook;
    private int _disposed;

    public event Action<string>? HotkeyTriggered;

    public Win32GlobalHotkeyService()
    {
        _hookThread = new Thread(HookThreadMain)
        {
            IsBackground = true,
            Name = "LolDesktop.GlobalHotkeyHook"
        };
        _hookThread.Start();
    }

    public void SetBindings(IReadOnlyList<(string Id, string Key)> bindings)
    {
        if (bindings is null)
            return;

        var compiled = new List<CompiledBinding>(bindings.Count);
        foreach ((string id, string key) in bindings)
        {
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(key))
                continue;

            if (TryParseBinding(key, out uint mods, out uint vk))
                compiled.Add(new CompiledBinding(id.Trim(), mods, vk));
        }

        lock (_stateLock)
        {
            _bindings = [.. compiled];
            _pendingId = null;
        }
    }

    public void SetCaptureMode(bool active)
    {
        lock (_stateLock)
        {
            _captureMode = active;
            if (active)
                _pendingId = null;
        }
    }

    public void BeginSend(string id)
    {
        _ = id;
        lock (_stateLock)
        {
            _sendingDepth++;
            _pendingId = null;
        }
    }

    public void EndSend()
    {
        lock (_stateLock)
        {
            if (_sendingDepth > 0)
                _sendingDepth--;
        }
    }

    public IReadOnlyList<string> DrainEvents()
    {
        lock (_stateLock)
        {
            if (_ringCount == 0)
                return [];

            string[] result = new string[_ringCount];
            for (int i = 0; i < _ringCount; i++)
                result[i] = _ringBuffer[(_ringHead + i) % RingCapacity];

            _ringHead = 0;
            _ringCount = 0;
            return result;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _ = _ready.Wait(TimeSpan.FromSeconds(2));

        uint threadId = Volatile.Read(ref _threadId);
        if (threadId != 0)
            _ = PostThreadMessageW(threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);

        if (_hookThread.IsAlive && Environment.CurrentManagedThreadId != _hookThread.ManagedThreadId)
            _ = _hookThread.Join(TimeSpan.FromSeconds(2));

        _ready.Dispose();
        GC.SuppressFinalize(this);
    }

    private unsafe void HookThreadMain()
    {
        // Force creation of this thread's message queue before signaling ready.
        _ = PeekMessageW(out _, IntPtr.Zero, 0, 0, PmNoRemove);
        Volatile.Write(ref _threadId, GetCurrentThreadId());

        if (Volatile.Read(ref _disposed) != 0)
        {
            _ready.Set();
            return;
        }

        t_instance = this;
        IntPtr module = GetModuleHandleW(null);
        IntPtr hook = SetWindowsHookExW(WhKeyboardLl, &LowLevelKeyboardProc, module, 0);
        Volatile.Write(ref _hook, hook);
        _ready.Set();

        try
        {
            if (hook == IntPtr.Zero || Volatile.Read(ref _disposed) != 0)
                return;

            while (GetMessageW(out Msg msg, IntPtr.Zero, 0, 0) > 0)
            {
                _ = TranslateMessage(in msg);
                _ = DispatchMessageW(in msg);
            }
        }
        finally
        {
            if (hook != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(hook);
                Volatile.Write(ref _hook, IntPtr.Zero);
            }
            t_instance = null;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        Win32GlobalHotkeyService? self = t_instance;
        IntPtr hook = self is null ? IntPtr.Zero : Volatile.Read(ref self._hook);

        if (self is not null && nCode == HcAction && lParam != IntPtr.Zero)
        {
            uint msg = (uint)wParam;
            if (msg is WmKeyDown or WmSysKeyDown or WmKeyUp or WmSysKeyUp)
            {
                KbdLlHookStruct info = *(KbdLlHookStruct*)lParam;
                if ((info.Flags & LlkhfInjected) == 0)
                {
                    bool isDown = msg is WmKeyDown or WmSysKeyDown;
                    self.HandleKeyEvent(info.VkCode, isDown);
                }
            }
        }

        return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    private void HandleKeyEvent(uint rawVk, bool isDown)
    {
        Action<string>? handler = HotkeyTriggered;
        string? triggerId = null;

        lock (_stateLock)
        {
            if (isDown)
            {
                // Ignore OS auto-repeat events for keys already held down.
                if (!_pressedKeys.Add(rawVk))
                    return;

                // Prune any stale keys (e.g. missed keyup during UAC/Win+L) other than the current key.
                PruneStaleKeysLocked(rawVk);

                if (_captureMode || _sendingDepth > 0 || _bindings.Length == 0)
                    return;

                if (IsModifierKey(rawVk))
                    return;

                uint activeMods = GetActiveModifiersLocked();
                foreach (CompiledBinding binding in _bindings)
                {
                    if (binding.Vk == rawVk && binding.Modifiers == activeMods)
                    {
                        _pendingId = binding.Id;
                        break;
                    }
                }
            }
            else
            {
                _pressedKeys.Remove(rawVk);
                PruneStaleKeysLocked(rawVk);

                if (_captureMode || _sendingDepth > 0)
                {
                    _pendingId = null;
                    return;
                }

                if (_pendingId is not null && _pressedKeys.Count == 0)
                {
                    triggerId = _pendingId;
                    _pendingId = null;
                    // Deliver exactly once: enqueue only when there are no event subscribers.
                    if (handler is null)
                        EnqueueLocked(triggerId);
                }
            }
        }

        if (triggerId is not null && handler is not null)
        {
            _ = ThreadPool.QueueUserWorkItem(static state =>
            {
                var (callback, id) = ((Action<string>, string))state!;
                callback(id);
            }, (handler, triggerId));
        }
    }

    private void PruneStaleKeysLocked(uint currentVk)
    {
        if (_pressedKeys.Count == 0)
            return;

        List<uint>? stale = null;
        foreach (uint vk in _pressedKeys)
        {
            if (vk == currentVk)
                continue;

            if ((GetAsyncKeyState((int)vk) & 0x8000) == 0)
            {
                stale ??= [];
                stale.Add(vk);
            }
        }

        if (stale is not null)
        {
            foreach (uint vk in stale)
                _pressedKeys.Remove(vk);
        }
    }

    private uint GetActiveModifiersLocked()
    {
        uint mods = 0;
        foreach (uint vk in _pressedKeys)
            mods |= ModifierBit(vk);

        return mods;
    }

    private void EnqueueLocked(string id)
    {
        if (_ringCount == RingCapacity)
        {
            _ringBuffer[_ringHead] = id;
            _ringHead = (_ringHead + 1) % RingCapacity;
            return;
        }

        int tail = (_ringHead + _ringCount) % RingCapacity;
        _ringBuffer[tail] = id;
        _ringCount++;
    }

    internal static bool TryParseBinding(string keySpec, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        if (string.IsNullOrWhiteSpace(keySpec))
            return false;

        string[] parts = keySpec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        bool hasKey = false;
        foreach (string rawPart in parts)
        {
            string token = rawPart.ToUpperInvariant();
            switch (token)
            {
                case "CTRL":
                case "CONTROL":
                case "COMMANDORCONTROL":
                case "CMDORCTRL":
                    modifiers |= ModCtrl;
                    continue;
                case "ALT":
                case "OPTION":
                    modifiers |= ModAlt;
                    continue;
                case "SHIFT":
                    modifiers |= ModShift;
                    continue;
                case "WIN":
                case "WINDOWS":
                case "SUPER":
                case "META":
                    modifiers |= ModWin;
                    continue;
            }

            if (hasKey)
                return false;

            if (!TryMapVirtualKey(token, out vk))
                return false;

            hasKey = true;
        }

        return hasKey;
    }

    private static bool TryMapVirtualKey(string upperToken, out uint vk)
    {
        vk = 0;

        if (upperToken.Length == 1)
        {
            char c = upperToken[0];
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                return true;
            }

            if (c is >= '0' and <= '9')
            {
                vk = c;
                return true;
            }

            return c switch
            {
                '`' => Assign(0xC0, out vk),
                '-' => Assign(0xBD, out vk),
                '=' => Assign(0xBB, out vk),
                '[' => Assign(0xDB, out vk),
                ']' => Assign(0xDD, out vk),
                '\\' => Assign(0xDC, out vk),
                ';' => Assign(0xBA, out vk),
                '\'' => Assign(0xDE, out vk),
                ',' => Assign(0xBC, out vk),
                '.' => Assign(0xBE, out vk),
                '/' => Assign(0xBF, out vk),
                _ => false
            };
        }

        if (upperToken.StartsWith('F') &&
            int.TryParse(upperToken.AsSpan(1), out int fn) &&
            fn is >= 1 and <= 24)
        {
            vk = (uint)(0x70 + fn - 1);
            return true;
        }

        if (upperToken.StartsWith("NUMPAD", StringComparison.Ordinal) &&
            upperToken.Length == 7 &&
            upperToken[6] is >= '0' and <= '9')
        {
            vk = (uint)(0x60 + (upperToken[6] - '0'));
            return true;
        }

        return upperToken switch
        {
            "SPACE" or "SPACEBAR" => Assign(0x20, out vk),
            "ENTER" or "RETURN" => Assign(0x0D, out vk),
            "TAB" => Assign(0x09, out vk),
            "ESC" or "ESCAPE" => Assign(0x1B, out vk),
            "BACKSPACE" or "BS" => Assign(0x08, out vk),
            "INS" or "INSERT" => Assign(0x2D, out vk),
            "DEL" or "DELETE" => Assign(0x2E, out vk),
            "HOME" => Assign(0x24, out vk),
            "END" => Assign(0x23, out vk),
            "PGUP" or "PAGEUP" => Assign(0x21, out vk),
            "PGDN" or "PAGEDOWN" => Assign(0x22, out vk),
            "UP" or "ARROWUP" => Assign(0x26, out vk),
            "DOWN" or "ARROWDOWN" => Assign(0x28, out vk),
            "LEFT" or "ARROWLEFT" => Assign(0x25, out vk),
            "RIGHT" or "ARROWRIGHT" => Assign(0x27, out vk),
            "CAPSLOCK" => Assign(0x14, out vk),
            "NUMLOCK" => Assign(0x90, out vk),
            "SCROLLLOCK" => Assign(0x91, out vk),
            "PAUSE" or "BREAK" => Assign(0x13, out vk),
            "PRINTSCREEN" or "PRTSC" => Assign(0x2C, out vk),
            "MULTIPLY" or "NUMPADMULTIPLY" => Assign(0x6A, out vk),
            "ADD" or "NUMPADADD" => Assign(0x6B, out vk),
            "SUBTRACT" or "NUMPADSUBTRACT" => Assign(0x6D, out vk),
            "DECIMAL" or "NUMPADDECIMAL" => Assign(0x6E, out vk),
            "DIVIDE" or "NUMPADDIVIDE" => Assign(0x6F, out vk),
            "BACKQUOTE" or "GRAVE" or "TILDE" => Assign(0xC0, out vk),
            "MINUS" or "HYPHEN" => Assign(0xBD, out vk),
            "EQUAL" or "EQUALS" or "PLUS" => Assign(0xBB, out vk),
            "BRACKETLEFT" => Assign(0xDB, out vk),
            "BRACKETRIGHT" => Assign(0xDD, out vk),
            "BACKSLASH" => Assign(0xDC, out vk),
            "SEMICOLON" => Assign(0xBA, out vk),
            "QUOTE" or "APOSTROPHE" => Assign(0xDE, out vk),
            "COMMA" => Assign(0xBC, out vk),
            "PERIOD" or "DOT" => Assign(0xBE, out vk),
            "SLASH" => Assign(0xBF, out vk),
            _ => false
        };
    }

    private static bool Assign(uint value, out uint target)
    {
        target = value;
        return true;
    }

    private static bool IsModifierKey(uint vk) => ModifierBit(vk) != 0;

    private static uint ModifierBit(uint vk) => vk switch
    {
        0x11 or 0xA2 or 0xA3 => ModCtrl,
        0x12 or 0xA4 or 0xA5 => ModAlt,
        0x10 or 0xA0 or 0xA1 => ModShift,
        0x5B or 0x5C => ModWin,
        _ => 0
    };

    private readonly record struct CompiledBinding(string Id, uint Modifiers, uint Vk);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr HWnd;
        public uint Message;
        public UIntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public Point Pt;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial IntPtr SetWindowsHookExW(
        int idHook,
        delegate* unmanaged[Stdcall]<int, IntPtr, IntPtr, IntPtr> lpfn,
        IntPtr hMod,
        uint dwThreadId);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(IntPtr hhk);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessageW(
        out Msg lpMsg,
        IntPtr hWnd,
        uint wMsgFilterMin,
        uint wMsgFilterMax,
        uint wRemoveMsg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in Msg lpMsg);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DispatchMessageW(in Msg lpMsg);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vKey);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string? lpModuleName);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
