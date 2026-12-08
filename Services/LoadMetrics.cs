using System;
using System.Collections.Generic;
using System.Configuration;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web;
using System.Web.Hosting;
using System.Web.Mvc;
using Google;
using Newtonsoft.Json;

namespace itexam_v2.Services
{
    internal static class LoadMetrics
    {
        internal static readonly bool Enabled = IsEnabled(ConfigurationManager.AppSettings["LoadMetrics:Enabled"]);
        private static readonly object Key = new object();
        internal static bool IsEnabled(string value) => bool.TryParse(value, out var enabled) && enabled;
        internal static RequestMetrics Current => Enabled ? HttpContext.Current?.Items[Key] as RequestMetrics : null;
        internal static void Begin(HttpContext context) => context.Items[Key] = new RequestMetrics();
        internal static void End(HttpContext context)
        {
            if (context.Items[Key] is RequestMetrics request)
                LoadMetricsLog.Enqueue(request.ToJson(context.Response.StatusCode));
        }

        internal static double ElapsedMs(long start) => (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;

        internal static IDisposable MeasureTransaction()
        {
            var request = Current;
            return request == null ? null : new TransactionScopeTiming(request);
        }

        private sealed class TransactionScopeTiming : IDisposable
        {
            private readonly LoadMetricsTiming _timing;
            internal TransactionScopeTiming(RequestMetrics request) { _timing = new LoadMetricsTiming(request); }
            public void Dispose() => _timing.Request.Transaction(_timing.Ms);
        }

        internal sealed class RouteFilter : IAuthorizationFilter
        {
            public void OnAuthorization(AuthorizationContext context)
            {
                var request = Current;
                if (request != null)
                {
                    var action = context.ActionDescriptor;
                    request.SetRoute(action.ControllerDescriptor.ControllerName, action.ActionName);
                }
            }
        }
    }

    internal sealed class RequestMetrics
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly object _gate = new object();
        private readonly Dictionary<string, int> _driveOutcomes = new Dictionary<string, int>();
        private readonly Dictionary<string, int> _driveErrorReasons = new Dictionary<string, int>();
        private string _route = "unmatched";
        private int _dbCount, _driveCount;
        private double _authMs, _dbMs, _transactionMaxMs, _driveMs;

        internal void SetRoute(string controller, string action)
        {
            lock (_gate)
                if (_route == "unmatched") _route = controller + "/" + action;
        }

        internal void Auth(double ms) { lock (_gate) _authMs += ms; }
        internal void Db(double ms) { lock (_gate) { _dbCount++; _dbMs += ms; } }
        internal void Transaction(double ms) { lock (_gate) _transactionMaxMs = Math.Max(_transactionMaxMs, ms); }

        internal void Drive(int status, double ms)
        {
            string outcome = status >= 100 && status <= 599 ? status.ToString(System.Globalization.CultureInfo.InvariantCulture) : "transport";
            lock (_gate)
            {
                _driveCount++;
                _driveMs += ms;
                Increment(_driveOutcomes, outcome);
            }
        }

        internal void DriveErrorReason(GoogleApiException exception)
        {
            var errors = exception.Error?.Errors;
            var quota = errors?.FirstOrDefault(e => e?.Reason == "rateLimitExceeded" || e?.Reason == "userRateLimitExceeded");
            DriveErrorReason(quota?.Reason ?? errors?.FirstOrDefault()?.Reason);
        }

        internal void DriveErrorReason(string reason)
        {
            switch (reason)
            {
                case "rateLimitExceeded":
                case "userRateLimitExceeded":
                case "backendError":
                case "quotaExceeded":
                    break;
                default: reason = "other"; break;
            }
            lock (_gate) Increment(_driveErrorReasons, reason);
        }

        private static void Increment(Dictionary<string, int> counts, string key)
        {
            counts.TryGetValue(key, out int count);
            counts[key] = count + 1;
        }

        internal string ToJson(int status)
        {
            lock (_gate)
                return JsonConvert.SerializeObject(new
                {
                    utc = DateTime.UtcNow, route = _route, status, totalMs = LoadMetrics.ElapsedMs(_start),
                    authMs = _authMs, dbCount = _dbCount, dbMs = _dbMs, transactionMaxMs = _transactionMaxMs,
                    driveCount = _driveCount, driveMs = _driveMs, driveStatuses = _driveOutcomes,
                    driveErrorReasons = _driveErrorReasons
                }, Formatting.None);
        }
    }

    internal static class LoadMetricsLog
    {
        private const long MaxBytes = 8 * 1024 * 1024;
        private const int History = 3;
        private const int QueueLimit = 4096;
        private static readonly object Gate = new object();
        private static readonly Queue<string> Pending = new Queue<string>();
        private static bool _writing;

        internal static void Enqueue(string line)
        {
            lock (Gate)
            {
                if (Pending.Count >= QueueLimit) return;
                Pending.Enqueue(line);
                if (_writing) return;
                _writing = true;
                try { HostingEnvironment.QueueBackgroundWorkItem(Drain); }
                catch (InvalidOperationException) { Pending.Clear(); _writing = false; }
            }
        }

        private static void Drain(CancellationToken stopping)
        {
            while (true)
            {
                string[] batch;
                lock (Gate)
                {
                    if (stopping.IsCancellationRequested) Pending.Clear();
                    if (Pending.Count == 0) { _writing = false; return; }
                    batch = Pending.ToArray();
                    Pending.Clear();
                }
                try
                {
                    string path = HostingEnvironment.MapPath("~/App_Data/itexam-load-metrics.jsonl");
                    if (path == null) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var log = new FileInfo(path);
                    if (log.Exists && log.Length >= MaxBytes)
                    {
                        File.Delete(path + "." + History);
                        for (int i = History - 1; i >= 1; i--)
                            if (File.Exists(path + "." + i)) File.Move(path + "." + i, path + "." + (i + 1));
                        File.Move(path, path + ".1");
                    }
                    File.AppendAllLines(path, batch);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                    ex is System.Security.SecurityException)
                {
                    Trace.TraceWarning("ITExam load metrics: could not write a batch.");
                }
            }
        }
    }
}
