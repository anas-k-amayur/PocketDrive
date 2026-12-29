using System.IO;
using System.Net;
using System.Windows;
using PocketDrive.Connectivity;

namespace PocketDrive.Desktop;

public partial class App : Application
{
    private readonly bool resourcesOnly;
    public App() { }
    internal App(bool resourcesOnly) => this.resourcesOnly = resourcesOnly;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (resourcesOnly) return;
        base.OnStartup(e);
        try
        {
            MainWindow = new MainWindow(DesktopOptions.Parse(e.Args));
            MainWindow.Show();
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            MessageBox.Show(error.Message, "PocketDrive", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
        }
    }
}

public sealed record DesktopOptions(
    string DataDirectory,
    IPAddress ListenAddress,
    int Port,
    bool StartInTray,
    string? LegacyPhase0Directory)
{
    public static DesktopOptions Parse(string[] args)
    {
        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PocketDrive");
        var dataDirectory = defaultRoot;
        string? legacyPhase0 = Path.Combine(defaultRoot, "Phase0");
        var listenAddress = IPAddress.Any;
        var port = 47821;
        var startInTray = false;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--tray")
            {
                startInTray = true;
                continue;
            }
            if (index + 1 == args.Length)
            {
                throw new ArgumentException($"Missing value for {args[index]}.");
            }
            var option = args[index++];
            var value = args[index];
            switch (option)
            {
                case "--data":
                    dataDirectory = Path.GetFullPath(value);
                    legacyPhase0 = null; // Explicit --data isolates tests/custom instances cleanly.
                    break;
                case "--listen":
                    if (!IPAddress.TryParse(value, out var address) ||
                        (!IPAddress.Any.Equals(address) && !LocalAddresses.IsLocalPeerAddress(address)))
                    {
                        throw new ArgumentException("--listen requires an IPv4 address on a local PocketDrive interface.");
                    }
                    listenAddress = address;
                    break;
                case "--port":
                    if (!TryGetPort(value, out port))
                    {
                        throw new ArgumentException("--port must be between 1 and 65535.");
                    }
                    break;
                default:
                    throw new ArgumentException($"Unknown option {option}. Use --data, --listen, --port or --tray.");
            }
        }
        return new DesktopOptions(dataDirectory, listenAddress, port, startInTray, legacyPhase0);
    }

    public static bool TryGetPort(string value, out int port) =>
        int.TryParse(value, out port) && port is >= 1 and <= ushort.MaxValue;
}
