using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace VinnytsiaLightWidget;

internal static class Program
{
    // Must match Package.appxmanifest (com:Class Id and CreateInstance ClassId)
    private static readonly Guid ProviderClsid = new("82c642de-da9a-4f2e-ba07-8042222d1076");

    private const uint ClsctxLocalServer = 4;
    private const uint RegclsMultipleUse = 1;

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
        {
            string queue = args.SkipWhile(a => !string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase))
                .Skip(1)
                .FirstOrDefault() ?? "1.1";

            var source = new VinnytsiaPowerDataSource();
            PowerScheduleSnapshot snap = source.GetScheduleAsync(queue).GetAwaiter().GetResult();
            Console.WriteLine($"Queue={snap.QueueId} Source={snap.SourceName} Updated={snap.SourceUpdatedText} Alert={snap.AlertMode}");
            Console.WriteLine($"Today {snap.Today.Date:yyyy-MM-dd} published={snap.Today.IsPublished}: {string.Join("", snap.Today.Hours.Select(h => h == HourState.On ? "+" : h == HourState.Off ? "-" : h == HourState.Possible ? "~" : "?"))}");
            Console.WriteLine($"Tomorrow {snap.Tomorrow?.Date:yyyy-MM-dd} published={snap.Tomorrow?.IsPublished}");
            return 0;
        }

        bool registerComServer = args.Any(a =>
            string.Equals(a, "-RegisterProcessAsComServer", StringComparison.OrdinalIgnoreCase));

        if (!registerComServer)
        {
            // Direct launch outside COM activation: nothing to host interactively.
            return 0;
        }

        using var provider = new PowerWidgetProvider();
        var factory = new WidgetProviderFactory(() => provider);

        IntPtr factoryUnknown = Marshal.GetIUnknownForObject(factory);
        uint registrationCookie = 0;

        using var shutdownEvent = new ManualResetEventSlim(false);
        ApplicationContext? trayContext = null;
        TrayStatusController? trayController = null;

        var trayThread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            trayController = new TrayStatusController(
                provider: provider,
                openWidgetsBoard: OpenWidgetsBoard,
                requestExit: () =>
                {
                    shutdownEvent.Set();
                    trayContext?.ExitThread();
                });

            provider.SnapshotUpdated += (snap, ts) => trayController?.UpdateFromSnapshot(snap, ts);
            _ = provider.RefreshAllAsync(forceFetch: false);

            trayContext = new ApplicationContext();
            Application.Run(trayContext);
        })
        {
            IsBackground = true,
            Name = "TrayUiThread"
        };
        trayThread.SetApartmentState(ApartmentState.STA);

        try
        {
            Guid clsid = ProviderClsid;
            int hr = CoRegisterClassObject(
                ref clsid,
                factoryUnknown,
                ClsctxLocalServer,
                RegclsMultipleUse,
                out registrationCookie);

            Marshal.ThrowExceptionForHR(hr);
            trayThread.Start();

            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                shutdownEvent.Set();
                trayContext?.ExitThread();
            };

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                shutdownEvent.Set();
                trayContext?.ExitThread();
            };

            shutdownEvent.Wait();
        }
        finally
        {
            trayContext?.ExitThread();
            trayController?.Dispose();

            if (registrationCookie != 0)
            {
                _ = CoRevokeClassObject(registrationCookie);
            }

            if (factoryUnknown != IntPtr.Zero)
            {
                Marshal.Release(factoryUnknown);
            }
        }

        return 0;
    }

    private static void OpenWidgetsBoard()
    {
        try
        {
            Process.Start(new ProcessStartInfo("widgets://")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore if URI handler is unavailable
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(
        ref Guid rclsid,
        IntPtr pUnk,
        uint dwClsContext,
        uint flags,
        out uint lpdwRegister);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint dwRegister);

    [ComImport]
    [Guid("00000001-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IClassFactory
    {
        [PreserveSig]
        int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject);

        [PreserveSig]
        int LockServer([MarshalAs(UnmanagedType.Bool)] bool fLock);
    }

    [ComVisible(true)]
    private sealed class WidgetProviderFactory(Func<IWidgetProvider> factory) : IClassFactory
    {
        private const int S_OK = 0;
        private const int E_NOINTERFACE = unchecked((int)0x80004002);
        private const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);

        public int CreateInstance(IntPtr pUnkOuter, ref Guid riid, out IntPtr ppvObject)
        {
            ppvObject = IntPtr.Zero;

            if (pUnkOuter != IntPtr.Zero)
            {
                return CLASS_E_NOAGGREGATION;
            }

            IWidgetProvider instance = factory();
            IntPtr ccw = MarshalInspectable<IWidgetProvider>.FromManaged(instance);

            try
            {
                int hr = Marshal.QueryInterface(ccw, ref riid, out ppvObject);
                return hr == S_OK ? S_OK : E_NOINTERFACE;
            }
            finally
            {
                if (ccw != IntPtr.Zero)
                {
                    Marshal.Release(ccw);
                }
            }
        }

        public int LockServer(bool fLock) => S_OK;
    }
}