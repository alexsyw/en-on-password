using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

namespace EnOnPassword
{
    static class Program
    {
        private const string AppName = "EnOnPassword";
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
        private const int LANG_ENGLISH = 0x0409;

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll")]
        private static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[] lpList);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GUITHREADINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hwndActive;
            public IntPtr hwndFocus;
            public IntPtr hwndCapture;
            public IntPtr hwndMenuOwner;
            public IntPtr hwndMoveSize;
            public IntPtr hwndCaret;
            public RECT rcCaret;
        }

        private static Mutex _mutex;
        private static IntPtr _fgHook = IntPtr.Zero;
        private static WinEventDelegate _fgDelegate;
        private static AutomationFocusChangedEventHandler _uiaHandler;

        private static readonly object _stateLock = new object();
        private static bool _enabled = true;
        private static bool _restorePrevious = true;

        private static bool _inPasswordField = false;
        private static IntPtr _savedHkl = IntPtr.Zero;
        private static IntPtr _lastKnownHkl = IntPtr.Zero;
        private static IntPtr _englishHkl = IntPtr.Zero;

        // Background worker for UIA inspection (coalescing, never blocks UI thread)
        private static readonly AutoResetEvent _uiaSignal = new AutoResetEvent(false);
        private static AutomationElement _pendingUiaElement = null;
        private static int _checkFocusedFlag = 0;
        private static volatile bool _exiting = false;
        private static Thread _uiaWorker;

        [STAThread]
        static void Main()
        {
            bool createdNew;
            _mutex = new Mutex(true, "Global\\EnOnPassword_SingleInstance_Mutex", out createdNew);
            if (!createdNew)
            {
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            _englishHkl = FindEnglishHkl();

            using (var tray = CreateTrayIcon())
            {
                StartHooks();

                // Check initial focused element on startup
                Interlocked.Exchange(ref _checkFocusedFlag, 1);
                _uiaSignal.Set();

                Application.Run();

                StopHooks();
                tray.Visible = false;
            }

            _mutex.ReleaseMutex();
            _mutex.Dispose();
        }

        private static NotifyIcon CreateTrayIcon()
        {
            var menu = new ContextMenuStrip();

            var titleItem = new ToolStripMenuItem("EnOnPassword (macOS-style)")
            {
                Enabled = false
            };
            menu.Items.Add(titleItem);
            menu.Items.Add(new ToolStripSeparator());

            var enabledItem = new ToolStripMenuItem("Enabled")
            {
                Checked = _enabled,
                CheckOnClick = true
            };
            enabledItem.CheckedChanged += (s, e) =>
            {
                lock (_stateLock)
                {
                    _enabled = enabledItem.Checked;
                    if (!_enabled)
                    {
                        _inPasswordField = false;
                        _savedHkl = IntPtr.Zero;
                    }
                }
            };
            menu.Items.Add(enabledItem);

            var restoreItem = new ToolStripMenuItem("Restore previous layout on exit")
            {
                Checked = _restorePrevious,
                CheckOnClick = true
            };
            restoreItem.CheckedChanged += (s, e) =>
            {
                lock (_stateLock)
                {
                    _restorePrevious = restoreItem.Checked;
                }
            };
            menu.Items.Add(restoreItem);

            var startupItem = new ToolStripMenuItem("Run at Windows startup")
            {
                Checked = IsStartupEnabled(),
                CheckOnClick = true
            };
            startupItem.CheckedChanged += (s, e) => SetStartupEnabled(startupItem.Checked);
            menu.Items.Add(startupItem);

            menu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("Exit");
            exitItem.Click += (s, e) => Application.Exit();
            menu.Items.Add(exitItem);

            return new NotifyIcon
            {
                Icon = CreateEnIcon(),
                Text = "EnOnPassword: auto-switch to EN on password fields",
                ContextMenuStrip = menu,
                Visible = true
            };
        }

        private static bool IsStartupEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false))
                {
                    return key != null && key.GetValue(AppName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void SetStartupEnabled(bool enable)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
                    }
                    else
                    {
                        key.DeleteValue(AppName, false);
                    }
                }
            }
            catch
            {
                // Ignore registry access failures
            }
        }

        private static Icon CreateEnIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var bg = new SolidBrush(Color.FromArgb(26, 115, 232)))
                {
                    g.FillEllipse(bg, 1, 1, 30, 30);
                }
                using (var font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Point))
                using (var fg = new SolidBrush(Color.White))
                {
                    var sf = new StringFormat
                    {
                        Alignment = StringAlignment.Center,
                        LineAlignment = StringAlignment.Center
                    };
                    g.DrawString("EN", font, fg, new RectangleF(0, 1, 32, 32), sf);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        private static void StartHooks()
        {
            _fgDelegate = new WinEventDelegate(OnForegroundChanged);
            _fgHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _fgDelegate,
                0,
                0,
                WINEVENT_OUTOFCONTEXT);

            _uiaWorker = new Thread(UiaWorkerLoop)
            {
                IsBackground = true,
                Name = "UiaPasswordFocusWorker"
            };
            _uiaWorker.SetApartmentState(ApartmentState.MTA);
            _uiaWorker.Start();

            try
            {
                _uiaHandler = new AutomationFocusChangedEventHandler(OnUiaFocusChanged);
                Automation.AddAutomationFocusChangedEventHandler(_uiaHandler);
            }
            catch
            {
                // UIA registration failed
            }
        }

        private static void StopHooks()
        {
            _exiting = true;
            _uiaSignal.Set();

            if (_fgHook != IntPtr.Zero)
            {
                UnhookWinEvent(_fgHook);
                _fgHook = IntPtr.Zero;
            }

            if (_uiaHandler != null)
            {
                try
                {
                    Automation.RemoveAutomationFocusChangedEventHandler(_uiaHandler);
                }
                catch { }
                _uiaHandler = null;
            }
        }

        private static void OnForegroundChanged(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime)
        {
            if (!_enabled || hwnd == IntPtr.Zero) return;
            Interlocked.Exchange(ref _checkFocusedFlag, 1);
            _uiaSignal.Set();
        }

        private static void OnUiaFocusChanged(object sender, AutomationFocusChangedEventArgs e)
        {
            if (!_enabled) return;
            var el = sender as AutomationElement;
            if (el == null) return;
            Interlocked.Exchange(ref _pendingUiaElement, el);
            _uiaSignal.Set();
        }

        private static void UiaWorkerLoop()
        {
            while (!_exiting)
            {
                _uiaSignal.WaitOne(250);
                if (_exiting) break;

                var el = Interlocked.Exchange(ref _pendingUiaElement, null);
                bool checkFocused = Interlocked.Exchange(ref _checkFocusedFlag, 0) == 1;

                if (el == null && checkFocused)
                {
                    try
                    {
                        el = AutomationElement.FocusedElement;
                    }
                    catch
                    {
                        continue;
                    }
                }

                if (el == null) continue;

                bool isPassword = false;
                try
                {
                    isPassword = el.Current.IsPassword;
                }
                catch
                {
                    continue;
                }

                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    ApplyPasswordLayout(fg, isPassword);
                }
            }
        }

        private static void ApplyPasswordLayout(IntPtr fgHwnd, bool isPasswordElement)
        {
            lock (_stateLock)
            {
                if (!_enabled) return;

                IntPtr currentHkl = GetCurrentLayout(fgHwnd);

                if (isPasswordElement)
                {
                    if (!_inPasswordField)
                    {
                        _inPasswordField = true;
                        // On newly focused windows, GetKeyboardLayout(newThread) may temporarily
                        // report stale 0x0409 before Windows ctfmon pushes the global layout.
                        if (GetLangId(currentHkl) != LANG_ENGLISH)
                        {
                            _savedHkl = currentHkl;
                        }
                        else if (_lastKnownHkl != IntPtr.Zero && GetLangId(_lastKnownHkl) != LANG_ENGLISH)
                        {
                            _savedHkl = _lastKnownHkl;
                        }
                        else
                        {
                            _savedHkl = IntPtr.Zero;
                        }

                        SwitchLayout(fgHwnd, _englishHkl, true);
                    }
                    else if (GetLangId(currentHkl) != LANG_ENGLISH)
                    {
                        SwitchLayout(fgHwnd, _englishHkl, true);
                    }
                }
                else
                {
                    if (_inPasswordField)
                    {
                        _inPasswordField = false;
                        if (_restorePrevious && _savedHkl != IntPtr.Zero)
                        {
                            // Only restore if still on English (do not override manual switches)
                            if (GetLangId(currentHkl) == LANG_ENGLISH)
                            {
                                SwitchLayout(fgHwnd, _savedHkl, false);
                                _lastKnownHkl = _savedHkl;
                            }
                            else
                            {
                                _lastKnownHkl = currentHkl;
                            }
                        }
                        else if (currentHkl != IntPtr.Zero)
                        {
                            _lastKnownHkl = currentHkl;
                        }
                        _savedHkl = IntPtr.Zero;
                    }
                    else if (currentHkl != IntPtr.Zero)
                    {
                        _lastKnownHkl = currentHkl;
                    }
                }
            }
        }

        private static IntPtr GetCurrentLayout(IntPtr fgHwnd)
        {
            uint tid = GetFocusedThreadId(fgHwnd);
            if (tid == 0) return IntPtr.Zero;
            return GetKeyboardLayout(tid);
        }

        private static uint GetFocusedThreadId(IntPtr fgHwnd)
        {
            var gui = new GUITHREADINFO();
            gui.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(0, ref gui) && gui.hwndFocus != IntPtr.Zero)
            {
                uint dummy;
                return GetWindowThreadProcessId(gui.hwndFocus, out dummy);
            }

            uint pid;
            return GetWindowThreadProcessId(fgHwnd, out pid);
        }

        private static void SwitchLayout(IntPtr fgHwnd, IntPtr targetHkl, bool retryOnce)
        {
            if (targetHkl == IntPtr.Zero || fgHwnd == IntPtr.Zero) return;

            PostLayoutChange(fgHwnd, targetHkl);

            if (retryOnce)
            {
                // Newly focused windows (especially Electron/browser popups) receive an async
                // global layout push from Windows ctfmon ~30-150ms after focus.
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    int[] delays = new[] { 70, 150 };
                    foreach (int delay in delays)
                    {
                        Thread.Sleep(delay);
                        lock (_stateLock)
                        {
                            if (!_inPasswordField || !_enabled) return;
                            IntPtr currentFg = GetForegroundWindow();
                            if (currentFg != fgHwnd) return;
                            IntPtr nowHkl = GetCurrentLayout(currentFg);
                            if (GetLangId(nowHkl) != GetLangId(targetHkl))
                            {
                                PostLayoutChange(currentFg, targetHkl);
                            }
                        }
                    }
                });
            }
        }

        private static void PostLayoutChange(IntPtr fgHwnd, IntPtr targetHkl)
        {
            IntPtr targetWnd = fgHwnd;
            var gui = new GUITHREADINFO();
            gui.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(0, ref gui) && gui.hwndFocus != IntPtr.Zero)
            {
                targetWnd = gui.hwndFocus;
            }

            PostMessage(targetWnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, targetHkl);
            if (targetWnd != fgHwnd)
            {
                PostMessage(fgHwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, targetHkl);
            }
        }

        private static IntPtr FindEnglishHkl()
        {
            int count = GetKeyboardLayoutList(0, null);
            if (count > 0)
            {
                var list = new IntPtr[count];
                GetKeyboardLayoutList(count, list);
                foreach (var hkl in list)
                {
                    if (GetLangId(hkl) == LANG_ENGLISH)
                    {
                        return hkl;
                    }
                }
            }
            return (IntPtr)0x04090409;
        }

        private static int GetLangId(IntPtr hkl)
        {
            return (int)((long)hkl & 0xFFFF);
        }
    }
}
