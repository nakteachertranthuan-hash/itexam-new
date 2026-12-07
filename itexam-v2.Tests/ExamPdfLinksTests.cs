using itexam_v2.Services.Dashboard;
using NUnit.Framework;
using System.Linq;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class ExamPdfLinksTests
    {
        [Test]
        public void Build_NumbersPdfQuestionsLikeTheResultPage()
        {
            var answers = new[] { (7, 30, 103), (7, 10, 101), (7, 20, 102) };
            var pdfs = new[] { (7, 103, true), (7, 101, true) };

            var links = ExamPdfLinks.Build(answers, pdfs)[7];

            Assert.That(links.Select(l => (l.QuestionId, l.DisplayOrder)),
                Is.EqualTo(new[] { (101, 1), (103, 3) }));
        }

        [Test]
        public void ReadOnlyHistoryShowsPdfSnapshotsButNotDriveOriginalLinks()
        {
            var answers = new[] { (9, 1, 201), (9, 2, 202) };
            var artifacts = new[] { (9, 201, true, true, false), (9, 202, true, true, true) };

            var links = ExamPdfLinks.Build(answers, artifacts, allowOriginalDrive: false)[9];

            Assert.That(links.Select(l => (l.QuestionId, l.DisplayOrder, l.Available, l.HasOriginalDrive, l.HasPdfSnapshot)),
                Is.EqualTo(new[] { (202, 2, true, false, true) }));
        }

        [Test]
        public void Build_KeepsAttemptsSeparateAndSkipsAttemptsWithoutPdf()
        {
            var answers = new[] { (1, 1, 50), (1, 2, 51), (2, 3, 51), (2, 4, 50), (3, 5, 50) };
            var pdfs = new[] { (1, 51, true), (2, 51, true) };

            var links = ExamPdfLinks.Build(answers, pdfs);

            Assert.That(links.Keys, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(links[1].Single().DisplayOrder, Is.EqualTo(2));
            Assert.That(links[2].Single().DisplayOrder, Is.EqualTo(1));
        }

        [Test]
        public void Build_MarksQuestionsWithoutAVerifiedSnapshotUnavailable()
        {
            var answers = new[] { (5, 1, 70), (5, 2, 71) };
            var artifacts = new[] { (5, 70, false), (5, 71, true) };

            var links = ExamPdfLinks.Build(answers, artifacts)[5];

            Assert.That(links.Select(l => (l.QuestionId, l.Available)),
                Is.EqualTo(new[] { (70, false), (71, true) }));
        }

        [Test]
        public void Build_IgnoresPdfForQuestionNotInTheAttempt()
        {
            var links = ExamPdfLinks.Build(new[] { (4, 1, 60) }, new[] { (4, 99, true) });

            Assert.That(links, Is.Empty);
        }

        [Test]
        public void Build_DistinguishesOriginalDriveAndHistoricalPdfSnapshots()
        {
            var answers = new[] { (9, 1, 201), (9, 2, 202), (9, 3, 203), (9, 4, 204) };
            var artifacts = new[]
            {
                (9, 201, true, true, false),   // New locked private Drive file without PDF
                (9, 202, true, false, true),   // Historical PDF snapshot without private Drive file
                (9, 203, true, true, true),    // Both private Drive file and PDF snapshot
                (9, 204, false, false, false)  // Unverified/pending
            };

            var links = ExamPdfLinks.Build(answers, artifacts)[9];

            Assert.That(links.Select(l => (l.QuestionId, l.DisplayOrder, l.Available, l.HasOriginalDrive, l.HasPdfSnapshot)),
                Is.EqualTo(new[]
                {
                    (201, 1, true, true, false),
                    (202, 2, true, false, true),
                    (203, 3, true, true, true),
                    (204, 4, false, false, false)
                }));
        }
    }
}
