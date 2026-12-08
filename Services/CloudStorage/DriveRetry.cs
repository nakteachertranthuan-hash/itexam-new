using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Google;

namespace itexam_v2.Services.CloudStorage
{
    /// <summary>
    /// Thử lại các lệnh Drive khi Google báo quá tải (429, 403 rateLimitExceeded/userRateLimitExceeded) hoặc lỗi máy chủ (5xx).
    /// </summary>
    internal static class DriveRetry
    {
        internal const int MaxAttempts = 4;
        internal static Func<TimeSpan, Task> Delay = d => Task.Delay(d);
        private static readonly Random Jitter = new Random();

        internal static async Task<T> RunAsync<T>(Func<Task<T>> action)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await action();
                }
                catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex))
                {
                    LoadMetrics.Current?.DriveErrorReason((GoogleApiException)ex);
                    int jitter;
                    lock (Jitter) jitter = Jitter.Next(250);
                    await Delay(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1)) + jitter));
                }
            }
        }

        internal static bool IsTransient(Exception ex)
        {
            var google = ex as GoogleApiException;
            if (google == null) return false;
            int status = (int)google.HttpStatusCode;
            if (status == 429 || status >= 500) return true;
            if (google.HttpStatusCode != HttpStatusCode.Forbidden || google.Error?.Errors == null) return false;
            return google.Error.Errors.Any(e => e.Reason == "rateLimitExceeded" || e.Reason == "userRateLimitExceeded");
        }
    }
}
