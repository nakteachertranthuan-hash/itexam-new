using System;
using System.IO;
using itexam_v2.Helpers;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class WorkspaceStyleTests
    {
        private string path;

        [SetUp]
        public void SetUp() { path = Path.Combine(Path.GetTempPath(), "itexam-theme-" + Guid.NewGuid() + ".xml"); }

        [TearDown]
        public void TearDown() { if (File.Exists(path)) File.Delete(path); }

        [TestCase("midnight", "midnight")]
        [TestCase(" MIDNIGHT ", "midnight")]
        [TestCase("classic", "classic")]
        [TestCase("", "classic")]
        [TestCase("unknown-style", "classic")]
        [TestCase("../../App_Data/SA.json", "classic")]
        public void OnlyKnownStylesAreSelected(string value, string expected)
        {
            File.WriteAllText(path, "<cau_hinh><phong_cach>" + value + "</phong_cach></cau_hinh>");
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(expected));
        }

        [TestCase("")]
        [TestCase("<cau_hinh>")]
        [TestCase("<cau_hinh />")]
        [TestCase("<other><phong_cach>midnight</phong_cach></other>")]
        [TestCase("<!DOCTYPE cau_hinh [<!ENTITY style 'midnight'>]><cau_hinh><phong_cach>&style;</phong_cach></cau_hinh>")]
        public void InvalidOrEntityBasedConfigurationFallsBack(string xml)
        {
            File.WriteAllText(path, xml);
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(WorkspaceStyle.Classic));
        }

        [Test]
        public void MissingConfigDoesNotBreakPage()
        {
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(WorkspaceStyle.Classic));
            Assert.That(WorkspaceStyle.Read(null), Is.EqualTo(WorkspaceStyle.Classic));
        }

        [Test]
        public void EditingConfigAppliesOnTheNextRead()
        {
            File.WriteAllText(path, "<cau_hinh><phong_cach>midnight</phong_cach></cau_hinh>");
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(WorkspaceStyle.Midnight));
            File.WriteAllText(path, "<cau_hinh><phong_cach>classic</phong_cach></cau_hinh>");
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(WorkspaceStyle.Classic));
        }

        [Test]
        public void OversizedConfigurationFallsBack()
        {
            File.WriteAllText(path, "<cau_hinh>" + new string(' ', 17000) + "</cau_hinh>");
            Assert.That(WorkspaceStyle.Read(path), Is.EqualTo(WorkspaceStyle.Classic));
        }
    }
}
