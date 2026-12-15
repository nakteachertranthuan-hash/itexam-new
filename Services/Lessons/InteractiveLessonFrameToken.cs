using System;
using System.IO;
using System.Security.Cryptography;
using System.Web;
using System.Web.Security;

namespace itexam_v2.Services.Lessons
{
    internal sealed class InteractiveLessonFrameToken
    {
        private const string Purpose = "ITExam.InteractiveLessonFrame.v1";
        private const int PayloadBytes = 3 * sizeof(int) + sizeof(long);
        private const int MaxTokenLength = 256;
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
        private readonly Func<byte[], byte[]> _protect;
        private readonly Func<byte[], byte[]> _unprotect;

        internal InteractiveLessonFrameToken(Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
        {
            _protect = protect;
            _unprotect = unprotect;
        }

        internal static InteractiveLessonFrameToken Current { get; } = new InteractiveLessonFrameToken(
            payload => MachineKey.Protect(payload, Purpose), Unprotect);

        internal string Issue(int userId, int lessonId, int version, DateTime nowUtc)
        {
            using (var buffer = new MemoryStream(PayloadBytes))
            using (var payload = new BinaryWriter(buffer))
            {
                payload.Write(userId);
                payload.Write(lessonId);
                payload.Write(version);
                payload.Write(nowUtc.Add(Lifetime).Ticks);
                return HttpServerUtility.UrlTokenEncode(_protect(buffer.ToArray()));
            }
        }

        internal bool IsValid(string token, int userId, int lessonId, int version, DateTime nowUtc)
        {
            if (!IsUrlToken(token) || userId <= 0 || lessonId < 0 || version <= 0)
                return false;

            byte[] payload;
            try
            {
                var encoded = HttpServerUtility.UrlTokenDecode(token);
                if (encoded == null || encoded.Length == 0)
                    return false;
                payload = _unprotect(encoded);
            }
            catch (CryptographicException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }

            if (payload == null || payload.Length != PayloadBytes)
                return false;

            using (var reader = new BinaryReader(new MemoryStream(payload)))
            {
                if (reader.ReadInt32() != userId || reader.ReadInt32() != lessonId || reader.ReadInt32() != version)
                    return false;
                long expiry = reader.ReadInt64();
                return nowUtc.Ticks < expiry && expiry - nowUtc.Ticks <= Lifetime.Ticks;
            }
        }

        private static bool IsUrlToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > MaxTokenLength)
                return false;

            int end = token.Length - 1;
            if (token[end] < '0' || token[end] > '2')
                return false;

            for (int i = 0; i < end; i++)
            {
                char c = token[i];
                if (!(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') &&
                    !(c >= '0' && c <= '9') && c != '-' && c != '_')
                    return false;
            }
            return true;
        }

        private static byte[] Unprotect(byte[] payload)
        {
            try { return MachineKey.Unprotect(payload, Purpose); }
            // Mono can index a null or undersized result when decrypting invalid data.
            catch (NullReferenceException) { return null; }
            catch (IndexOutOfRangeException) { return null; }
        }
    }
}
