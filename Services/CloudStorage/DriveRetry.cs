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
            CancellationToken cancellationToken = default)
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
                }, operation, read, () => retryAfter, cancellationToken);
            }
            finally { request.ModifyRequest = previous; }
        }

        internal static TimeSpan? RetryAfterDelay(RetryConditionHeaderValue header, DateTimeOffset now) =>
            header?.Delta ?? (header?.Date - now);

        private static async Task<T> RunAsync<T>(Func<Task<T>> action, string operation, bool read, Func<TimeSpan?> retryAfter,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            TimeSpan waited = TimeSpan.Zero;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await action();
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
