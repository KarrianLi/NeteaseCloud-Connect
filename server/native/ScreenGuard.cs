// ScreenGuard: a windowless per-session display helper for NeteaseCloud-Connect.
// It owns the display-off guard, so closing/refreshing the phone page never cancels it.
// Protocol: one JSON object per line over stdin/stdout. The process never shows a window.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ScreenGuard
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string hotkey = "Ctrl+Alt+Shift+F10";
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (String.Equals(args[i], "--hotkey", StringComparison.OrdinalIgnoreCase))
                {
                    hotkey = args[i + 1];
                    break;
                }
            }
            try
            {
                Guard guard = new Guard(hotkey);
                guard.Run();
                return 0;
            }
            catch (Exception e)
            {
                try { Console.Error.WriteLine("screen-guard: " + e.Message); } catch (Exception) { }
                return 1;
            }
        }
    }

    internal sealed class Guard
    {
        private const uint WM_APP = 0x8000;
        private const uint WM_APP_COMMAND = WM_APP + 1;
        private const uint WM_APP_INPUT = WM_APP + 2;
        private const uint WM_APP_EOF = WM_APP + 3;
        private const uint WM_APP_WORK = WM_APP + 4;
        private const uint WM_HOTKEY = 0x0312;
        private const uint WM_POWERBROADCAST = 0x0218;
        private const uint WM_SYSCOMMAND = 0x0112;
        private const uint SC_MONITORPOWER = 0xF170;
        private const uint PBT_POWERSETTINGCHANGE = 0x8013;
        private const int WH_KEYBOARD_LL = 13;
        private const int WH_MOUSE_LL = 14;
        private const int HOTKEY_ID = 0x5347;
        private const uint MOD_ALT = 0x0001;
        private const uint MOD_CONTROL = 0x0002;
        private const uint MOD_SHIFT = 0x0004;
        private const uint MOD_WIN = 0x0008;
        private const uint MOD_NOREPEAT = 0x4000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_POPUP = 0x80000000;
        private const uint MONITOR_OFF = 2;
        private const uint MONITOR_ON = 0xFFFFFFFF;
        private const uint HWND_BROADCAST = 0xFFFF;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint ES_CONTINUOUS = 0x80000000;
        private const uint ES_SYSTEM_REQUIRED = 0x00000001;
        private const uint INPUT_INJECTED = 0x10;
        private const uint INPUT_LOWER_IL_INJECTED = 0x02;
        private const uint MOUSE_INJECTED = 0x01;
        private const uint MOUSE_LOWER_IL_INJECTED = 0x02;
        private const uint TIMER_OFF = 1;
        private const uint TIMER_REOFF = 2;
        private const uint TIMER_WORK = 3;
        private const uint TIMER_HOTKEY = 4;
        private static readonly Guid DISPLAY_GUID = new Guid("6fe69556-704a-47a0-8f24-c28d936fda47");

        private const int STATE_AWAKE = 0;
        private const int STATE_PENDING = 1;
        private const int STATE_GUARDED = 2;

        private const int MAX_OFF_ATTEMPTS = 4;
        private const int MAX_REOFF_ATTEMPTS = 5;
        private const long INPUT_GRACE_MS = 650;
        private const int REOFF_WINDOW_MS = 10000;

        private IntPtr _hwnd = IntPtr.Zero;
        private IntPtr _instance;
        private IntPtr _powerNotification = IntPtr.Zero;
        private IntPtr _keyboardHook = IntPtr.Zero;
        private IntPtr _mouseHook = IntPtr.Zero;
        private readonly WndProcDelegate _wndProc;
        private readonly HookProc _keyboardProc;
        private readonly HookProc _mouseProc;
        private readonly StreamReader _stdin;
        private readonly StreamWriter _stdout;
        private readonly object _outLock = new object();
        private readonly ConcurrentQueue<string> _commands = new ConcurrentQueue<string>();
        private readonly List<long> _reoffTimes = new List<long>();
        private readonly string _hotkeyText;
        private readonly uint _hotkeyMods;
        private readonly uint _hotkeyVk;
        private readonly bool _hotkeyValid;
        private bool _hotkeyRegistered;
        private bool _exiting;

        private int _state = STATE_AWAKE;
        private string _reason = "init";
        private string _errorCode = "";
        private bool _displayKnown;
        private bool _displayLit = true;
        private bool _hooksInstalled;
        private bool _keepAwake;
        private bool _swallowHotkeyKeys;
        private long _offRequestId;
        private int _offAttempts;
        private int _reoffAttempts;
        private long _suppressHotkeyUntil;
        private long _lastInputTick;
        private int _inputPosted;
        private long _guardStartTick;

        public Guard(string hotkey)
        {
            _stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            _stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            _stdout.AutoFlush = true;
            _wndProc = new WndProcDelegate(WindowProc);
            _keyboardProc = new HookProc(KeyboardProc);
            _mouseProc = new HookProc(MouseProc);
            ParseHotkey(hotkey, out _hotkeyMods, out _hotkeyVk, out _hotkeyValid, out _hotkeyText);
            if (_hotkeyText.Length == 0) _hotkeyText = hotkey ?? "";

            _instance = GetModuleHandle(null);
            string className = "NeteaseCloudConnect.ScreenGuard." + System.Diagnostics.Process.GetCurrentProcess().Id;
            WNDCLASSEX wc = new WNDCLASSEX();
            wc.cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX));
            wc.lpfnWndProc = _wndProc;
            wc.hInstance = _instance;
            wc.lpszClassName = className;
            if (RegisterClassEx(ref wc) == 0) throw new Exception("RegisterClassEx failed: " + Marshal.GetLastWin32Error());
            _hwnd = CreateWindowEx(WS_EX_TOOLWINDOW, className, "ScreenGuard", WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, _instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new Exception("CreateWindowEx failed: " + Marshal.GetLastWin32Error());

            Guid guid = DISPLAY_GUID;
            _powerNotification = RegisterPowerSettingNotification(_hwnd, ref guid, 0);
            if (_powerNotification == IntPtr.Zero)
            {
                _errorCode = "DISPLAY_NOTIFY_UNAVAILABLE";
                _reason = "init_unavailable";
                // Hotkey is still useful for wake, but off requests will fail explicitly.
            }
            if (_hotkeyValid)
            {
                _hotkeyRegistered = RegisterHotKey(_hwnd, HOTKEY_ID, _hotkeyMods | MOD_NOREPEAT, _hotkeyVk);
            }

            Thread reader = new Thread(ReadLoop);
            reader.IsBackground = true;
            reader.Name = "ScreenGuard stdin";
            reader.Start();
            SetTimer(_hwnd, new UIntPtr(TIMER_WORK), 60000, IntPtr.Zero);
            EmitEvent(_reason);
        }

        private string StateName()
        {
            if (_state == STATE_PENDING) return "pending";
            if (_state == STATE_GUARDED) return "guarded";
            return "awake";
        }

        private string GuardName()
        {
            return (_state == STATE_PENDING || _state == STATE_GUARDED) ? "on" : "off";
        }

        private string DisplayName()
        {
            if (!_displayKnown) return "unknown";
            return _displayLit ? "on" : "off";
        }

        private static string JsonString(string value)
        {
            if (value == null) return "\"\"";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            sb.Append('"');
            return sb.ToString();
        }

        private string StatusFields()
        {
            return "\"state\":" + JsonString(StateName()) +
                ",\"guard\":" + JsonString(GuardName()) +
                ",\"display\":" + JsonString(DisplayName()) +
                ",\"available\":" + (_powerNotification != IntPtr.Zero ? "true" : "false") +
                ",\"reason\":" + JsonString(_reason) +
                ",\"errorCode\":" + JsonString(_errorCode) +
                ",\"hotkey\":" + JsonString(_hotkeyText) +
                ",\"hotkeyRegistered\":" + (_hotkeyRegistered ? "true" : "false");
        }

        private void EmitEvent(string reason)
        {
            _reason = reason;
            WriteLine("{\"type\":\"event\"," + StatusFields() + "}");
        }

        private void Respond(long id, bool ok, string code, string message)
        {
            if (id <= 0) return;
            WriteLine("{\"type\":\"response\",\"id\":" + id.ToString() + ",\"ok\":" + (ok ? "true" : "false") +
                ",\"code\":" + JsonString(code) + ",\"error\":" + JsonString(message) + "," + StatusFields() + "}");
        }

        private void WriteLine(string line)
        {
            lock (_outLock)
            {
                try
                {
                    _stdout.WriteLine(line);
                    _stdout.Flush();
                }
                catch (Exception)
                {
                    // Parent is gone; the stdin reader will observe EOF and exit the process.
                }
            }
        }

        public void Run()
        {
            MSG msg;
            while (true)
            {
                int r = GetMessage(out msg, IntPtr.Zero, 0, 0);
                if (r <= 0) break;
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            Cleanup();
        }

        private void ReadLoop()
        {
            try
            {
                string line;
                while ((line = _stdin.ReadLine()) != null)
                {
                    _commands.Enqueue(line);
                    if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_COMMAND, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch (Exception) { }
            try { if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_EOF, IntPtr.Zero, IntPtr.Zero); } catch (Exception) { }
        }

        private void DrainCommands()
        {
            string line;
            while (_commands.TryDequeue(out line))
            {
                if (_exiting) return;
                try { HandleCommand(line); }
                catch (Exception e) { WriteLine("{\"type\":\"log\",\"message\":" + JsonString("command error: " + e.Message) + "}"); }
            }
        }

        private static long ParseId(string line)
        {
            int i = line.IndexOf("\"id\"", StringComparison.Ordinal);
            if (i < 0) return 0;
            int colon = line.IndexOf(':', i + 4);
            if (colon < 0) return 0;
            int p = colon + 1;
            while (p < line.Length && (line[p] == ' ' || line[p] == '\t')) p++;
            long value = 0;
            bool any = false;
            while (p < line.Length && line[p] >= '0' && line[p] <= '9')
            {
                any = true;
                if (value < 1000000000000000L) value = value * 10 + (line[p] - '0');
                p++;
            }
            return any ? value : 0;
        }

        private static string ParseString(string line, string name)
        {
            string key = "\"" + name + "\"";
            int i = line.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return "";
            int colon = line.IndexOf(':', i + key.Length);
            if (colon < 0) return "";
            int p = colon + 1;
            while (p < line.Length && (line[p] == ' ' || line[p] == '\t')) p++;
            if (p >= line.Length || line[p] != '"') return "";
            p++;
            StringBuilder sb = new StringBuilder();
            while (p < line.Length)
            {
                char c = line[p++];
                if (c == '"') break;
                if (c == '\\' && p < line.Length)
                {
                    char e = line[p++];
                    if (e == 'n') sb.Append('\n');
                    else if (e == 'r') sb.Append('\r');
                    else if (e == 't') sb.Append('\t');
                    else sb.Append(e);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private void HandleCommand(string line)
        {
            long id = ParseId(line);
            string cmd = ParseString(line, "cmd");
            if (cmd == "off") BeginOff(id, "remote");
            else if (cmd == "on")
            {
                Wake("remote");
                Respond(id, true, "", "");
            }
            else if (cmd == "status") Respond(id, true, "", "");
            else if (cmd == "shutdown")
            {
                _exiting = true;
                Cleanup();
            }
            else if (cmd == "ping")
            {
                WriteLine("{\"type\":\"pong\",\"id\":" + id.ToString() + "}");
            }
            else Respond(id, false, "BAD_REQUEST", "Unknown command");
        }

        private void BeginOff(long id, string origin)
        {
            if (_state == STATE_GUARDED)
            {
                Respond(id, true, "", "");
                return;
            }
            if (_state == STATE_PENDING)
            {
                Respond(id, false, "BUSY", "An off request is already in progress");
                return;
            }
            if (_powerNotification == IntPtr.Zero)
            {
                _errorCode = "DISPLAY_NOTIFY_UNAVAILABLE";
                _reason = "off_rejected";
                EmitEvent(_reason);
                Respond(id, false, _errorCode, "Display power notifications are not available in this Windows session");
                return;
            }
            // Capture physical input before Windows has a chance to wake the display.
            if (!InstallHooks())
            {
                _errorCode = "INPUT_HOOK_FAILED";
                _reason = "off_rejected";
                EmitEvent(_reason);
                Respond(id, false, _errorCode, "Could not install the physical input observer");
                return;
            }
            if (origin == "hotkey")
            {
                // The F10 key-down triggered WM_HOTKEY. Its key-up (and the modifier
                // releases) are still coming and must not be mistaken for the user
                // trying to wake the screen. Ignore only the keys of this combo until
                // they are all released; any other key or mouse input wakes at once.
                _swallowHotkeyKeys = true;
                SetTimer(_hwnd, new UIntPtr(TIMER_HOTKEY), 40, IntPtr.Zero);
            }
            _errorCode = "";
            _offRequestId = id;
            _offAttempts = 1;
            _reason = origin == "hotkey" ? "hotkey_off" : "off_requested";
            if (_displayKnown && !_displayLit)
            {
                EnterGuarded("already_off");
                return;
            }
            _state = STATE_PENDING;
            KeepSystemAwake();
            EmitEvent(_reason);
            SendMonitorPower(MONITOR_OFF);
            if (_state == STATE_PENDING) SetTimer(_hwnd, new UIntPtr(TIMER_OFF), 650, IntPtr.Zero);
        }

        private void EnterGuarded(string reason)
        {
            _state = STATE_GUARDED;
            _displayKnown = true;
            _displayLit = false;
            _reason = reason;
            _errorCode = "";
            _guardStartTick = Now();
            _reoffTimes.Clear();
            _reoffAttempts = 0;
            KillTimer(_hwnd, new UIntPtr(TIMER_OFF));
            KillTimer(_hwnd, new UIntPtr(TIMER_REOFF));
            KeepSystemAwake();
            if (!_hooksInstalled) InstallHooks();
            EmitEvent(reason);
            long id = _offRequestId;
            _offRequestId = 0;
            Respond(id, true, "", "");
        }

        private void Wake(string reason)
        {
            int previous = _state;
            long pendingId = 0;
            if (previous == STATE_PENDING)
            {
                pendingId = _offRequestId;
                _offRequestId = 0;
            }
            _state = STATE_AWAKE;
            _reason = reason;
            _errorCode = "";
            ReleaseGuard();
            if (pendingId > 0) Respond(pendingId, false, "INPUT_CANCELLED", "Wake cancelled the pending display-off request");
            SendMonitorPower(MONITOR_ON);
            EmitEvent(reason);
        }

        private void FailPending(string code)
        {
            long id = _offRequestId;
            _offRequestId = 0;
            _state = STATE_AWAKE;
            _reason = "off_failed";
            _errorCode = code;
            ReleaseGuard();
            SendMonitorPower(MONITOR_ON);
            EmitEvent(_reason);
            Respond(id, false, code, "Windows did not report the display as off");
        }

        private void FailOpen(string code)
        {
            long id = _offRequestId;
            _offRequestId = 0;
            _state = STATE_AWAKE;
            _reason = "guard_failed";
            _errorCode = code;
            ReleaseGuard();
            // Fail open deliberately: never leave the machine in an unusable state.
            SendMonitorPower(MONITOR_ON);
            EmitEvent(_reason);
            Respond(id, false, code, "The display kept turning back on without local input; guard released");
        }

        private void ReleaseGuard()
        {
            ClearHotkeySwallow();
            KillTimer(_hwnd, new UIntPtr(TIMER_OFF));
            KillTimer(_hwnd, new UIntPtr(TIMER_REOFF));
            UninstallHooks();
            _reoffAttempts = 0;
            _reoffTimes.Clear();
            if (_keepAwake)
            {
                _keepAwake = false;
                SetThreadExecutionState(ES_CONTINUOUS);
            }
        }

        private void KeepSystemAwake()
        {
            _keepAwake = true;
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED);
        }

        private bool InstallHooks()
        {
            if (_hooksInstalled) return true;
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, _instance, 0);
            _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, _instance, 0);
            if (_keyboardHook == IntPtr.Zero || _mouseHook == IntPtr.Zero)
            {
                UninstallHooks();
                return false;
            }
            _hooksInstalled = true;
            return true;
        }

        private void UninstallHooks()
        {
            if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
            if (_mouseHook != IntPtr.Zero) { UnhookWindowsHookEx(_mouseHook); _mouseHook = IntPtr.Zero; }
            _hooksInstalled = false;
        }

        private void SendMonitorPower(uint power)
        {
            UIntPtr result;
            SendMessageTimeout(new IntPtr((int)HWND_BROADCAST), WM_SYSCOMMAND, new UIntPtr(SC_MONITORPOWER),
                new IntPtr(unchecked((int)power)), SMTO_ABORTIFHUNG, 500, out result);
        }

        private void OnOffTimer()
        {
            KillTimer(_hwnd, new UIntPtr(TIMER_OFF));
            if (_state != STATE_PENDING) return;
            if (_offAttempts >= MAX_OFF_ATTEMPTS)
            {
                FailPending("DISPLAY_NO_RESPONSE");
                return;
            }
            _offAttempts++;
            SendMonitorPower(MONITOR_OFF);
            if (_state == STATE_PENDING) SetTimer(_hwnd, new UIntPtr(TIMER_OFF), 650, IntPtr.Zero);
        }

        private void OnReoffTimer()
        {
            KillTimer(_hwnd, new UIntPtr(TIMER_REOFF));
            if (_state != STATE_GUARDED) return;
            long now = Now();
            if (now - Interlocked.Read(ref _lastInputTick) <= INPUT_GRACE_MS)
            {
                Wake("input");
                return;
            }
            if (_displayKnown && !_displayLit) return;

            _reoffAttempts++;
            _reoffTimes.RemoveAll(delegate(long t) { return now - t > REOFF_WINDOW_MS; });
            if (_reoffTimes.Count == 0) _reoffAttempts = 1;
            _reoffTimes.Add(now);
            if (_reoffAttempts > MAX_REOFF_ATTEMPTS)
            {
                FailOpen("DISPLAY_KEEPS_WAKING");
                return;
            }
            SendMonitorPower(MONITOR_OFF);
            if (_state == STATE_GUARDED && _displayLit) SetTimer(_hwnd, new UIntPtr(TIMER_REOFF), 350, IntPtr.Zero);
        }

        private void OnPowerSetting(IntPtr lParam)
        {
            if (lParam == IntPtr.Zero) return;
            POWERBROADCAST_SETTING setting = (POWERBROADCAST_SETTING)Marshal.PtrToStructure(lParam, typeof(POWERBROADCAST_SETTING));
            if (setting.PowerSetting != DISPLAY_GUID || setting.DataLength < 4) return;
            HandleDisplayState(setting.Data);
        }

        private void HandleDisplayState(uint value)
        {
            if (value > 2) return;
            bool lit = value != 0;
            long now = Now();
            if (_state == STATE_PENDING)
            {
                // Only a real "off" notification confirms the transition. "On"/"dimmed" are ignored
                // so the asynchronous power-on caused by the OFF request itself cannot fool us.
                if (value == 0) EnterGuarded("display_off");
                return;
            }
            if (_state == STATE_GUARDED)
            {
                if (value == 0)
                {
                    bool hadBeenLit = _displayLit;
                    _displayKnown = true;
                    _displayLit = false;
                    KillTimer(_hwnd, new UIntPtr(TIMER_REOFF));
                    if (hadBeenLit) EmitEvent("display_off");
                    return;
                }
                // Something other than our own physical-input observer turned the display on.
                bool changed = !_displayLit;
                _displayKnown = true;
                _displayLit = true;
                if (now - Interlocked.Read(ref _lastInputTick) <= INPUT_GRACE_MS)
                {
                    Wake("input");
                    return;
                }
                if (changed) EmitEvent("display_on_unexpected");
                KillTimer(_hwnd, new UIntPtr(TIMER_REOFF));
                SetTimer(_hwnd, new UIntPtr(TIMER_REOFF), 120, IntPtr.Zero);
                return;
            }
            bool wasKnown = _displayKnown;
            bool wasLit = _displayLit;
            _displayKnown = true;
            _displayLit = lit;
            if (!wasKnown || wasLit != lit)
            {
                EmitEvent(value == 0 ? "display_off" : (value == 2 ? "display_dimmed" : "display_on"));
            }
        }

        private void OnHotkey()
        {
            long now = Now();
            if (_state == STATE_AWAKE)
            {
                if (now < _suppressHotkeyUntil) return;
                BeginOff(0, "hotkey");
            }
            else
            {
                _suppressHotkeyUntil = now + INPUT_GRACE_MS;
                Interlocked.Exchange(ref _lastInputTick, now);
                Wake("input");
            }
        }

        private void OnPhysicalInputSignal()
        {
            Interlocked.Exchange(ref _inputPosted, 0);
            if (_state != STATE_GUARDED && _state != STATE_PENDING) return;
            long now = Now();
            if (now - Interlocked.Read(ref _lastInputTick) <= INPUT_GRACE_MS)
            {
                _suppressHotkeyUntil = now + INPUT_GRACE_MS;
                Wake("input");
            }
        }

        private void NotePhysicalInput()
        {
            if (_state != STATE_GUARDED && _state != STATE_PENDING) return;
            ClearHotkeySwallow();
            long now = Now();
            Interlocked.Exchange(ref _lastInputTick, now);
            _suppressHotkeyUntil = now + INPUT_GRACE_MS;
            if (Interlocked.Exchange(ref _inputPosted, 1) == 0)
            {
                PostMessage(_hwnd, WM_APP_INPUT, IntPtr.Zero, IntPtr.Zero);
            }
        }

        private IntPtr KeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && _hwnd != IntPtr.Zero)
                {
                    KBDLLHOOKSTRUCT info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    if ((info.flags & (INPUT_INJECTED | INPUT_LOWER_IL_INJECTED)) == 0)
                    {
                        // The key-down that opened the hotkey happened before this hook
                        // was installed. Only the releases that follow belong to that
                        // same press; a fresh key-down (even of the hotkey itself) is
                        // real user input and must wake the display.
                        ulong keyMessage = unchecked((ulong)wParam.ToInt64());
                        bool isRelease = keyMessage == 0x0101 || keyMessage == 0x0105; // WM_KEYUP / WM_SYSKEYUP
                        bool isTrailingRelease = _swallowHotkeyKeys && isRelease && IsHotkeyKey(info.vkCode);
                        if (!isTrailingRelease) NotePhysicalInput();
                    }
                }
            }
            catch (Exception) { }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr MouseProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (nCode >= 0 && _hwnd != IntPtr.Zero)
                {
                    MSLLHOOKSTRUCT info = (MSLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(MSLLHOOKSTRUCT));
                    if ((info.flags & (MOUSE_INJECTED | MOUSE_LOWER_IL_INJECTED)) == 0) NotePhysicalInput();
                }
            }
            catch (Exception) { }
            return CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        }

        private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (msg == WM_APP_COMMAND) { DrainCommands(); return IntPtr.Zero; }
                if (msg == WM_APP_EOF)
                {
                    _exiting = true;
                    Cleanup();
                    return IntPtr.Zero;
                }
                if (msg == WM_APP_INPUT) { OnPhysicalInputSignal(); return IntPtr.Zero; }
                if (msg == WM_HOTKEY)
                {
                    if (wParam.ToInt64() == HOTKEY_ID) OnHotkey();
                    return IntPtr.Zero;
                }
                if (msg == WM_POWERBROADCAST)
                {
                    if (wParam.ToInt64() == (long)PBT_POWERSETTINGCHANGE) OnPowerSetting(lParam);
                    return IntPtr.Zero;
                }
                if (msg == 0x0113) // WM_TIMER
                {
                    long id = wParam.ToInt64();
                    if (id == TIMER_OFF) OnOffTimer();
                    else if (id == TIMER_REOFF) OnReoffTimer();
                    else if (id == TIMER_WORK)
                    {
                        if (_state == STATE_GUARDED) _reoffTimes.RemoveAll(delegate(long t) { return Now() - t > REOFF_WINDOW_MS; });
                    }
                    else if (id == TIMER_HOTKEY)
                    {
                        if (!_swallowHotkeyKeys || _state == STATE_AWAKE || !HotkeyKeysDown()) ClearHotkeySwallow();
                    }
                    return IntPtr.Zero;
                }
                if (msg == 0x0002) // WM_DESTROY
                {
                    PostQuitMessage(0);
                    return IntPtr.Zero;
                }
            }
            catch (Exception e)
            {
                WriteLine("{\"type\":\"log\",\"message\":" + JsonString("window proc error: " + e.Message) + "}");
            }
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void Cleanup()
        {
            if (_hwnd == IntPtr.Zero) return;
            _exiting = true;
            // Fail open: if the helper is told to stop (or its parent disappears), never
            // leave the displays dark with nobody guarding them.
            if (_state == STATE_GUARDED || _state == STATE_PENDING) SendMonitorPower(MONITOR_ON);
            ReleaseGuard();
            if (_hotkeyRegistered)
            {
                UnregisterHotKey(_hwnd, HOTKEY_ID);
                _hotkeyRegistered = false;
            }
            if (_powerNotification != IntPtr.Zero)
            {
                UnregisterPowerSettingNotification(_powerNotification);
                _powerNotification = IntPtr.Zero;
            }
            KillTimer(_hwnd, new UIntPtr(TIMER_WORK));
            IntPtr hwnd = _hwnd;
            _hwnd = IntPtr.Zero;
            DestroyWindow(hwnd);
            PostQuitMessage(0);
        }

        private void ClearHotkeySwallow()
        {
            if (!_swallowHotkeyKeys) return;
            _swallowHotkeyKeys = false;
            KillTimer(_hwnd, new UIntPtr(TIMER_HOTKEY));
        }

        private bool IsHotkeyKey(uint vk)
        {
            if (vk == _hotkeyVk) return true;
            if ((_hotkeyMods & MOD_CONTROL) != 0 && (vk == 0x11 || vk == 0xA2 || vk == 0xA3)) return true;
            if ((_hotkeyMods & MOD_ALT) != 0 && (vk == 0x12 || vk == 0xA4 || vk == 0xA5)) return true;
            if ((_hotkeyMods & MOD_SHIFT) != 0 && (vk == 0x10 || vk == 0xA0 || vk == 0xA1)) return true;
            if ((_hotkeyMods & MOD_WIN) != 0 && (vk == 0x5B || vk == 0x5C)) return true;
            return false;
        }

        private static bool KeyDown(int vk)
        {
            return (GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private bool HotkeyKeysDown()
        {
            if (KeyDown((int)_hotkeyVk)) return true;
            if ((_hotkeyMods & MOD_CONTROL) != 0 && (KeyDown(0x11) || KeyDown(0xA2) || KeyDown(0xA3))) return true;
            if ((_hotkeyMods & MOD_ALT) != 0 && (KeyDown(0x12) || KeyDown(0xA4) || KeyDown(0xA5))) return true;
            if ((_hotkeyMods & MOD_SHIFT) != 0 && (KeyDown(0x10) || KeyDown(0xA0) || KeyDown(0xA1))) return true;
            if ((_hotkeyMods & MOD_WIN) != 0 && (KeyDown(0x5B) || KeyDown(0x5C))) return true;
            return false;
        }

        private static long Now()
        {
            return unchecked((long)GetTickCount64());
        }

        private static void ParseHotkey(string spec, out uint mods, out uint vk, out bool valid, out string normalized)
        {
            mods = 0;
            vk = 0;
            valid = false;
            normalized = "";
            if (String.IsNullOrWhiteSpace(spec)) return;
            string[] parts = spec.Split(new char[] { '+' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return;
            List<string> names = new List<string>();
            for (int i = 0; i < parts.Length; i++)
            {
                string token = parts[i].Trim();
                string upper = token.ToUpperInvariant();
                if (upper == "CTRL" || upper == "CONTROL") { mods |= MOD_CONTROL; names.Add("Ctrl"); }
                else if (upper == "ALT") { mods |= MOD_ALT; names.Add("Alt"); }
                else if (upper == "SHIFT") { mods |= MOD_SHIFT; names.Add("Shift"); }
                else if (upper == "WIN" || upper == "META") { mods |= MOD_WIN; names.Add("Win"); }
                else
                {
                    if (vk != 0) return;
                    if (upper.Length >= 2 && upper[0] == 'F')
                    {
                        int n;
                        if (Int32.TryParse(upper.Substring(1), out n) && n >= 1 && n <= 24)
                        {
                            vk = (uint)(0x70 + n - 1);
                            names.Add("F" + n.ToString());
                            continue;
                        }
                    }
                    if (upper.Length == 1 && upper[0] >= 'A' && upper[0] <= 'Z') { vk = (uint)upper[0]; names.Add(upper); continue; }
                    if (upper.Length == 1 && upper[0] >= '0' && upper[0] <= '9') { vk = (uint)upper[0]; names.Add(upper); continue; }
                    if (upper == "SPACE") { vk = 0x20; names.Add("Space"); continue; }
                    if (upper == "TAB") { vk = 0x09; names.Add("Tab"); continue; }
                    if (upper == "ESC" || upper == "ESCAPE") { vk = 0x1B; names.Add("Esc"); continue; }
                    if (upper == "PAUSE") { vk = 0x13; names.Add("Pause"); continue; }
                    if (upper == "PRINTSCREEN" || upper == "PRTSC") { vk = 0x2C; names.Add("PrintScreen"); continue; }
                    if (upper == "INSERT" || upper == "INS") { vk = 0x2D; names.Add("Insert"); continue; }
                    if (upper == "DELETE" || upper == "DEL") { vk = 0x2E; names.Add("Delete"); continue; }
                    if (upper == "HOME") { vk = 0x24; names.Add("Home"); continue; }
                    if (upper == "END") { vk = 0x23; names.Add("End"); continue; }
                    if (upper == "PAGEUP" || upper == "PGUP") { vk = 0x21; names.Add("PageUp"); continue; }
                    if (upper == "PAGEDOWN" || upper == "PGDN") { vk = 0x22; names.Add("PageDown"); continue; }
                    return;
                }
            }
            if (vk == 0) return;
            valid = true;
            normalized = String.Join("+", names.ToArray());
        }

        // ---------------- Win32 ----------------
        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public UIntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int ptX;
            public int ptY;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSLLHOOKSTRUCT
        {
            public POINT pt;
            public uint mouseData;
            public uint flags;
            public uint time;
            public UIntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POWERBROADCAST_SETTING
        {
            public Guid PowerSetting;
            public uint DataLength;
            public uint Data;
        }

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
            int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG msg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DispatchMessage(ref MSG msg);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int code);

        [DllImport("user32.dll")]
        private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr id, uint elapse, IntPtr timerProc);

        [DllImport("user32.dll")]
        private static extern bool KillTimer(IntPtr hWnd, UIntPtr id);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, uint flags);

        [DllImport("user32.dll")]
        private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int hookId, HookProc callback, IntPtr instance, uint threadId);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out UIntPtr result);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string moduleName);

        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
    }
}
