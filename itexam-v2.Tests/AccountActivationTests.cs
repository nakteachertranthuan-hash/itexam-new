using System.Linq;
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
            Assert.That(user.PasswordHash, Does.StartWith("10000."));
            Assert.That(PasswordHasherHelper.VerifyPassword("123456", user.PasswordHash), Is.True);
        }

        [Test]
        public void LegacyActivationHashStillRejectsWrongCodeAndAcceptsCorrectCode()
        {
            var user = ImportedUser("ABCDE-23456");
            string legacyHash = PasswordHasherHelper.HashPassword("ABCDE23456");
            user.ActivationCodeHash = legacyHash;

            Assert.That(legacyHash, Does.StartWith("10000."));
            Assert.That(AccountActivation.TryActivate(user, "ABCDE-23457", "matkhau-rieng"), Is.False);
            Assert.That(user.ActivationCodeHash, Is.EqualTo(legacyHash));
            Assert.That(AccountActivation.TryActivate(user, " abcde-23456 ", "matkhau-rieng"), Is.True);
            Assert.That(user.ActivationCodeHash, Is.Null);
            Assert.That(user.PasswordHash, Does.StartWith("10000."));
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
