using System.Buffers.Binary;
using System.ComponentModel;
using System.Net;
using System.Runtime.InteropServices;

namespace PocketDrive.Connectivity;

public sealed class DnsSdAdvertisement : IAsyncDisposable
{
    private const uint DnsRequestPending = 9506;
    private static readonly RegisterComplete Completion = OnComplete;
    private static readonly IntPtr CompletionPointer = Marshal.GetFunctionPointerForDelegate(Completion);
    private readonly int _interfaceIndex;
    private IntPtr _instance;

    private DnsSdAdvertisement(IntPtr instance, int interfaceIndex)
    {
        _instance = instance;
        _interfaceIndex = interfaceIndex;
    }

    public static async Task<DnsSdAdvertisement> RegisterAsync(LocalAddress address, int port, Guid serverId)
    {
        if (address.InterfaceIndex <= 0 || IPAddress.IsLoopback(address.Address))
        {
            throw new ArgumentException("Discovery requires a selected network interface.", nameof(address));
        }

        var label = $"PocketDrive-{serverId:N}"[..20];
        var ipv4 = BinaryPrimitives.ReadUInt32LittleEndian(address.Address.GetAddressBytes());
        var instance = DnsServiceConstructInstance(
            $"{label}._pocketdrive._tcp.local", $"{label}.local", ref ipv4, IntPtr.Zero,
            checked((ushort)port), 0, 0, 2, ["version", "id"], ["1", serverId.ToString()]);
        if (instance == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var result = new DnsSdAdvertisement(instance, address.InterfaceIndex);
        try
        {
            await result.RequestAsync(register: true).ConfigureAwait(false);
            return result;
        }
        catch
        {
            DnsServiceFreeInstance(instance);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_instance == IntPtr.Zero)
        {
            return;
        }

        try
        {
            await RequestAsync(register: false).ConfigureAwait(false);
        }
        finally
        {
            DnsServiceFreeInstance(_instance);
            _instance = IntPtr.Zero;
        }
    }

    private async Task RequestAsync(bool register)
    {
        var pending = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = GCHandle.Alloc(pending);
        try
        {
            var request = new RegisterRequest
            {
                Version = 1,
                InterfaceIndex = checked((uint)_interfaceIndex),
                ServiceInstance = _instance,
                CompletionCallback = CompletionPointer,
                QueryContext = GCHandle.ToIntPtr(context)
            };
            var status = register
                ? DnsServiceRegister(ref request, IntPtr.Zero)
                : DnsServiceDeRegister(ref request, IntPtr.Zero);
            if (status == DnsRequestPending)
            {
                status = await pending.Task.ConfigureAwait(false);
            }
            if (status != 0)
            {
                throw new Win32Exception(checked((int)status));
            }
        }
        finally
        {
            context.Free();
        }
    }

    private static void OnComplete(uint status, IntPtr queryContext, IntPtr serviceInstance)
    {
        if (serviceInstance != IntPtr.Zero)
        {
            DnsServiceFreeInstance(serviceInstance);
        }

        var pending = (TaskCompletionSource<uint>)GCHandle.FromIntPtr(queryContext).Target!;
        pending.SetResult(status);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr ServiceInstance;
        public IntPtr CompletionCallback;
        public IntPtr QueryContext;
        public IntPtr Credentials;
        public int UnicastEnabled;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RegisterComplete(uint status, IntPtr queryContext, IntPtr serviceInstance);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr DnsServiceConstructInstance(
        string serviceName, string hostName, ref uint ipv4, IntPtr ipv6, ushort port,
        ushort priority, ushort weight, uint propertyCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceRegister(ref RegisterRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern uint DnsServiceDeRegister(ref RegisterRequest request, IntPtr cancel);

    [DllImport("dnsapi.dll", ExactSpelling = true)]
    private static extern void DnsServiceFreeInstance(IntPtr instance);
}
