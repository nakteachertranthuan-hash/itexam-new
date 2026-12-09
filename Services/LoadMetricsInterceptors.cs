using System;
using System.Configuration;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Http;
using itexam_v2.Services.CloudStorage;

namespace itexam_v2.Services
{
    internal sealed class LoadMetricsTiming
    {
        internal readonly RequestMetrics Request;
        internal readonly long Start = Stopwatch.GetTimestamp();
        internal LoadMetricsTiming(RequestMetrics request) { Request = request; }
        internal double Ms => LoadMetrics.ElapsedMs(Start);
    }

    internal sealed class LoadMetricsCommands : DbCommandInterceptor
    {
        private const string Key = "ITExam.LoadMetrics.Command";

        private static void Start<T>(DbCommandInterceptionContext<T> context)
        {
            var request = LoadMetrics.Current;
            if (request != null) context.SetUserState(Key, new LoadMetricsTiming(request));
        }

        private static void End<T>(DbCommandInterceptionContext<T> context)
        {
            if (context.FindUserState(Key) is LoadMetricsTiming timing)
                timing.Request.Db(timing.Ms);
        }

        public override void NonQueryExecuting(DbCommand command, DbCommandInterceptionContext<int> context) => Start(context);
        public override void NonQueryExecuted(DbCommand command, DbCommandInterceptionContext<int> context) => End(context);
        public override void ScalarExecuting(DbCommand command, DbCommandInterceptionContext<object> context) => Start(context);
        public override void ScalarExecuted(DbCommand command, DbCommandInterceptionContext<object> context) => End(context);
        public override void ReaderExecuting(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => Start(context);
        public override void ReaderExecuted(DbCommand command, DbCommandInterceptionContext<DbDataReader> context) => End(context);
    }

    internal sealed class DriveHttpClientFactory : Google.Apis.Http.HttpClientFactory
    {
        private static readonly SemaphoreSlim Slots = CreateSlots();

        private static SemaphoreSlim CreateSlots()
        {
            int configured;
            var limit = int.TryParse(ConfigurationManager.AppSettings["GoogleDrive:MaxConcurrentRequests"], out configured) &&
                configured > 0 ? configured : 4;
            return new SemaphoreSlim(limit, limit);
        }

        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) =>
            Throttle(base.CreateHandler(args));

        internal static HttpMessageHandler Throttle(HttpMessageHandler inner) =>
            new ThrottledHandler(inner, Slots, TimeSpan.FromSeconds(1));

        internal sealed class ThrottledHandler : DelegatingHandler
        {
            private readonly SemaphoreSlim _slots;
            private readonly TimeSpan _waitTimeout;

            internal ThrottledHandler(HttpMessageHandler inner, SemaphoreSlim slots, TimeSpan waitTimeout) : base(inner)
            {
                _slots = slots;
                _waitTimeout = waitTimeout;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
            {
                if (!await _slots.WaitAsync(_waitTimeout, cancellationToken).ConfigureAwait(false))
                {
                    Trace.TraceWarning("Drive throttle: reason=slotTimeout; waitMs={0}", _waitTimeout.TotalMilliseconds);
                    throw new DriveBusyException();
                }
                var request = LoadMetrics.Current;
                long start = request == null ? 0 : Stopwatch.GetTimestamp();
                int status = 0;
                try
                {
                    var response = await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    if (!response.IsSuccessStatusCode &&
                        message.Properties.TryGetValue(DriveRetry.ObserveRetryAfterKey, out var callback) &&
                        callback is Action<RetryConditionHeaderValue> observe)
                        observe(response.Headers.RetryAfter);
                    return response;
                }
                finally
                {
                    _slots.Release();
                    request?.Drive(status, LoadMetrics.ElapsedMs(start));
                }
            }
        }
    }

    internal static class LoadMetricsDriveErrors
    {
        internal static Task<T> Observe<T>(Task<T> operation)
        {
            var request = LoadMetrics.Current;
            return request == null ? operation : ObserveCore(operation, request);
        }

        private static async Task<T> ObserveCore<T>(Task<T> operation, RequestMetrics request)
        {
            try { return await operation.ConfigureAwait(false); }
            catch (GoogleApiException ex)
            {
                request.DriveErrorReason(ex);
                throw;
            }
        }
    }
}
