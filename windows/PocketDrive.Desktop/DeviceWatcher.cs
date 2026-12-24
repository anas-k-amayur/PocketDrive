using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace PocketDrive.Desktop;

internal sealed class DeviceWatcher : IDisposable
{
    private const int WmDeviceChange = 0x0219;
    private const int DbtDeviceArrival = 0x8000;
    private const int DbtDeviceRemoveComplete = 0x8004;
    private const int DbtDevNodesChanged = 0x0007;

    private readonly DispatcherTimer debounce;
    private readonly Action onChanged;
    private HwndSource? source;

    public DeviceWatcher(Window window, Action onChanged)
    {
        this.onChanged = onChanged;
        debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        debounce.Tick += (_, _) =>
        {
            debounce.Stop();
            this.onChanged();
        };

        var helper = new WindowInteropHelper(window);
        if (helper.Handle != IntPtr.Zero)
            Attach(helper.Handle);
        else
            window.SourceInitialized += (_, _) => Attach(new WindowInteropHelper(window).Handle);
    }

    private void Attach(IntPtr handle)
    {
        if (source is not null || handle == IntPtr.Zero)
            return;
        source = HwndSource.FromHwnd(handle);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDeviceChange)
        {
            var code = wParam.ToInt32();
            if (code is DbtDeviceArrival or DbtDeviceRemoveComplete or DbtDevNodesChanged)
            {
                debounce.Stop();
                debounce.Start();
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        debounce.Stop();
        source?.RemoveHook(WndProc);
        source = null;
    }
}
