using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using TrayStats.Views;
using Xunit;

namespace TrayStats.Tests;

/// <summary>
/// Regression tests for window placement after a display configuration
/// change (monitor connect/disconnect, RDP console return). After such a
/// change the dashboard must sit on a monitor that still exists, and in
/// sidebar mode it must be flush against the right edge of the work area.
///
/// WPF requires a single Application instance per AppDomain on an STA
/// thread, so all tests in this class share one STA thread and one App.
/// </summary>
public class DisplayChangeTests : IDisposable
{
    private static readonly string PositionFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TrayStats", "window.json"
    );

    private static readonly object Gate = new();
    private static readonly ConcurrentQueue<Action> Queue = new();
    private static readonly ManualResetEventSlim Done = new(false);
    private static Thread? _thread;
    private static Exception? _workError;

    private string? _savedPositionJson;

    public DisplayChangeTests()
    {
        // Back up the real window.json for every test so Dispose restores it
        // instead of deleting the user's saved position.
        BackupPositionFile();
    }

    public void Dispose() => TryRestorePositionFile();

    [Fact]
    public void DockedSidebar_SitsFlushAtRightEdgeOfWorkArea()
    {
        RunSta(() =>
        {
            var popup = new DashboardPopup();
            popup.DockToSide();

            Native.Rect rc = Native.GetWindowRect(Handle(popup));
            (double workRightPx, double workBottomPx, double scale) = WorkAreaInPixels(popup);
            int bleed = (int)Math.Round(scale); // the 1-DIP dock bleed, in px

            Assert.True(Math.Abs(rc.Right - workRightPx) <= 2,
                $"Right edge {rc.Right} should be at the work-area right edge {workRightPx:F1}"
            );
            Assert.True(rc.Bottom - workBottomPx <= bleed + 1 && workBottomPx - rc.Bottom <= 2,
                $"Bottom edge {rc.Bottom} should be at the work-area bottom {workBottomPx:F1} (bleed {bleed}px)"
            );
            Assert.True(rc.Top <= 2, $"Top {rc.Top} should be at the screen top");
            Assert.True(rc.Right - rc.Left > 200, "Sidebar should have a sensible width");

            popup.ReleaseDock();
            popup.Close();
        }
        );
    }

    [Fact]
    public void DockedSidebar_RedocksOnValidMonitorAfterDisplayChange()
    {
        RunSta(() =>
        {
            var popup = new DashboardPopup();
            popup.DockToSide();

            // Simulate the state after a display change: the cached monitor
            // handle is invalid and the window's position no longer exists
            // on the virtual desktop.
            SetField(popup, "_dockedMonitor", IntPtr.Zero);
            popup.Left = -50000;
            popup.Top = -50000;

            InvokeDisplaySettled(popup);

            Native.Rect rc = Native.GetWindowRect(Handle(popup));
            (double workRightPx, double workBottomPx, double scale) = WorkAreaInPixels(popup);
            int bleed = (int)Math.Round(scale); // the 1-DIP dock bleed, in px

            Assert.True(rc.Left >= 0, $"Left {rc.Left} should be back on the virtual desktop");
            Assert.True(Math.Abs(rc.Right - workRightPx) <= 2,
                $"Right edge {rc.Right} should be at the work-area right edge {workRightPx:F1}"
            );
            Assert.True(rc.Bottom - workBottomPx <= bleed + 1 && workBottomPx - rc.Bottom <= 2,
                $"Bottom edge {rc.Bottom} should be at the work-area bottom {workBottomPx:F1} (bleed {bleed}px)"
            );

            popup.ReleaseDock();
            popup.Close();
        }
        );
    }

    [Fact]
    public void FloatingWindowOffScreen_IsMovedBackToTrayCorner()
    {
        RunSta(() =>
        {
            var popup = new DashboardPopup();
            popup.ShowAtTray();

            // Simulate the window's monitor going away: the window is now
            // far outside the virtual desktop.
            popup.Left = 100000;
            popup.Top = 100000;

            InvokeDisplaySettled(popup);

            var work = SystemParameters.WorkArea;
            Assert.True(popup.Left >= work.Left && popup.Left <= work.Right,
                $"Left {popup.Left} should be inside the work area {work}"
            );
            Assert.True(popup.Top >= work.Top,
                $"Top {popup.Top} should be inside the work area {work}"
            );

            popup.Close();
        }
        );
    }

    // ---- shared STA thread -------------------------------------------------

    private static void EnsureStaThread()
    {
        if (_thread != null)
        {
            return;
        }

        lock (Gate)
        {
            if (_thread != null)
            {
                return;
            }

            _thread = new Thread(() =>
            {
                // Loading the App resources makes the XAML-defined styles
                // (MetricRowStyle, ...) available to the windows under test.
                // OnStartup side effects do not run without app.Run().
                var app = new App();
                app.InitializeComponent();

                while (true)
                {
                    if (Queue.TryDequeue(out Action? work))
                    {
                        try { work(); }
                        catch (Exception ex) { _workError = ex; }
                        Done.Set();
                        continue;
                    }
                    Thread.Sleep(25);
                }
            }
            );
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.IsBackground = true;
            _thread.Start();
        }
    }

    private static void RunSta(Action action)
    {
        EnsureStaThread();
        Done.Reset();
        Queue.Enqueue(action);
        if (!Done.Wait(30_000))
        {
            throw new TimeoutException("WPF work did not complete in time");
        }

        var error = _workError;
        _workError = null;
        if (error != null)
        {
            throw new Exception("WPF work failed", error);
        }
    }

    // ---- helpers -----------------------------------------------------------

    private static IntPtr Handle(DashboardPopup popup) =>
        new WindowInteropHelper(popup).EnsureHandle();

    private static (double rightPx, double bottomPx, double scale) WorkAreaInPixels(Window w)
    {
        DpiScale dpi = VisualTreeHelper.GetDpi(w);
        var work = SystemParameters.WorkArea;
        return (work.Right * dpi.DpiScaleX, work.Bottom * dpi.DpiScaleY, dpi.DpiScaleX);
    }

    private static void InvokeDisplaySettled(DashboardPopup popup)
    {
        var method = typeof(DashboardPopup).GetMethod(
            "OnDisplaySettled", BindingFlags.Instance | BindingFlags.NonPublic
        )
            ?? throw new MissingMemberException("DashboardPopup.OnDisplaySettled");
        method.Invoke(popup, new object?[] { null, EventArgs.Empty });
    }

    private static void SetField(object target, string name, object value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingFieldException(nameof(DashboardPopup), name);
        field.SetValue(target, value);
    }

    private void BackupPositionFile()
    {
        _savedPositionJson = File.Exists(PositionFile) ? File.ReadAllText(PositionFile) : null;
    }

    private void TryRestorePositionFile()
    {
        try
        {
            if (_savedPositionJson == null)
            {
                if (File.Exists(PositionFile)) File.Delete(PositionFile);
            }
            else
            {
                File.WriteAllText(PositionFile, _savedPositionJson);
            }
        }
        catch { }
    }

    // ---- native ------------------------------------------------------------

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowRect", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowRectPinv(IntPtr hWnd, out Rect rect);

        public static Rect GetWindowRect(IntPtr hwnd)
        {
            if (!GetWindowRectPinv(hwnd, out Rect r))
            {
                throw new InvalidOperationException("GetWindowRect failed");
            }
            return r;
        }
    }
}
