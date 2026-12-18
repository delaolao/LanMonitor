using System.Runtime.InteropServices;

namespace LanMonitor.Agent.Services;

/// <summary>
/// 最小 Windows 服务宿主（P/Invoke），避免引入完整 Hosting 框架导致体积膨胀。
/// 安装服务时二进制路径需带 --service 参数。
/// </summary>
public static class WindowsServiceHost
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint NoError = 0;
    private const uint ErrorCallNotImplemented = 120;

    private static string _serviceName = "wpscloudkit";
    private static Func<CancellationToken, Task>? _runAsync;
    private static CancellationTokenSource? _cts;
    private static Task? _runTask;
    private static IntPtr _statusHandle;
    private static ServiceMainDelegate? _serviceMain;
    private static HandlerDelegate? _handler;

    public static int Run(string serviceName, Func<CancellationToken, Task> runAsync)
    {
        _serviceName = serviceName;
        _runAsync = runAsync;
        _serviceMain = ServiceMain;
        _handler = Handler;

        var table = new[]
        {
            new ServiceTableEntry { ServiceName = serviceName, ServiceProc = _serviceMain },
            new ServiceTableEntry { ServiceName = null, ServiceProc = null },
        };

        if (!StartServiceCtrlDispatcher(table))
        {
            var err = Marshal.GetLastWin32Error();
            AgentLog.Error($"StartServiceCtrlDispatcher failed: {err}");
            return err;
        }

        return 0;
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx(_serviceName, _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        ReportStatus(ServiceStartPending, 3000);
        _cts = new CancellationTokenSource();
        _runTask = Task.Run(async () =>
        {
            try
            {
                await _runAsync!(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AgentLog.Error("runner failed", ex);
            }
        });

        ReportStatus(ServiceRunning, 0);
        try
        {
            _runTask.GetAwaiter().GetResult();
        }
        catch
        {
            // ignore
        }

        ReportStatus(ServiceStopped, 0);
    }

    private static uint Handler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case 1: // STOP
            case 5: // SHUTDOWN
                ReportStatus(ServiceStopPending, 5000);
                try
                {
                    _cts?.Cancel();
                }
                catch
                {
                    // ignore
                }

                return NoError;
            case 4: // INTERROGATE
                return NoError;
            default:
                return ErrorCallNotImplemented;
        }
    }

    private static void ReportStatus(uint state, uint waitHint)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = state,
            ControlsAccepted = state == ServiceRunning ? ServiceAcceptStop | ServiceAcceptShutdown : 0,
            Win32ExitCode = 0,
            ServiceSpecificExitCode = 0,
            CheckPoint = 0,
            WaitHint = waitHint,
        };
        SetServiceStatus(_statusHandle, ref status);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ServiceTableEntry
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ServiceName;

        public ServiceMainDelegate? ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainDelegate(uint argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint HandlerDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool StartServiceCtrlDispatcher([In] ServiceTableEntry[] serviceStartTable);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(string serviceName, HandlerDelegate handler, IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);
}
