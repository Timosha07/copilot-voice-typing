using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CopilotToVoice
{
    internal static class Program
    {
        private const string AppName = "CopilotToVoice";
        private const string MutexName = "Local\\CopilotToVoice_SingleInstance_Mutex_v1";
        private const string StopEventName = "Local\\CopilotToVoice_StopEvent_v1";
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        [STAThread]
        private static int Main(string[] args)
        {
            bool installAutostart = false;
            bool removeAutostart = false;
            bool stopExisting = false;
            bool startHidden = false;
            bool exitAfterConfig = false;

            foreach (string arg in args)
            {
                string a = arg.Trim().ToLowerInvariant();
                if (a == "--install-autostart") installAutostart = true;
                else if (a == "--remove-autostart") { removeAutostart = true; exitAfterConfig = true; }
                else if (a == "--stop") stopExisting = true;
                else if (a == "--silent" || a == "--minimized") startHidden = true;
            }

            if (stopExisting)
            {
                SignalStopExisting();
                Thread.Sleep(300);
                if (!installAutostart)
                {
                    return 0;
                }
            }

            if (removeAutostart)
            {
                SetAutostart(false);
                if (exitAfterConfig) return 0;
            }

            if (installAutostart)
            {
                SetAutostart(true);
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, MutexName, out createdNew))
            {
                if (!createdNew)
                {
                    // Already running
                    return 0;
                }

                try { NativeMethods.SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                using (EventWaitHandle stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
                using (TrayApplicationContext context = new TrayApplicationContext(stopEvent, startHidden))
                {
                    Application.Run(context);
                }
            }

            return 0;
        }

        internal static void SignalStopExisting()
        {
            try
            {
                using (EventWaitHandle ev = EventWaitHandle.OpenExisting(StopEventName))
                {
                    ev.Set();
                }
            }
            catch
            {
                // No running instance
            }
        }

        internal static bool IsAutostartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AppName);
                    return val != null && !string.IsNullOrWhiteSpace(val.ToString());
                }
            }
            catch
            {
                return false;
            }
        }

        internal static bool SetAutostart(bool enable)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true))
                {
                    if (key == null) return false;
                    if (enable)
                    {
                        string exePath = Process.GetCurrentProcess().MainModule.FileName;
                        key.SetValue(AppName, "\"" + exePath + "\" --silent");
                    }
                    else
                    {
                        if (key.GetValue(AppName) != null)
                        {
                            key.DeleteValue(AppName, false);
                        }
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private static readonly IntPtr OurInjectedTag = new IntPtr(0x43565431); // 'CVT1'

        private readonly NotifyIcon _trayIcon;
        private readonly ToolStripMenuItem _statusItem;
        private readonly ToolStripMenuItem _pauseItem;
        private readonly ToolStripMenuItem _autostartItem;
        private readonly Icon _activeIcon;
        private readonly Icon _pausedIcon;
        private readonly SynchronizationContext _uiContext;
        private readonly EventWaitHandle _stopEvent;
        private readonly RegisteredWaitHandle _stopWaitHandle;

        private NativeMethods.LowLevelKeyboardProc _hookProc;
        private IntPtr _hookId = IntPtr.Zero;

        private volatile bool _isPaused = false;
        private volatile bool _f23Held = false;
        private int _triggerInFlight = 0;
        private long _lastTriggerTicks = 0;

        private DiagnosticsForm _diagForm;

        public TrayApplicationContext(EventWaitHandle stopEvent, bool startHidden)
        {
            _uiContext = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(_uiContext);
            _stopEvent = stopEvent;

            _activeIcon = CreateMicIcon(true);
            _pausedIcon = CreateMicIcon(false);

            ContextMenuStrip menu = new ContextMenuStrip();

            _statusItem = new ToolStripMenuItem("Активно: Copilot → Голосовой ввод (Win+H)");
            _statusItem.Enabled = false;
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem testItem = new ToolStripMenuItem("Включить голосовой ввод сейчас");
            testItem.Click += (s, e) => TriggerVoiceTypingAsync(waitForCopilotRelease: false);
            menu.Items.Add(testItem);

            _pauseItem = new ToolStripMenuItem("Приостановить перехват");
            _pauseItem.CheckOnClick = false;
            _pauseItem.Click += OnTogglePause;
            menu.Items.Add(_pauseItem);

            _autostartItem = new ToolStripMenuItem("Автозапуск с Windows");
            _autostartItem.Checked = Program.IsAutostartEnabled();
            _autostartItem.Click += OnToggleAutostart;
            menu.Items.Add(_autostartItem);

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem diagItem = new ToolStripMenuItem("Диагностика клавиши Copilot...");
            diagItem.Click += OnOpenDiagnostics;
            menu.Items.Add(diagItem);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Выход");
            exitItem.Click += (s, e) => ExitApplication();
            menu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = _activeIcon,
                Text = "Copilot → Голосовой ввод (Win+H)",
                ContextMenuStrip = menu,
                Visible = true
            };

            _trayIcon.DoubleClick += (s, e) => TriggerVoiceTypingAsync(waitForCopilotRelease: false);

            InstallHook();

            _stopWaitHandle = ThreadPool.RegisterWaitForSingleObject(
                _stopEvent,
                (state, timedOut) => _uiContext.Post(_ => ExitApplication(), null),
                null,
                Timeout.Infinite,
                true
            );

            if (!startHidden)
            {
                _trayIcon.ShowBalloonTip(
                    3000,
                    "Copilot → Голосовой ввод",
                    "Готово! Нажмите кнопку Copilot на клавиатуре, чтобы включить или выключить голосовой ввод.",
                    ToolTipIcon.Info
                );
            }
        }

        private void InstallHook()
        {
            _hookProc = HookCallback;
            using (Process curProcess = Process.GetCurrentProcess())
            using (ProcessModule curModule = curProcess.MainModule)
            {
                IntPtr hMod = NativeMethods.GetModuleHandle(curModule.ModuleName);
                _hookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _hookProc, hMod, 0);
            }

            if (_hookId == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                MessageBox.Show(
                    "Не удалось установить перехват клавиатуры (код ошибки: " + err + ").",
                    "Copilot → Голосовой ввод",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                NativeMethods.KBDLLHOOKSTRUCT kb = (NativeMethods.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(
                    lParam, typeof(NativeMethods.KBDLLHOOKSTRUCT)
                );

                int msg = wParam.ToInt32();
                bool isKeyDown = (msg == NativeMethods.WM_KEYDOWN || msg == NativeMethods.WM_SYSKEYDOWN);
                bool isKeyUp = (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP);
                bool isInjected = (kb.flags & NativeMethods.LLKHF_INJECTED) != 0;
                bool isOurs = kb.dwExtraInfo == OurInjectedTag;

                if (_diagForm != null && !_diagForm.IsDisposed && !isOurs && (isKeyDown || isKeyUp))
                {
                    uint vk = kb.vkCode;
                    uint sc = kb.scanCode;
                    uint fl = kb.flags;
                    string evName = isKeyDown ? "DOWN" : "UP";
                    if (isInjected) evName += "(INJ)";
                    _uiContext.Post(_ =>
                    {
                        if (_diagForm != null && !_diagForm.IsDisposed)
                        {
                            _diagForm.AppendKeyEvent(evName, vk, sc, fl);
                        }
                    }, null);
                }

                // Reset _f23Held if LWin/RWin is released so it can never get stuck
                if (isKeyUp && (kb.vkCode == NativeMethods.VK_LWIN || kb.vkCode == NativeMethods.VK_RWIN))
                {
                    _f23Held = false;
                }

                // Standard Windows 11 Copilot key sends LWin + LShift + F23 (VK_F23 = 0x86).
                // Intercept VK_F23 whenever not paused and not our own synthetic input.
                if (!_isPaused && !isOurs && kb.vkCode == NativeMethods.VK_F23)
                {
                    if (isKeyDown)
                    {
                        if (!_f23Held)
                        {
                            _f23Held = true;
                            TriggerVoiceTypingAsync(waitForCopilotRelease: true);
                        }
                        return (IntPtr)1; // Suppress F23 so Windows Copilot / Search does not open
                    }
                    else if (isKeyUp)
                    {
                        _f23Held = false;
                        return (IntPtr)1; // Suppress F23 key up
                    }
                }
            }

            return NativeMethods.CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        private void TriggerVoiceTypingAsync(bool waitForCopilotRelease)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            long elapsedMs = (nowTicks - Interlocked.Read(ref _lastTriggerTicks)) * 1000 / Stopwatch.Frequency;
            if (elapsedMs < 350)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _triggerInFlight, 1, 0) != 0)
            {
                return;
            }

            Interlocked.Exchange(ref _lastTriggerTicks, nowTicks);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (waitForCopilotRelease)
                    {
                        // Mask LWin so releasing LWin after swallowing F23 will NOT open the Start Menu.
                        SendMaskKey();

                        // Wait briefly for the Copilot key chord (Win + Shift + F23) to be released.
                        Stopwatch sw = Stopwatch.StartNew();
                        while (sw.ElapsedMilliseconds < 320)
                        {
                            if (!IsKeyDown(NativeMethods.VK_LWIN) &&
                                !IsKeyDown(NativeMethods.VK_RWIN) &&
                                !IsKeyDown(NativeMethods.VK_LSHIFT) &&
                                !IsKeyDown(NativeMethods.VK_RSHIFT) &&
                                !IsKeyDown(NativeMethods.VK_F23))
                            {
                                break;
                            }
                            Thread.Sleep(15);
                        }

                        // Small settle delay before injecting Win+H
                        Thread.Sleep(25);
                    }
                    else
                    {
                        // Triggered from tray menu: let menu close first
                        Thread.Sleep(120);
                    }

                    SendWinH();
                }
                finally
                {
                    Interlocked.Exchange(ref _triggerInFlight, 0);
                }
            });
        }

        private static bool IsKeyDown(int vk)
        {
            return (NativeMethods.GetAsyncKeyState(vk) & 0x8000) != 0;
        }

        private static void SendMaskKey()
        {
            // VK 0xE8 is unassigned; used like AutoHotkey's #MenuMaskKey to suppress Start Menu on Win key-up.
            NativeMethods.INPUT[] inputs = new NativeMethods.INPUT[2];
            inputs[0] = CreateKeyInput(0xE8, false, false);
            inputs[1] = CreateKeyInput(0xE8, true, false);
            NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
        }

        private static void SendWinH()
        {
            // Release any modifier keys that might still be held down so Windows sees pure Win+H.
            List<NativeMethods.INPUT> releaseMods = new List<NativeMethods.INPUT>();
            if (IsKeyDown(NativeMethods.VK_LSHIFT)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_LSHIFT, true, false));
            if (IsKeyDown(NativeMethods.VK_RSHIFT)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_RSHIFT, true, false));
            if (IsKeyDown(NativeMethods.VK_LCONTROL)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_LCONTROL, true, false));
            if (IsKeyDown(NativeMethods.VK_RCONTROL)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_RCONTROL, true, true));
            if (IsKeyDown(NativeMethods.VK_LMENU)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_LMENU, true, false));
            if (IsKeyDown(NativeMethods.VK_RMENU)) releaseMods.Add(CreateKeyInput(NativeMethods.VK_RMENU, true, true));

            if (releaseMods.Count > 0)
            {
                NativeMethods.INPUT[] relArr = releaseMods.ToArray();
                NativeMethods.SendInput((uint)relArr.Length, relArr, Marshal.SizeOf(typeof(NativeMethods.INPUT)));
                Thread.Sleep(15);
            }

            int inputSize = Marshal.SizeOf(typeof(NativeMethods.INPUT));

            // LWin DOWN
            NativeMethods.INPUT[] step1 = new[] { CreateKeyInput(NativeMethods.VK_LWIN, false, true) };
            NativeMethods.SendInput(1, step1, inputSize);
            Thread.Sleep(20);

            // H DOWN
            NativeMethods.INPUT[] step2 = new[] { CreateKeyInput(NativeMethods.VK_H, false, false) };
            NativeMethods.SendInput(1, step2, inputSize);
            Thread.Sleep(25);

            // H UP
            NativeMethods.INPUT[] step3 = new[] { CreateKeyInput(NativeMethods.VK_H, true, false) };
            NativeMethods.SendInput(1, step3, inputSize);
            Thread.Sleep(20);

            // LWin UP
            NativeMethods.INPUT[] step4 = new[] { CreateKeyInput(NativeMethods.VK_LWIN, true, true) };
            NativeMethods.SendInput(1, step4, inputSize);
        }

        private static NativeMethods.INPUT CreateKeyInput(ushort vk, bool keyUp, bool extended)
        {
            uint flags = 0;
            if (keyUp) flags |= NativeMethods.KEYEVENTF_KEYUP;
            if (extended) flags |= NativeMethods.KEYEVENTF_EXTENDEDKEY;

            ushort scan = (ushort)NativeMethods.MapVirtualKey(vk, 0);

            NativeMethods.INPUT input = new NativeMethods.INPUT();
            input.type = NativeMethods.INPUT_KEYBOARD;
            input.U.ki.wVk = vk;
            input.U.ki.wScan = scan;
            input.U.ki.dwFlags = flags;
            input.U.ki.time = 0;
            input.U.ki.dwExtraInfo = OurInjectedTag;
            return input;
        }

        private void OnTogglePause(object sender, EventArgs e)
        {
            _isPaused = !_isPaused;
            _pauseItem.Checked = _isPaused;
            _trayIcon.Icon = _isPaused ? _pausedIcon : _activeIcon;
            _statusItem.Text = _isPaused
                ? "На паузе (кнопка Copilot работает обычно)"
                : "Активно: Copilot → Голосовой ввод (Win+H)";
            _trayIcon.Text = _isPaused
                ? "Copilot → Голосовой ввод (Пауза)"
                : "Copilot → Голосовой ввод (Win+H)";
        }

        private void OnToggleAutostart(object sender, EventArgs e)
        {
            bool target = !_autostartItem.Checked;
            if (Program.SetAutostart(target))
            {
                _autostartItem.Checked = target;
            }
            else
            {
                MessageBox.Show(
                    "Не удалось изменить параметр автозапуска в реестре.",
                    "Copilot → Голосовой ввод",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning
                );
            }
        }

        private void OnOpenDiagnostics(object sender, EventArgs e)
        {
            if (_diagForm == null || _diagForm.IsDisposed)
            {
                _diagForm = new DiagnosticsForm();
                _diagForm.Show();
            }
            else
            {
                _diagForm.BringToFront();
                _diagForm.Activate();
            }
        }

        private void ExitApplication()
        {
            if (_stopWaitHandle != null)
            {
                _stopWaitHandle.Unregister(null);
            }

            if (_hookId != IntPtr.Zero)
            {
                NativeMethods.UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }

            if (_diagForm != null && !_diagForm.IsDisposed)
            {
                _diagForm.Close();
                _diagForm.Dispose();
            }

            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _activeIcon.Dispose();
            _pausedIcon.Dispose();

            ExitThread();
        }

        private static Icon CreateMicIcon(bool active)
        {
            using (Bitmap bmp = new Bitmap(32, 32))
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                Color bg = active ? Color.FromArgb(0, 120, 212) : Color.FromArgb(110, 110, 110);
                using (Brush bgBrush = new SolidBrush(bg))
                {
                    g.FillEllipse(bgBrush, 1, 1, 30, 30);
                }

                using (Brush fgBrush = new SolidBrush(Color.White))
                using (Pen fgPen = new Pen(Color.White, 2.2f))
                {
                    fgPen.StartCap = LineCap.Round;
                    fgPen.EndCap = LineCap.Round;

                    // Mic capsule
                    g.FillRectangle(fgBrush, 12.5f, 6.5f, 7f, 11f);
                    g.FillEllipse(fgBrush, 12.5f, 4.5f, 7f, 5f);
                    g.FillEllipse(fgBrush, 12.5f, 14.5f, 7f, 5f);

                    // Mic cradle arc
                    g.DrawArc(fgPen, 9f, 11f, 14f, 11f, 0, 180);

                    // Mic stand
                    g.DrawLine(fgPen, 16f, 22.5f, 16f, 26f);
                    g.DrawLine(fgPen, 12f, 26f, 20f, 26f);

                    if (!active)
                    {
                        using (Pen slashPen = new Pen(Color.FromArgb(255, 95, 95), 2.8f))
                        {
                            slashPen.StartCap = LineCap.Round;
                            slashPen.EndCap = LineCap.Round;
                            g.DrawLine(slashPen, 7f, 25f, 25f, 7f);
                        }
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    using (Icon temp = Icon.FromHandle(hIcon))
                    {
                        return (Icon)temp.Clone();
                    }
                }
                finally
                {
                    NativeMethods.DestroyIcon(hIcon);
                }
            }
        }
    }

    internal sealed class DiagnosticsForm : Form
    {
        private readonly TextBox _logBox;

        public DiagnosticsForm()
        {
            Text = "Диагностика клавиши Copilot";
            Size = new Size(540, 340);
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;

            Label hint = new Label
            {
                Dock = DockStyle.Top,
                Height = 42,
                Padding = new Padding(10, 8, 10, 4),
                Text = "Нажмите кнопку Copilot на клавиатуре. Стандартная кнопка отправляет: LWin + LShift + F23 (0x86)."
            };

            _logBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Consolas", 9.5f)
            };

            Panel bottom = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 42,
                Padding = new Padding(8)
            };

            Button clearBtn = new Button
            {
                Text = "Очистить",
                Dock = DockStyle.Right,
                Width = 100
            };
            clearBtn.Click += (s, e) => _logBox.Clear();
            bottom.Controls.Add(clearBtn);

            Controls.Add(_logBox);
            Controls.Add(bottom);
            Controls.Add(hint);
        }

        public void AppendKeyEvent(string action, uint vkCode, uint scanCode, uint flags)
        {
            string keyName = ((Keys)vkCode).ToString();
            string mark = vkCode == NativeMethods.VK_F23 ? "  <-- COPILOT (ПЕРЕХВАЧЕНО)" : "";
            string line = string.Format(
                "[{0:HH:mm:ss.fff}] {1,-4} VK=0x{2:X2} ({3}) Scan=0x{4:X2} Flags=0x{5:X2}{6}{7}",
                DateTime.Now, action, vkCode, keyName, scanCode, flags, mark, Environment.NewLine
            );
            _logBox.AppendText(line);
        }
    }

    internal static class NativeMethods
    {
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100;
        public const int WM_KEYUP = 0x0101;
        public const int WM_SYSKEYDOWN = 0x0104;
        public const int WM_SYSKEYUP = 0x0105;

        public const uint LLKHF_INJECTED = 0x10;

        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_KEYUP = 0x0002;

        public const ushort VK_H = 0x48;
        public const ushort VK_LWIN = 0x5B;
        public const ushort VK_RWIN = 0x5C;
        public const ushort VK_F23 = 0x86;
        public const ushort VK_LSHIFT = 0xA0;
        public const ushort VK_RSHIFT = 0xA1;
        public const ushort VK_LCONTROL = 0xA2;
        public const ushort VK_RCONTROL = 0xA3;
        public const ushort VK_LMENU = 0xA4;
        public const ushort VK_RMENU = 0xA5;

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint uCode, uint uMapType);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetProcessDPIAware();
    }
}
