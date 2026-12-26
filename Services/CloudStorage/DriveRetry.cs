using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Download;
using Google.Apis.Requests;
using itexam_v2.Services.Practices;

namespace itexam_v2.Services.CloudStorage
{
    /// <summary>
    /// Thử lại các lệnh Drive khi Google báo quá tải (429, 403 rateLimitExceeded/userRateLimitExceeded) hoặc lỗi máy chủ (5xx).
    /// </summary>
    internal static class DriveRetry
    {
        internal const int MaxAttempts = 4;
        private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(4);
        internal static Func<TimeSpan, Task> Delay = d => Task.Delay(d);
        private static readonly Random Jitter = new Random();
        // Tests may supply deterministic jitter, as with Delay; production still uses the locked RNG.
        internal static Func<int> NextJitterMilliseconds = () =>
        {
            lock (Jitter) return Jitter.Next(250);
        };

        internal const string ObserveRetryAfterKey = "ItExam.Drive.ObserveRetryAfter";

        internal static Task<T> RunAsync<T>(Func<Task<T>> action) =>
            RunAsync(action, null, true, () => null);

        internal static Task<T> RunUploadAsync<T>(string operation, Func<Task<T>> action) =>
            RunAsync(action, operation, false, () => null);

        internal static Task<MemoryStream> DownloadAsync(string operation, IMediaDownloader downloader,
            Func<Stream, CancellationToken, Task<IDownloadProgress>> download, string error, CancellationToken cancellationToken) =>
            DownloadAsync(operation, downloader, download, error, cancellationToken, () => new MemoryStream());

        internal static async Task<T> DownloadAsync<T>(string operation, IMediaDownloader downloader,
            Func<Stream, CancellationToken, Task<IDownloadProgress>> download, string error, CancellationToken cancellationToken,
            Func<T> openBuffer) where T : Stream
        {
            using (var linked = DriveMutationLease.Link(cancellationToken))
            {
                return await DownloadCoreAsync(operation, downloader, download, error,
                    linked?.Token ?? cancellationToken, openBuffer);
            }
        }

        private static async Task<T> DownloadCoreAsync<T>(string operation, IMediaDownloader downloader,
            Func<Stream, CancellationToken, Task<IDownloadProgress>> download, string error, CancellationToken cancellationToken,
            Func<T> openBuffer) where T : Stream
        {
            TimeSpan? retryAfter = null;
            var media = downloader as MediaDownloader;
            var previous = media?.ModifyRequest;
            if (media != null) media.ModifyRequest = ObserveRetryAfter(previous, header => retryAfter = header);
            try
            {
                return await RunAsync(async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    retryAfter = null;
                    var buffer = openBuffer();
                    try
                    {
                        var progress = await download(buffer, cancellationToken);
                        if (progress.Status != DownloadStatus.Completed)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (progress.Exception is GoogleApiException google && IsTransient(google)) throw google;
                            throw new IOException(error, progress.Exception);
                        }
                        buffer.Position = 0;
                        return buffer;
                    }
                    catch
                    {
                        buffer.Dispose();
                        throw;
                    }
                }, operation, true, () => retryAfter, cancellationToken);
            }
            catch (GoogleApiException ex)
            {
                throw new IOException(error, ex);
            }
            finally { if (media != null) media.ModifyRequest = previous; }
        }

        private static Action<HttpRequestMessage> ObserveRetryAfter(Action<HttpRequestMessage> previous,
            Action<TimeSpan?> capture) => message =>
        {
            previous?.Invoke(message);
            message.Properties[ObserveRetryAfterKey] = (Action<RetryConditionHeaderValue>)(header =>
                capture(RetryAfterDelay(header, DateTimeOffset.UtcNow)));
        };

        internal static async Task<T> ExecuteAsync<T>(ClientServiceRequest<T> request, string operation, bool read = false,
            CancellationToken cancellationToken = default, bool writerGrant = false, bool readerPublication = false)
        {
            using (var linked = DriveMutationLease.Link(cancellationToken))
            {
                return await ExecuteCoreAsync(request, operation, read, linked?.Token ?? cancellationToken, writerGrant, readerPublication);
            }
        }

        private static async Task<T> ExecuteCoreAsync<T>(ClientServiceRequest<T> request, string operation, bool read,
            CancellationToken cancellationToken, bool writerGrant, bool readerPublication)
        {
            TimeSpan? retryAfter = null;
            var previous = request.ModifyRequest;
            request.ModifyRequest = ObserveRetryAfter(previous, header => retryAfter = header);
            try
            {
                return await RunAsync(() =>
                {
                    retryAfter = null;
                    return request.ExecuteAsync(cancellationToken);
                }, operation, read, () => retryAfter, cancellationToken, writerGrant, readerPublication);
            }
            finally { request.ModifyRequest = previous; }
        }

        internal static TimeSpan? RetryAfterDelay(RetryConditionHeaderValue header, DateTimeOffset now) =>
            header?.Delta ?? (header?.Date - now);

        private static async Task<T> RunAsync<T>(Func<Task<T>> action, string operation, bool read, Func<TimeSpan?> retryAfter,
            CancellationToken cancellationToken = default(CancellationToken), bool writerGrant = false, bool readerPublication = false)
        {
            TimeSpan waited = TimeSpan.Zero;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await DriveMutationLease.CheckAsync(!read, cancellationToken);
                    if (writerGrant) await PracticeWriterGrantWindow.CheckAsync(cancellationToken);
                    if (readerPublication) await PracticeClosurePublicationWindow.CheckAsync(cancellationToken);
                    var result = await action();
                    // A successful HTTP response after SQL lease loss is not an authorized ACK.
                    // Renew/recheck immediately after mutations; the successor reconciles remote state.
                    try { await DriveMutationLease.CheckAsync(!read, cancellationToken); }
                    catch
                    {
                        if (result is IDisposable disposable) disposable.Dispose();
                        throw;
                    }
                    return result;
                }
                catch (GoogleApiException ex) when (QuotaReason(ex) != null || (read && IsServerError(ex)))
                {
                    string quotaReason = QuotaReason(ex);
                    int jitter = NextJitterMilliseconds();
                    var delay = TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1)) + jitter);
                    var requested = retryAfter();
                    if (requested.HasValue && requested.Value > delay) delay = requested.Value;
                    bool retry = attempt < MaxAttempts && delay <= WaitBudget - waited;
                    if (operation != null)
                    {
                        Trace.TraceWarning("Drive retry: operation={0}; reason={1}; attempt={2}; waitMs={3}; exhausted={4}",
                            operation, quotaReason ?? "serverError", attempt, retry ? delay.TotalMilliseconds : 0, !retry);
                    }
                    if (!retry)
                    {
                        if (operation != null && quotaReason != null)
                        {
                            LoadMetrics.Current?.DriveErrorReason(ex);
                            throw new DriveBusyException(ex);
                        }
                        throw;
                    }
                    LoadMetrics.Current?.DriveErrorReason(ex);
                    waited += delay;
                    var pause = Delay(delay);
                    if (cancellationToken.CanBeCanceled && !pause.IsCompleted)
                    {
                        var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        using (cancellationToken.Register(() => canceled.TrySetResult(true)))
                            await Task.WhenAny(pause, canceled.Task);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    await pause;
                }
            }
        }

        internal static bool IsTransient(Exception ex)
        {
            return ex is GoogleApiException google && (QuotaReason(google) != null || IsServerError(google));
        }

        internal static bool IsQuotaError(GoogleApiException ex) => QuotaReason(ex) != null;

        private static bool IsServerError(GoogleApiException ex) =>
            (int)ex.HttpStatusCode >= 500 && (int)ex.HttpStatusCode < 600;

        private static string QuotaReason(GoogleApiException ex) =>
            (int)ex.HttpStatusCode == 429 ? "429" :
            ex.HttpStatusCode == HttpStatusCode.Forbidden
                ? ex.Error?.Errors?.FirstOrDefault(e => e?.Reason == "rateLimitExceeded" || e?.Reason == "userRateLimitExceeded")?.Reason
                : null;
    }

    /// <summary>
    /// Only worker execution carries this async-flow-local fence. A SQL lease is checked before
    /// and after each Drive mutation; losing the lease cancels subsequent requests and prevents
    /// stale SQL completion. An already in-flight remote mutation may still have taken effect,
    /// so successor jobs must reconcile by request key/ACL rather than blindly repeat it.
    /// </summary>
    internal sealed class DriveMutationLease : IDisposable
    {
        private static readonly AsyncLocal<DriveMutationLease> Ambient = new AsyncLocal<DriveMutationLease>();
        private readonly DriveMutationLease _previous;
        private readonly Func<CancellationToken, Task<bool>> _renew;
        private readonly CancellationToken _token;

        internal DriveMutationLease(Func<CancellationToken, Task<bool>> renew, CancellationToken token)
        {
            _previous = Ambient.Value;
            _renew = renew ?? throw new ArgumentNullException(nameof(renew));
            _token = token;
            Ambient.Value = this;
        }

        internal static CancellationTokenSource Link(CancellationToken token)
        {
            var lease = Ambient.Value;
            return lease == null ? null : CancellationTokenSource.CreateLinkedTokenSource(token, lease._token);
        }

        internal static async Task CheckAsync(bool mutation, CancellationToken token)
        {
            var lease = Ambient.Value;
            if (lease == null) return;
            token.ThrowIfCancellationRequested();
            lease._token.ThrowIfCancellationRequested();
            if (mutation && !await lease._renew(token))
                throw new DriveMutationLeaseLostException();
            lease._token.ThrowIfCancellationRequested();
        }

        public void Dispose() { Ambient.Value = _previous; }
    }

    internal sealed class DriveMutationLeaseLostException : OperationCanceledException { }

    internal sealed class DriveBusyException : IOException
    {
        internal const string UserMessage = "Hệ thống Google đang bận, vui lòng thử lại sau ít giây";

        internal DriveBusyException(Exception inner = null) : base(UserMessage, inner) { }

        internal static bool IsBusy(Exception exception) =>
            exception is DriveBusyException ||
            (exception is GoogleApiException google && DriveRetry.IsQuotaError(google)) ||
            (exception?.InnerException != null && IsBusy(exception.InnerException));
    }
}
