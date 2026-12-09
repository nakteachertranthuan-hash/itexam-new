using System;
using System.Configuration;
using System.Data.Common;
using System.Data.Entity.Infrastructure.Interception;
using System.Diagnostics;
using System.IO;
using System.Net;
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
                HttpResponseMessage response = null;
                bool ownsSlot = true;
                try
                {
                    response = await base.SendAsync(message, cancellationToken).ConfigureAwait(false);
                    status = (int)response.StatusCode;
                    if (!response.IsSuccessStatusCode &&
                        message.Properties.TryGetValue(DriveRetry.ObserveRetryAfterKey, out var callback) &&
                        callback is Action<RetryConditionHeaderValue> observe)
                        observe(response.Headers.RetryAfter);
                    if (response.Content != null && response.Content.Headers.ContentLength != 0)
                    {
                        response.Content = new SlotContent(response.Content, _slots, TimeSpan.FromMinutes(5));
                        ownsSlot = false;
                    }
                    return response;
                }
                catch
                {
                    response?.Dispose();
                    throw;
                }
                finally
                {
                    if (ownsSlot) _slots.Release();
                    request?.Drive(status, LoadMetrics.ElapsedMs(start));
                }
            }
        }

        internal sealed class SlotContent : HttpContent
        {
            private readonly HttpContent _inner;
            private readonly Timer _timeout;
            private SemaphoreSlim _slot;
            private int _disposed;

            internal SlotContent(HttpContent inner, SemaphoreSlim slot, TimeSpan timeout)
            {
                _inner = inner;
                _slot = slot;
                foreach (var header in inner.Headers)
                    Headers.TryAddWithoutValidation(header.Key, header.Value);
                _timeout = new Timer(_ => Dispose(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _timeout.Change(timeout, Timeout.InfiniteTimeSpan);
            }

            private void Release()
            {
                var slot = Interlocked.Exchange(ref _slot, null);
                if (slot == null) return;
                _timeout.Dispose();
                slot.Release();
            }

            protected override bool TryComputeLength(out long length)
            {
                var known = _inner.Headers.ContentLength;
                length = known.GetValueOrDefault();
                return known.HasValue;
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                try { await _inner.CopyToAsync(stream).ConfigureAwait(false); }
                finally { DisposeInner(); }
            }

            protected override async Task<Stream> CreateContentReadStreamAsync()
            {
                try { return new SlotStream(await _inner.ReadAsStreamAsync().ConfigureAwait(false), DisposeInner); }
                catch { DisposeInner(); throw; }
            }

            private void DisposeInner()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                try { _inner.Dispose(); }
                finally { Release(); }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) DisposeInner();
                base.Dispose(disposing);
            }
        }

        private sealed class SlotStream : Stream
        {
            private readonly Stream _inner;
            private readonly Action _complete;
            private bool _eof;

            internal SlotStream(Stream inner, Action complete)
            {
                _inner = inner;
                _complete = complete;
            }

            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                try
                {
                    if (_eof) return 0;
                    var read = _inner.Read(buffer, offset, count);
                    if (count > 0 && read == 0)
                    {
                        _eof = true;
                        _complete();
                    }
                    return read;
                }
                catch { _complete(); throw; }
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                try
                {
                    if (_eof) return 0;
                    var read = await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                    if (count > 0 && read == 0)
                    {
                        _eof = true;
                        _complete();
                    }
                    return read;
                }
                catch { _complete(); throw; }
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _complete();
                base.Dispose(disposing);
            }

            public override void Flush() => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
