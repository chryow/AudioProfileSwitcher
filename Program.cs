using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AudioProfileSwitcher;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => HandleCrash("UI thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            HandleCrash("AppDomain", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLog.Error("Unobserved task exception", e.Exception);
            e.SetObserved();
        };

        // Internal one-shot self-update applier (strictly restricted to %AppData%\AudioProfileSwitcher\updates\).
        if (args.Any(a => a.Equals("--apply-update", StringComparison.OrdinalIgnoreCase)))
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            UpdateService.RunApplyUpdateMode();
            return;
        }

        string? updatedToVersion = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--updated-to", StringComparison.OrdinalIgnoreCase))
            {
                updatedToVersion = ProfileLogic.SanitizeDisplayString(args[i + 1], 32, "");
                if (updatedToVersion.Length == 0) updatedToVersion = null;
                break;
            }
        }

        // Single instance: a second launch just asks the first one to show its window.
        using var mutex = new Mutex(true, @"Local\AudioProfileSwitcher.Instance", out bool isFirst);
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AudioProfileSwitcher.Show");
        if (!isFirst && updatedToVersion != null)
        {
            try { isFirst = mutex.WaitOne(5000); }
            catch (AbandonedMutexException) { isFirst = true; }
        }
        if (!isFirst)
        {
            showEvent.Set();
            return;
        }

        AppLog.Info($"AudioProfileSwitcher v{AppInfo.Version} ({AppInfo.BuildFlavorLabel}) starting.");
        UpdateService.CleanupStagedUpdatesAsync();

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        bool startMinimized = args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        var form = new MainForm(startMinimized, updatedToVersion);

        var listener = new Thread(() =>
        {
            while (true)
            {
                try { showEvent.WaitOne(); } catch { return; }
                if (form.IsDisposed) return;
                try
                {
                    if (form.IsHandleCreated) form.BeginInvoke(new Action(form.ShowFromTray));
                }
                catch { /* form is closing */ }
            }
        })
        { IsBackground = true };
        listener.Start();

        Application.ApplicationExit += (_, _) => Theme.DisposeResources();
        Application.Run(form);
        AppLog.Info("AudioProfileSwitcher exited cleanly.");
    }

    private static void HandleCrash(string source, Exception? ex)
    {
        AppLog.Error($"Unhandled exception ({source})", ex);
        try
        {
            MessageBox.Show(
                $"AudioSwitcher ran into an unexpected error:\n\n{ex?.Message ?? "Unknown error"}\n\nDetails were written to:\n{AppLog.FilePath}",
                "AudioSwitcher Error",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        catch { }
    }
}

internal static class Native
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern int SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

    /// <summary>Light Editorial E-Ink title bar caption, text, and ink border (Windows 11; safe no-op on Windows 10).</summary>
    public static void EditorialDialogChrome(IntPtr hwnd)
    {
        int darkOff = 0;
        try { DwmSetWindowAttribute(hwnd, 20, ref darkOff, sizeof(int)); } catch { }
        int capColor = ToColorRef(Theme.Paper);
        try { DwmSetWindowAttribute(hwnd, 35, ref capColor, sizeof(int)); } catch { }
        int textColor = ToColorRef(Theme.Ink);
        try { DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int)); } catch { }
        SetBorderColor(hwnd, Theme.StrongBorder);
        CrispCorners(hwnd);
    }

    /// <summary>Crisp square corners on Windows 11 so 1px solid ink outer borders remain razor-sharp.</summary>
    public static void CrispCorners(IntPtr hwnd)
    {
        int square = 1; // DWMWCP_DONOTROUND
        try { DwmSetWindowAttribute(hwnd, 33, ref square, sizeof(int)); } catch { }
    }

    /// <summary>Tints the native Windows 11 DWM border (ignored on Windows 10).</summary>
    public static void SetBorderColor(IntPtr hwnd, Color color)
    {
        int colorRef = ToColorRef(color);
        try { DwmSetWindowAttribute(hwnd, 34, ref colorRef, sizeof(int)); } catch { }
    }

    public static void DragWindow(IntPtr hwnd)
    {
        ReleaseCapture();
        SendMessage(hwnd, 0xA1, 0x2, 0); // WM_NCLBUTTONDOWN, HTCAPTION
    }

    public static void BringToFrontNative(IntPtr hwnd)
    {
        try { SetForegroundWindow(hwnd); } catch { }
    }

    public static bool IsKeyDown(int virtualKey) =>
        virtualKey > 0 && (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    public static bool ControlKeyDown() => IsKeyDown(0x11); // VK_CONTROL
    public static bool ShiftKeyDown() => IsKeyDown(0x10);   // VK_SHIFT
    public static bool AltKeyDown() => IsKeyDown(0x12);     // VK_MENU

    public static bool WinKeyDown() =>
        IsKeyDown(0x5B) || IsKeyDown(0x5C);

    /// <summary>
    /// Checks live hardware key/mouse button state for global Push-to-Mute / Push-to-Talk without
    /// installing any low-level hook. Does not block extra held keys (e.g. Shift/Ctrl while gaming).
    /// </summary>
    public static bool IsBindingPressed(HotKeyBinding binding)
    {
        if (!binding.IsPushKeyEnabled) return false;
        if (!IsKeyDown((int)binding.Key)) return false;

        if ((binding.Modifiers & HotKeyModifiers.Control) != 0 && !ControlKeyDown()) return false;
        if ((binding.Modifiers & HotKeyModifiers.Shift) != 0 && !ShiftKeyDown()) return false;
        if ((binding.Modifiers & HotKeyModifiers.Alt) != 0 && !AltKeyDown()) return false;
        if ((binding.Modifiers & HotKeyModifiers.Win) != 0 && !WinKeyDown()) return false;
        return true;
    }
}