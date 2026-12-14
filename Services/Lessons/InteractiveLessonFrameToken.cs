using System;
using System.Configuration;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using System.Web.Configuration;

namespace itexam_v2.Services.Lessons
{
    internal sealed class InteractiveLessonFrameToken
    {
        private const int TimestampBytes = sizeof(long);
        private const int SignatureBytes = 32;
        private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
        private static readonly Lazy<InteractiveLessonFrameToken> Configured = new Lazy<InteractiveLessonFrameToken>(FromConfiguration);
        private readonly byte[] _key;

        internal InteractiveLessonFrameToken(byte[] validationKey)
        {
            using (var hmac = new HMACSHA256(validationKey))
                _key = hmac.ComputeHash(Encoding.UTF8.GetBytes("ITExam.InteractiveLessonFrame.v1"));
        }

        internal static InteractiveLessonFrameToken Current => Configured.Value;

        internal string Issue(int userId, int lessonId, int version, DateTime nowUtc)
        {
            long expiry = nowUtc.Add(Lifetime).Ticks;
            var token = new byte[TimestampBytes + SignatureBytes];
            Buffer.BlockCopy(BitConverter.GetBytes(expiry), 0, token, 0, TimestampBytes);
            Buffer.BlockCopy(Sign(userId, lessonId, version, expiry), 0, token, TimestampBytes, SignatureBytes);
            return HttpServerUtility.UrlTokenEncode(token);
        }

        internal bool IsValid(string token, int userId, int lessonId, int version, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 64 || userId <= 0 || lessonId < 0 || version <= 0)
                return false;

            byte[] data;
            try { data = HttpServerUtility.UrlTokenDecode(token); }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }

            if (data == null || data.Length != TimestampBytes + SignatureBytes)
                return false;

            long expiry = BitConverter.ToInt64(data, 0);
            var signature = Sign(userId, lessonId, version, expiry);
            int mismatch = 0;
            for (int i = 0; i < SignatureBytes; i++)
                mismatch |= data[TimestampBytes + i] ^ signature[i];
            return mismatch == 0 && nowUtc.Ticks < expiry && expiry - nowUtc.Ticks <= Lifetime.Ticks;
        }

        private byte[] Sign(int userId, int lessonId, int version, long expiry)
        {
            using (var buffer = new MemoryStream())
            using (var payload = new BinaryWriter(buffer))
            using (var hmac = new HMACSHA256(_key))
            {
                payload.Write(userId);
                payload.Write(lessonId);
                payload.Write(version);
                payload.Write(expiry);
                return hmac.ComputeHash(buffer.ToArray());
            }
        }

        private static InteractiveLessonFrameToken FromConfiguration()
        {
            var section = (MachineKeySection)WebConfigurationManager.GetSection("system.web/machineKey");
            string validationKey = section?.ValidationKey;
            if (validationKey == null || validationKey.Length < 64 || validationKey.Length % 2 != 0 ||
                !validationKey.All(Uri.IsHexDigit))
                throw new ConfigurationErrorsException("Interactive lesson frames require an explicit machineKey validation key.");

            var bytes = new byte[validationKey.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = byte.Parse(validationKey.Substring(2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return new InteractiveLessonFrameToken(bytes);
        }
    }
}
