using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace LinuxReader.Gui;

internal sealed class WindowBoundsState
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool IsMaximized { get; set; }
    public double LeftPaneWidth { get; set; }
    public double RightPaneWidth { get; set; }
}

internal static class WindowStateManager
{
    private const double DefaultPreferredWidth = 1120;
    private const double DefaultPreferredHeight = 660;
    private const double DefaultMinWidth = 760;
    private const double DefaultMinHeight = 480;
    private const double DefaultLeftPaneWidth = 260;
    private const double DefaultRightPaneWidth = 310;

    private static readonly string StateFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LinuxReader",
        "window-state.json");

    public static string GetAppVersionDisplay()
    {
        var asm = Assembly.GetExecutingAssembly();
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIndex = infoVer.IndexOf('+');
            string clean = plusIndex > 0 ? infoVer[..plusIndex] : infoVer;
            return clean.StartsWith('v') ? clean : "v" + clean;
        }

        var ver = asm.GetName().Version;
        return ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v1.0.0";
    }

    public static (string DistributionMode, string ExecutablePath) GetDistributionInfo()
    {
        string exePath = Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];
        string localAppDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs",
            "Linux File Reader");
        string programFilesDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

        bool isInstalled = exePath.StartsWith(localAppDir, StringComparison.OrdinalIgnoreCase) ||
                           exePath.StartsWith(programFilesDir, StringComparison.OrdinalIgnoreCase);

        return (isInstalled ? "Installed" : "Portable Single-File", exePath);
    }

    public static WindowBoundsState? LoadState()
    {
        try
        {
            if (!File.Exists(StateFilePath)) return null;
            string json = File.ReadAllText(StateFilePath);
            var state = JsonSerializer.Deserialize<WindowBoundsState>(json);
            if (state == null || state.Width <= 0 || state.Height <= 0 ||
                double.IsNaN(state.Width) || double.IsNaN(state.Height) ||
                double.IsNaN(state.Left) || double.IsNaN(state.Top))
            {
                return null;
            }
            return state;
        }
        catch
        {
            return null;
        }
    }

    public static void SaveState(Window window, double leftPaneWidth, double rightPaneWidth)
    {
        try
        {
            Rect bounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.Width, window.Height)
                : window.RestoreBounds;

            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0 ||
                double.IsNaN(bounds.Left) || double.IsNaN(bounds.Top))
            {
                return;
            }

            var state = new WindowBoundsState
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                IsMaximized = window.WindowState == WindowState.Maximized,
                LeftPaneWidth = leftPaneWidth,
                RightPaneWidth = rightPaneWidth
            };

            string? dir = Path.GetDirectoryName(StateFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(StateFilePath, json);
        }
        catch
        {
            // Ignore persistence failures on read-only profiles
        }
    }

    public static void DeleteSavedState()
    {
        try
        {
            if (File.Exists(StateFilePath))
            {
                File.Delete(StateFilePath);
            }
        }
        catch
        {
            // Ignore cleanup failures
        }
    }

    public static void ApplyInitialBounds(
        Window window,
        WindowBoundsState? savedState,
        Action<double, double>? applyPaneWidths = null)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        IntPtr hMonitor = ResolveTargetMonitor(window, hwnd, savedState);

        if (hMonitor != IntPtr.Zero && TryGetMonitorMetrics(hMonitor, out RECT rcWork, out double scaleX, out double scaleY))
        {
            double workLeft = rcWork.Left / scaleX;
            double workTop = rcWork.Top / scaleY;
            double workWidth = (rcWork.Right - rcWork.Left) / scaleX;
            double workHeight = (rcWork.Bottom - rcWork.Top) / scaleY;

            ApplyClampedDipBounds(window, hwnd, new Rect(workLeft, workTop, workWidth, workHeight), scaleX, scaleY, savedState);
        }
        else
        {
            Rect fallbackWorkArea = SystemParameters.WorkArea;
            ApplyClampedDipBounds(window, hwnd, fallbackWorkArea, 1.0, 1.0, savedState);
        }

        if (savedState != null)
        {
            if (savedState.LeftPaneWidth >= 180 && savedState.RightPaneWidth >= 230)
            {
                applyPaneWidths?.Invoke(savedState.LeftPaneWidth, savedState.RightPaneWidth);
            }

            if (savedState.IsMaximized)
            {
                window.WindowState = WindowState.Maximized;
            }
        }
    }

    public static void ResetToDefaultBounds(Window window, Action<double, double>? applyPaneWidths = null)
    {
        DeleteSavedState();
        if (window.WindowState != WindowState.Normal)
        {
            window.WindowState = WindowState.Normal;
        }

        applyPaneWidths?.Invoke(DefaultLeftPaneWidth, DefaultRightPaneWidth);
        ApplyInitialBounds(window, savedState: null, applyPaneWidths: null);
    }

    private static void ApplyClampedDipBounds(
        Window window,
        IntPtr hwnd,
        Rect workArea,
        double scaleX,
        double scaleY,
        WindowBoundsState? savedState)
    {
        const double outerMargin = 24;
        double safeAvailableWidth = Math.Max(320, workArea.Width - outerMargin);
        double safeAvailableHeight = Math.Max(240, workArea.Height - outerMargin);

        window.MinWidth = Math.Min(DefaultMinWidth, safeAvailableWidth);
        window.MinHeight = Math.Min(DefaultMinHeight, safeAvailableHeight);

        double targetWidth;
        double targetHeight;
        double targetLeft;
        double targetTop;

        if (savedState != null)
        {
            targetWidth = Math.Clamp(savedState.Width, window.MinWidth, Math.Max(window.MinWidth, workArea.Width));
            targetHeight = Math.Clamp(savedState.Height, window.MinHeight, Math.Max(window.MinHeight, workArea.Height));
            targetLeft = Math.Clamp(savedState.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - targetWidth));
            targetTop = Math.Clamp(savedState.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - targetHeight));
        }
        else
        {
            double proportionalWidth = Math.Min(DefaultPreferredWidth, Math.Round(workArea.Width * 0.78));
            double proportionalHeight = Math.Min(DefaultPreferredHeight, Math.Round(workArea.Height * 0.84));

            targetWidth = Math.Clamp(proportionalWidth, window.MinWidth, safeAvailableWidth);
            targetHeight = Math.Clamp(proportionalHeight, window.MinHeight, safeAvailableHeight);
            targetLeft = Math.Max(workArea.Left, workArea.Left + Math.Round((workArea.Width - targetWidth) / 2.0));
            targetTop = Math.Max(workArea.Top, workArea.Top + Math.Round((workArea.Height - targetHeight) / 2.0));
        }

        if (hwnd != IntPtr.Zero)
        {
            int physX = (int)Math.Round(targetLeft * scaleX);
            int physY = (int)Math.Round(targetTop * scaleY);
            int physW = (int)Math.Round(targetWidth * scaleX);
            int physH = (int)Math.Round(targetHeight * scaleY);

            SetWindowPos(hwnd, IntPtr.Zero, physX, physY, physW, physH, SWP_NOZORDER | SWP_NOACTIVATE);

            var source = PresentationSource.FromVisual(window);
            if (source?.CompositionTarget != null)
            {
                Matrix m = source.CompositionTarget.TransformFromDevice;
                Point dipSize = m.Transform(new Point(physW, physH));
                Point dipPos = m.Transform(new Point(physX, physY));
                if (dipSize.X > 0 && dipSize.Y > 0)
                {
                    targetWidth = dipSize.X;
                    targetHeight = dipSize.Y;
                    targetLeft = dipPos.X;
                    targetTop = dipPos.Y;
                }
            }
        }

        window.Width = targetWidth;
        window.Height = targetHeight;
        window.Left = targetLeft;
        window.Top = targetTop;
    }

    private static IntPtr ResolveTargetMonitor(Window window, IntPtr hwnd, WindowBoundsState? savedState)
    {
        if (savedState != null)
        {
            var source = PresentationSource.FromVisual(window);
            Matrix toDevice = source?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
            Point tl = toDevice.Transform(new Point(savedState.Left, savedState.Top));
            Point br = toDevice.Transform(new Point(savedState.Left + savedState.Width, savedState.Top + savedState.Height));
            var rect = new RECT
            {
                Left = (int)Math.Round(tl.X),
                Top = (int)Math.Round(tl.Y),
                Right = (int)Math.Round(br.X),
                Bottom = (int)Math.Round(br.Y)
            };
            IntPtr savedMon = MonitorFromRect(ref rect, MONITOR_DEFAULTTONEAREST);
            if (savedMon != IntPtr.Zero) return savedMon;
        }

        if (GetCursorPos(out var cursorPt))
        {
            IntPtr cursorMon = MonitorFromPoint(cursorPt, MONITOR_DEFAULTTONEAREST);
            if (cursorMon != IntPtr.Zero) return cursorMon;
        }

        return hwnd != IntPtr.Zero ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST) : IntPtr.Zero;
    }

    private static bool TryGetMonitorMetrics(IntPtr hMonitor, out RECT rcWork, out double scaleX, out double scaleY)
    {
        rcWork = default;
        scaleX = 1.0;
        scaleY = 1.0;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(hMonitor, ref info))
        {
            return false;
        }

        rcWork = info.rcWork;

        try
        {
            if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 &&
                dpiX > 0 && dpiY > 0)
            {
                scaleX = dpiX / 96.0;
                scaleY = dpiY / 96.0;
                return true;
            }
        }
        catch
        {
            // Fall back to default 96 DPI scale if shcore.dll is unavailable
        }

        return true;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect([In] ref RECT lprc, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
