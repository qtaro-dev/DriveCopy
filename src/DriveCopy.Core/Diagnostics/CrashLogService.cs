using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using DriveCopy.Core.Security;

namespace DriveCopy.Core.Diagnostics;

public sealed record CrashExecutionContext(string? Stage, string? JobId);

public sealed class CrashLogService
{
    private readonly Lock _sync = new();
    private readonly string _logsDirectory;
    private readonly Assembly _appAssembly;
    private Func<CrashExecutionContext?>? _contextProvider;
    private int _sequence;

    public CrashLogService(string? logsDirectory = null, Assembly? appAssembly = null)
    {
        if (!string.IsNullOrWhiteSpace(logsDirectory))
        {
            _logsDirectory = Path.GetFullPath(logsDirectory);
        }
        else
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _logsDirectory = Path.Combine(localAppData, "DriveCopy", "logs");
        }

        _appAssembly = appAssembly ?? Assembly.GetEntryAssembly() ?? typeof(CrashLogService).Assembly;
    }

    public string LogsDirectory => _logsDirectory;

    public void SetContextProvider(Func<CrashExecutionContext?>? contextProvider)
    {
        lock (_sync)
        {
            _contextProvider = contextProvider;
        }
    }

    public string? WriteCrashLog(
        string source,
        Exception exception,
        bool isTerminating,
        Thread? faultingThread = null,
        bool? isUiThread = null,
        string? stageOverride = null,
        string? jobIdOverride = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        try
        {
            var nowLocal = DateTimeOffset.Now;
            var nowUtc = nowLocal.ToUniversalTime();
            var thread = faultingThread ?? Thread.CurrentThread;

            CrashExecutionContext? ctx = null;
            Func<CrashExecutionContext?>? provider;
            lock (_sync)
            {
                provider = _contextProvider;
            }

            if (provider is not null)
            {
                try { ctx = provider(); } catch { }
            }

            var stage = stageOverride ?? ctx?.Stage;
            var jobId = jobIdOverride ?? ctx?.JobId;
            var version = ResolveVersion(_appAssembly);

            var sb = new StringBuilder();
            sb.AppendLine("=== DriveCopy Crash Report ===");
            sb.AppendLine($"LocalTime: {nowLocal:yyyy-MM-dd HH:mm:ss.fff zzz}");
            sb.AppendLine($"UtcTime: {nowUtc:yyyy-MM-dd HH:mm:ss.fff}Z");
            sb.AppendLine($"AppVersion: {version}");
            sb.AppendLine($"OS: {RuntimeInformation.OSDescription.Trim()}");
            sb.AppendLine($"Runtime: {RuntimeInformation.FrameworkDescription}");
            sb.AppendLine($"Architecture: {RuntimeInformation.ProcessArchitecture}");
            sb.AppendLine($"Source: {SecretRedactor.Redact(source)}");
            sb.AppendLine($"IsTerminating: {isTerminating}");
            sb.AppendLine($"Thread: Id={thread.ManagedThreadId}, Name={SecretRedactor.Redact(thread.Name) ?? "<unnamed>"}, IsThreadPool={thread.IsThreadPoolThread}, IsBackground={thread.IsBackground}, Apartment={GetApartmentSafe(thread)}, IsUiThread={isUiThread?.ToString() ?? "Unknown"}");
            sb.AppendLine($"Stage: {SecretRedactor.Redact(stage) ?? "<none>"}");
            sb.AppendLine($"JobId: {SecretRedactor.Redact(jobId) ?? "<none>"}");
            sb.AppendLine();
            AppendExceptionRecursive(sb, exception, depth: 0);

            var content = SecretRedactor.Redact(sb.ToString());

            lock (_sync)
            {
                Directory.CreateDirectory(_logsDirectory);
                var pid = Environment.ProcessId;
                var fileName = $"crash-{nowLocal:yyyyMMdd-HHmmss-fff}-{pid}.log";
                var path = Path.Combine(_logsDirectory, fileName);
                if (File.Exists(path))
                {
                    var seq = Interlocked.Increment(ref _sequence);
                    path = Path.Combine(_logsDirectory, $"crash-{nowLocal:yyyyMMdd-HHmmss-fff}-{pid}-{seq}.log");
                }

                File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return path;
            }
        }
        catch
        {
            // Never throw a secondary crash while recording a crash log
            return null;
        }
    }

    private static void AppendExceptionRecursive(StringBuilder sb, Exception ex, int depth)
    {
        var indent = depth == 0 ? string.Empty : new string(' ', depth * 2);
        var label = depth == 0 ? "Exception" : $"InnerException[{depth}]";

        sb.AppendLine($"{indent}--- {label} ---");
        sb.AppendLine($"{indent}Type: {ex.GetType().FullName}");
        sb.AppendLine($"{indent}HResult: 0x{ex.HResult:X8}");
        sb.AppendLine($"{indent}Message: {SecretRedactor.Redact(ex.Message)}");
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            sb.AppendLine($"{indent}StackTrace:");
            foreach (var line in ex.StackTrace.Split('\n'))
            {
                sb.AppendLine($"{indent}  {SecretRedactor.Redact(line.TrimEnd('\r'))}");
            }
        }

        if (ex is AggregateException agg && agg.InnerExceptions.Count > 0)
        {
            for (var i = 0; i < agg.InnerExceptions.Count; i++)
            {
                AppendExceptionRecursive(sb, agg.InnerExceptions[i], depth + 1);
            }
        }
        else if (ex.InnerException is not null)
        {
            AppendExceptionRecursive(sb, ex.InnerException, depth + 1);
        }
    }

    private static string ResolveVersion(Assembly assembly)
    {
        var infoVer = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+', StringComparison.Ordinal);
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        return assembly.GetName().Version?.ToString(3) ?? "unknown";
    }

    private static string GetApartmentSafe(Thread thread)
    {
        try
        {
            return thread.GetApartmentState().ToString();
        }
        catch
        {
            return "Unknown";
        }
    }
}
