using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Http;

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

    internal sealed class LoadMetricsDriveFactory : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) =>
            new MeteredHandler(base.CreateHandler(args));

        internal sealed class MeteredHandler : DelegatingHandler
        {
            internal MeteredHandler(HttpMessageHandler inner) : base(inner) { }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
            {
                var request = LoadMetrics.Current;
                if (request == null) return await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
                long start = Stopwatch.GetTimestamp();
                int status = 0;
                try
                {
                    var response = await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    return response;
                }
                finally { request.Drive(status, LoadMetrics.ElapsedMs(start)); }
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
