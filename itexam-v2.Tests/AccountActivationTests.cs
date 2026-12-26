using System;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Entities;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class AccountActivationTests
    {
        [Test]
        public void GeneratedCodesAreUnambiguousAndDistinct()
        {
            var codes = Enumerable.Range(0, 200).Select(_ => AccountActivation.GenerateCode()).ToList();

            Assert.That(codes.Distinct().Count(), Is.EqualTo(codes.Count));
            Assert.That(codes, Has.All.Match(@"^[A-HJKMNP-Z2-9]{5}-[A-HJKMNP-Z2-9]{5}$"));
        }

        [Test]
        public void UnactivatedAccountIsBlockedEvenWithTheDefaultPassword()
        {
            var user = ImportedUser("ABCDE-23456");

            Assert.That(AccountActivation.RequiresActivation(user), Is.True);
            Assert.That(user.ActivationCodeHash, Does.StartWith("1000."));
            Assert.That(user.PasswordHash, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
            Assert.That(PasswordHasherHelper.VerifyPassword("123456", user.PasswordHash), Is.True);
        }

        [Test]
        public void LegacyActivationHashStillRejectsWrongCodeAndAcceptsCorrectCode()
        {
            var user = ImportedUser("ABCDE-23456");
            string legacyHash = PasswordHasherHelper.HashSecret("ABCDE23456", 10000);
            user.ActivationCodeHash = legacyHash;

            Assert.That(legacyHash, Does.StartWith("10000."));
            Assert.That(AccountActivation.TryActivate(user, "ABCDE-23457", "matkhau-rieng"), Is.False);
            Assert.That(user.ActivationCodeHash, Is.EqualTo(legacyHash));
            Assert.That(AccountActivation.TryActivate(user, " abcde-23456 ", "matkhau-rieng"), Is.True);
            Assert.That(user.ActivationCodeHash, Is.Null);
            Assert.That(user.PasswordHash, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
        }

        [Test]
        public void CorrectCodeSetsOwnPasswordAndCanOnlyBeUsedOnce()
        {
            var user = ImportedUser("ABCDE-23456");
            string stamp = user.SecurityStamp;

            Assert.That(AccountActivation.TryActivate(user, " abcde23456 ", "matkhau-rieng"), Is.True);
            Assert.That(AccountActivation.RequiresActivation(user), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("matkhau-rieng", user.PasswordHash), Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("123456", user.PasswordHash), Is.False);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo(stamp));

            Assert.That(AccountActivation.TryActivate(user, "ABCDE-23456", "chiem-quyen"), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("matkhau-rieng", user.PasswordHash), Is.True);
        }

        [TestCase("ABCDE-23457")]
        [TestCase("")]
        [TestCase("123456")]
        public void WrongCodeChangesNothing(string code)
        {
            var user = ImportedUser("ABCDE-23456");
            string hash = user.PasswordHash;

            Assert.That(AccountActivation.TryActivate(user, code, "matkhau-rieng"), Is.False);
            Assert.That(user.PasswordHash, Is.EqualTo(hash));
            Assert.That(AccountActivation.RequiresActivation(user), Is.True);
        }

        [Test]
        public void LockedOrOrdinaryAccountsCannotBeActivated()
        {
            var locked = ImportedUser("ABCDE-23456");
            locked.IsActive = false;
            Assert.That(AccountActivation.TryActivate(locked, "ABCDE-23456", "matkhau-rieng"), Is.False);

            var ordinary = new AppUser { IsActive = true, PasswordHash = PasswordHasherHelper.HashPassword("cu") };
            Assert.That(AccountActivation.TryActivate(ordinary, "ABCDE-23456", "matkhau-rieng"), Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("cu", ordinary.PasswordHash), Is.True);
        }

        [Test]
        public void PasswordPolicyUpgradesLegacyOnlyAfterCorrectProofAndKeepsOldReaderCompatible()
        {
            const string password = "synthetic-vietnamese-Đ-123";
            var legacy = PasswordHasherHelper.HashSecret(password, 10000);
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password + "wrong", legacy, out string rejected), Is.False);
            Assert.That(rejected, Is.Null);
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password, legacy, out string upgraded), Is.True);
            Assert.That(upgraded, Does.StartWith(PasswordHasherHelper.CurrentIterations + "."));
            Assert.That(upgraded, Is.Not.EqualTo(legacy));
            Assert.That(PasswordHasherHelper.VerifyForSignIn(password, upgraded, out string none), Is.True);
            Assert.That(none, Is.Null);
            // Exact wire format and KDF from the pre-upgrade reader. Rollback does
            // not require resetting passwords or restoring an older password DB.
            string[] fields = upgraded.Split('.');
            Assert.That(fields.Length, Is.EqualTo(3));
            using (var previousReader = new Rfc2898DeriveBytes(password, Convert.FromBase64String(fields[1]),
                int.Parse(fields[0]), HashAlgorithmName.SHA256))
                Assert.That(previousReader.GetBytes(32), Is.EqualTo(Convert.FromBase64String(fields[2])));
            Assert.That(PasswordHasherHelper.HashPassword(password), Is.Not.EqualTo(upgraded), "new random salt");
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("not-a-hash")]
        [TestCase("0.AAAAAAAA.AAAAAAAA")]
        [TestCase("2147483647.AAAAAAAA.AAAAAAAA")]
        [TestCase("10000.!.!")]
        public void InvalidPasswordRecordsFailClosed(string storedHash)
        {
            Assert.That(PasswordHasherHelper.VerifyPassword("synthetic-password", storedHash), Is.False);
        }

        [Test]
        public void PasswordPolicyMeasuresCurrentKdfCostOnThisRunner()
        {
            const string password = "synthetic-benchmark-password";
            var times = new long[3];
            for (int i = 0; i < times.Length; i++)
            {
                var start = Stopwatch.StartNew();
                string hash = PasswordHasherHelper.HashPassword(password);
                times[i] = start.ElapsedMilliseconds;
                Assert.That(PasswordHasherHelper.VerifyPassword(password, hash), Is.True);
            }
            Array.Sort(times);
            TestContext.Progress.WriteLine("PBKDF2-HMAC-SHA256 V2 600000 iterations, C# .NET Framework hasher ms: "
                + string.Join("/", times) + " median=" + times[1]);
        }

        [Test]
        public void WindowsPbkdf2NativeMatchesIndependentVectorsAndPreviousReader()
        {
            // Expected hexadecimal results are independent hashlib PBKDF2-HMAC-SHA256
            // vectors for synthetic inputs. Include Unicode and embedded NUL;
            // CNG must honor explicit byte length, not truncate at a terminator.
            var cases = new[]
            {
                new { Password = "password", Salt = "12345678", Iterations = 1,
                    Expected = "36b9c5860becd6d138551620750ab357746914cefc54d92fa8681daafd55a1cd" },
                new { Password = "password", Salt = "0123456789abcdef", Iterations = 1000,
                    Expected = "8514638175a45bc45eb1f22f04ff7d27f4f8be480498c455ff4b494ce8d1e7d2" },
                new { Password = "Páss🔐\0word", Salt = "synthetic-salt-01", Iterations = 10000,
                    Expected = "03fdde6a497dd6ce0785fd7e8ee0766e8f035cda0df9ddd5cccbb5d100902ec0" }
            };
            foreach (var vector in cases)
            {
                byte[] salt = Encoding.UTF8.GetBytes(vector.Salt);
                Assert.That(PasswordHasherHelper.TryDeriveWindowsKey(vector.Password, salt, vector.Iterations, out byte[] native),
                    Is.True, "standard Windows native provider must execute for this candidate test");
                try
                {
                    Assert.That(BitConverter.ToString(native).Replace("-", "").ToLowerInvariant(), Is.EqualTo(vector.Expected));
                    using (var bcl = new Rfc2898DeriveBytes(vector.Password, salt, vector.Iterations, HashAlgorithmName.SHA256))
                        Assert.That(native, Is.EqualTo(bcl.GetBytes(32)), "previous managed reader parity");
                }
                finally { Array.Clear(native, 0, native.Length); }
            }
        }

        [Test]
        public async Task WindowsPbkdf2MeasuresNativeConcurrentCostWithoutChangingWorkFactor()
        {
            const string password = "synthetic-concurrency-benchmark";
            foreach (int workers in new[] { 1, 4, 8, 16 })
            {
                var times = new long[workers];
                using (var process = Process.GetCurrentProcess())
                using (var start = new ManualResetEventSlim(false))
                {
                    Task[] jobs = Enumerable.Range(0, workers).Select(index => Task.Run(() =>
                    {
                        start.Wait();
                        var salt = new byte[16];
                        // Deterministic distinct synthetic input only; production
                        // HashPassword still uses the cryptographic random generator.
                        salt[0] = (byte)index;
                        var stopwatch = Stopwatch.StartNew();
                        bool native = PasswordHasherHelper.TryDeriveWindowsKey(password, salt,
                            PasswordHasherHelper.CurrentIterations, out byte[] key);
                        stopwatch.Stop();
                        Assert.That(native, Is.True, "must not silently benchmark the managed fallback");
                        Assert.That(key.Length, Is.EqualTo(32));
                        Array.Clear(key, 0, key.Length);
                        times[index] = stopwatch.ElapsedMilliseconds;
                    })).ToArray();
                    var cpuStart = process.TotalProcessorTime;
                    var overall = Stopwatch.StartNew();
                    start.Set();
                    await Task.WhenAll(jobs);
                    overall.Stop();
                    process.Refresh();
                    Array.Sort(times);
                    int p50 = Math.Max(0, (int)Math.Ceiling(times.Length * 0.50) - 1);
                    int p95 = Math.Max(0, (int)Math.Ceiling(times.Length * 0.95) - 1);
                    TestContext.Progress.WriteLine("Windows CNG PBKDF2 600000 iterations workers=" + workers +
                        " per-derive-p50-ms=" + times[p50] + " p95-ms=" + times[p95] +
                        " batch-wall-ms=" + overall.ElapsedMilliseconds +
                        " approximate-process-cpu-ms=" + (long)(process.TotalProcessorTime - cpuStart).TotalMilliseconds);
                }
            }
        }

        [Test]
        public void ManagedPasswordFallbackKeepsExactWorkAndLogsOnlyGenericHealthSignal()
        {
            const string input = "synthetic-fallback-DO-NOT-LOG";
            var salt = Encoding.UTF8.GetBytes("synthetic-salt-02");
            string trace;
            using (var writer = new StringWriter())
            using (var listener = new TextWriterTraceListener(writer))
            {
                Trace.Listeners.Add(listener);
                try
                {
                    using (var expected = new Rfc2898DeriveBytes(input, salt, 10000, HashAlgorithmName.SHA256))
                        Assert.That(PasswordHasherHelper.DeriveManagedKey(input, salt, 10000), Is.EqualTo(expected.GetBytes(32)));
                    using (var expected = new Rfc2898DeriveBytes(input, salt, 1000, HashAlgorithmName.SHA256))
                        Assert.That(PasswordHasherHelper.DeriveManagedKey(input, salt, 1000), Is.EqualTo(expected.GetBytes(32)));
                    listener.Flush();
                    trace = writer.ToString();
                }
                finally { Trace.Listeners.Remove(listener); }
            }
            Assert.That(trace, Does.Not.Contain(input));
            Assert.That(trace, Does.Not.Contain(Convert.ToBase64String(salt)));
            const string text = "Password KDF native provider unavailable; using managed provider at the same work factor.";
            Assert.That(trace.IndexOf(text, StringComparison.Ordinal), Is.GreaterThanOrEqualTo(0));
            Assert.That(trace.IndexOf(text, StringComparison.Ordinal), Is.EqualTo(trace.LastIndexOf(text, StringComparison.Ordinal)));
        }

        private static AppUser ImportedUser(string code)
        {
            return new AppUser
            {
                Username = "hs01",
                IsActive = true,
                PasswordHash = PasswordHasherHelper.HashPassword("123456"),
                ActivationCodeHash = AccountActivation.HashCode(code)
            };
        }
    }
}
