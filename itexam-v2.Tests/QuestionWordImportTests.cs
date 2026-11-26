using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Web.Mvc;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using itexam_v2.Common.Enums;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Models.QuestionPayloads;
using itexam_v2.Services.Questions;
using Newtonsoft.Json;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class QuestionWordImportTests
    {
        [Test]
        public void TemplateRoundTripParsesAllSupportedTypesWithoutErrors()
        {
            byte[] bytes = QuestionWordImport.BuildTemplate();
            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.AllOrNothing);

            Assert.That(parsed.IsSuccess, Is.True, parsed.Message);
            Assert.That(parsed.Data.Count, Is.EqualTo(7));
            Assert.That(parsed.Data.All(q => q.IsValid), Is.True,
                string.Join(" | ", parsed.Data.SelectMany(q => q.Errors)));

            Assert.That(parsed.Data.Select(q => q.QuestionType), Is.EqualTo(new QuestionType?[]
            {
                QuestionType.SingleChoice,
                QuestionType.SingleChoice,
                QuestionType.MultipleChoice,
                QuestionType.TrueFalseCluster,
                QuestionType.FillInBlankDragDrop,
                QuestionType.Matching,
                QuestionType.Ordering
            }));

            // First question has explanation and bold answer B
            var q1 = parsed.Data[0];
            Assert.That(q1.ExplanationHtml, Does.Contain("Bàn phím"));
            var q1Ans = JsonConvert.DeserializeObject<SingleChoiceAnswerPayload>(q1.AnswerKeyJson);
            Assert.That(q1Ans.SelectedId, Is.EqualTo("B"));

            // Second question has {Q1:NB} override and yellow highlight answer C
            var q2 = parsed.Data[1];
            Assert.That(q2.Difficulty, Is.EqualTo(QuestionDifficulty.Easy));
            var q2Ans = JsonConvert.DeserializeObject<SingleChoiceAnswerPayload>(q2.AnswerKeyJson);
            Assert.That(q2Ans.SelectedId, Is.EqualTo("C"));
        }

        [Test]
        public void SingleChoiceDetectsBoldAndYellowShadingAndIgnoresBoldPrefixOnly()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q1} Thiết bị nào là bộ nhớ tạm?");
                // Only "A." is bold, content is regular -> must NOT be counted as correct
                AddRunsPara(body, ("A. ", true, false, null), ("Ổ cứng HDD", false, false, null));
                // Content has yellow shading -> MUST be counted as correct
                AddRunsPara(body, ("B. ", false, false, null), ("RAM", false, false, "FFF2CC"));
                // Only one word inside option is bold -> must NOT be counted as correct
                AddRunsPara(body, ("C. Không phải ", false, false, null), ("RAM", true, false, null));
                AddPara(body, "D. USB");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.AllOrNothing);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data.Count, Is.EqualTo(1));
            Assert.That(parsed.Data[0].IsValid, Is.True, string.Join("; ", parsed.Data[0].Errors));
            var ans = JsonConvert.DeserializeObject<SingleChoiceAnswerPayload>(parsed.Data[0].AnswerKeyJson);
            Assert.That(ans.SelectedId, Is.EqualTo("B"));
        }

        [Test]
        public void SingleChoiceReportsErrorsWhenZeroOrMultipleAnswersMarkedAndNeverGuesses()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q1} Câu thiếu đáp án?");
                AddPara(body, "A. Một");
                AddPara(body, "B. Hai");
                AddPara(body, "C. Ba");
                AddPara(body, "D. Bốn");

                AddPara(body, "{Q1} Câu đánh dấu 2 đáp án?");
                AddPara(body, "A. Một", bold: true);
                AddPara(body, "B. Hai", yellowHighlight: true);
                AddPara(body, "C. Ba");
                AddPara(body, "D. Bốn");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.AllOrNothing);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data.Count, Is.EqualTo(2));
            Assert.That(parsed.Data[0].IsValid, Is.False);
            Assert.That(parsed.Data[0].Errors[0], Does.Contain("chưa đánh dấu đáp án đúng"));
            Assert.That(parsed.Data[1].IsValid, Is.False);
            Assert.That(parsed.Data[1].Errors[0], Does.Contain("chỉ được có 1 đáp án đúng"));
        }

        [Test]
        public void MultipleChoiceRequiresAtLeastTwoMarkedAnswers()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q2} Chọn các thiết bị ra:");
                AddPara(body, "A. Màn hình", bold: true);
                AddPara(body, "B. Loa", yellowHighlight: true);
                AddPara(body, "C. Bàn phím");
                AddPara(body, "D. Chuột");

                AddPara(body, "{Q2} Câu nhiều lựa chọn nhưng chỉ có 1 đáp án:");
                AddPara(body, "A. Một", bold: true);
                AddPara(body, "B. Hai");
                AddPara(body, "C. Ba");
                AddPara(body, "D. Bốn");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialEqual);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.True);
            var ans = JsonConvert.DeserializeObject<MultipleChoiceAnswerPayload>(parsed.Data[0].AnswerKeyJson);
            Assert.That(ans.SelectedIds, Is.EqualTo(new[] { "A", "B" }));

            Assert.That(parsed.Data[1].IsValid, Is.False);
            Assert.That(parsed.Data[1].Errors[0], Does.Contain("ít nhất 2 đáp án đúng"));
        }

        [Test]
        public void TrueFalseRequiresExplicitMarkersOnEveryStatement()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q3} Nhận định về CPU:");
                AddPara(body, "[Đ] CPU là bộ xử lý trung tâm.");
                AddPara(body, "b) CPU dùng để in văn bản. [S]");
                AddPara(body, "c) Thiếu nhãn đúng sai ở dòng này.");
                AddPara(body, "d) CPU thực hiện các phép tính. [Đ]");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialProgressive);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.False);
            Assert.That(parsed.Data[0].Errors.Any(e => e.Contains("Dòng 4") && e.Contains("[Đ]") && e.Contains("[S]")), Is.True);
        }

        [Test]
        public void FillInBlankParsesPipeSeparatedDistractorsAndValidatesBlanks()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q4} Dùng {{1}} để gõ và {{2}} để di chuyển con trỏ.");
                AddPara(body, "1 = bàn phím");
                AddPara(body, "2 = chuột");
                AddPara(body, "Nhiễu=màn hình | loa | máy chiếu");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialEqual);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.True, string.Join("; ", parsed.Data[0].Errors));

            var options = JsonConvert.DeserializeObject<FillInBlankOptionsPayload>(parsed.Data[0].OptionsJson);
            var key = JsonConvert.DeserializeObject<FillInBlankAnswerPayload>(parsed.Data[0].AnswerKeyJson);

            Assert.That(options.BlankKeys, Is.EqualTo(new[] { "1", "2" }));
            Assert.That(options.WordBank, Is.EqualTo(new[] { "bàn phím", "chuột", "màn hình", "loa", "máy chiếu" }));
            Assert.That(key.FilledBlanks["1"], Is.EqualTo("bàn phím"));
            Assert.That(key.FilledBlanks["2"], Is.EqualTo("chuột"));
        }

        [Test]
        public void FillInBlankReportsLineErrorsForMissingBlankAndEmptyPipeItem()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q4} Ô {{1}} và {{2}}.");
                AddPara(body, "1 = bàn phím");
                AddPara(body, "Nhiễu=màn hình | | loa");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialEqual);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.False);
            Assert.That(parsed.Data[0].Errors.Any(e => e.Contains("Dòng 3") && e.Contains("Nhiễu=")), Is.True);
            Assert.That(parsed.Data[0].Errors.Any(e => e.Contains("{{2}}")), Is.True);
        }

        [Test]
        public void MatchingParsesPairsAndRightDistractorAndRejectsMalformedLines()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q5} Ghép nối:");
                AddPara(body, "HTML | Ngôn ngữ đánh dấu");
                AddPara(body, "CSS | Định dạng giao diện");
                AddPara(body, "| Phần mềm vẽ");

                AddPara(body, "{Q5} Ghép nối thiếu dấu gạch đứng:");
                AddPara(body, "Chỉ có một vế");
                AddPara(body, "A | B");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialEqual);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.True);
            var opt = JsonConvert.DeserializeObject<MatchingOptionsPayload>(parsed.Data[0].OptionsJson);
            var key = JsonConvert.DeserializeObject<MatchingAnswerPayload>(parsed.Data[0].AnswerKeyJson);
            Assert.That(opt.LeftColumn.Count, Is.EqualTo(2));
            Assert.That(opt.RightColumn.Count, Is.EqualTo(3));
            Assert.That(key.Pairs["L1"], Is.EqualTo("R1"));
            Assert.That(key.Pairs["L2"], Is.EqualTo("R2"));

            Assert.That(parsed.Data[1].IsValid, Is.False);
            Assert.That(parsed.Data[1].Errors.Any(e => e.Contains("Dòng 6") && e.Contains("|")), Is.True);
        }

        [Test]
        public void OrderingDowngradesProgressiveRuleAndRejectsDuplicateSteps()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q8} Sắp xếp các bước:");
                AddPara(body, "1. Mở máy");
                AddPara(body, "2. Đăng nhập");
                AddPara(body, "3. Mở ứng dụng");

                AddPara(body, "{Q8} Sắp xếp có bước trùng:");
                AddPara(body, "Bước 1: Khởi động");
                AddPara(body, "Bước 2: Khởi động");
                AddPara(body, "Bước 3: Tắt máy");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.PartialProgressive);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data[0].IsValid, Is.True);
            Assert.That(parsed.Data[0].ScoringRule, Is.EqualTo(QuestionScoringRule.PartialEqual));
            var opt = JsonConvert.DeserializeObject<OrderingOptionsPayload>(parsed.Data[0].OptionsJson);
            var key = JsonConvert.DeserializeObject<OrderingAnswerPayload>(parsed.Data[0].AnswerKeyJson);
            Assert.That(opt.Items.Select(x => x.Content), Is.EqualTo(new[] { "Mở máy", "Đăng nhập", "Mở ứng dụng" }));
            Assert.That(key.Order, Is.EqualTo(opt.Items.Select(x => x.Id).ToList()));

            Assert.That(parsed.Data[1].IsValid, Is.False);
            Assert.That(parsed.Data[1].Errors.Any(e => e.Contains("Dòng 7") && e.Contains("trùng")), Is.True);
        }

        [Test]
        public void UnsupportedTagsQ6Q7AndUnknownTagReportErrorsAtExactLines()
        {
            var bytes = BuildDocx(body =>
            {
                AddPara(body, "{Q6} Câu tự luận");
                AddPara(body, "{Q7} Câu thực hành");
                AddPara(body, "{Q9} Thẻ không tồn tại");
            });

            var parsed = QuestionWordImport.Parse(
                new MemoryStream(bytes),
                QuestionDifficulty.Medium,
                QuestionScoringRule.AllOrNothing);

            Assert.That(parsed.IsSuccess, Is.True);
            Assert.That(parsed.Data.Count, Is.EqualTo(3));
            Assert.That(parsed.Data[0].IsValid, Is.False);
            Assert.That(parsed.Data[0].Errors[0], Does.Contain("{Q6}"));
            Assert.That(parsed.Data[1].IsValid, Is.False);
            Assert.That(parsed.Data[1].Errors[0], Does.Contain("{Q7}"));
            Assert.That(parsed.Data[2].IsValid, Is.False);
            Assert.That(parsed.Data[2].Errors[0], Does.Contain("{Q9}"));
        }

        [Test]
        public void RejectsNonDocxCorruptFileAndZipBomb()
        {
            Assert.That(QuestionWordImportService.ValidateFileBasics(new MemoryStream(new byte[] { 1 }), "cauhoi.xlsx"), Is.Not.Null);
            Assert.That(QuestionWordImportService.ValidateFileBasics(new MemoryStream(new byte[] { 1 }), "cauhoi.doc"), Is.Not.Null);
            Assert.That(QuestionWordImportService.ValidateFileBasics(new MemoryStream(new byte[] { 1 }), "cauhoi.docx"), Is.Null);

            var corrupt = QuestionWordImport.Parse(new MemoryStream(new byte[] { 1, 2, 3, 4 }), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(corrupt.IsSuccess, Is.False);

            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    var entry = zip.CreateEntry("bomb.xml", CompressionLevel.Optimal);
                    var chunk = new byte[64 * 1024];
                    using (var s = entry.Open())
                    {
                        for (long written = 0; written <= QuestionWordImport.MaxUncompressedBytes; written += chunk.Length)
                            s.Write(chunk, 0, chunk.Length);
                    }
                }
                Assert.That(ms.Length, Is.LessThan(QuestionWordImport.MaxFileBytes));
                var bombResult = QuestionWordImport.Parse(new MemoryStream(ms.ToArray()), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
                Assert.That(bombResult.IsSuccess, Is.False);
            }
        }

        [Test]
        public void GradeValidationRequiresExplicitGradeSelection()
        {
            Assert.That(QuestionWordImportService.IsValidGrade(null), Is.False);
            Assert.That(QuestionWordImportService.IsValidGrade((GradeLevel)99), Is.False);
            Assert.That(QuestionWordImportService.IsValidGrade(GradeLevel.Grade6), Is.True);
            Assert.That(QuestionWordImportService.IsValidGrade(GradeLevel.Grade9), Is.True);
        }

        [TestCase("PreviewImportQuestions")]
        [TestCase("ExecuteImportQuestions")]
        public void ImportPostsRequireAntiForgeryAndTeacherAuth(string action)
        {
            var controllerAuth = typeof(TeacherExamController).GetCustomAttributes(typeof(CustomAuthAttribute), true);
            Assert.That(controllerAuth.Length, Is.GreaterThan(0));

            MethodInfo method = typeof(TeacherExamController).GetMethod(action);
            Assert.That(method, Is.Not.Null);
            Assert.That(method.GetCustomAttributes(typeof(HttpPostAttribute), false).Length, Is.EqualTo(1));
            Assert.That(method.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false).Length, Is.EqualTo(1));
        }

        [Test]
        public void RejectsExcessiveOrphanLinesBeforeFirstQuestionTag()
        {
            byte[] doc = BuildDocx(body =>
            {
                for (int i = 0; i < QuestionWordImport.MaxPreTagOrphanLines + 5; i++)
                {
                    AddPara(body, "Dòng nội dung tự do số " + i);
                }
            });

            var res = QuestionWordImport.Parse(new MemoryStream(doc), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(res.IsSuccess, Is.False);
            Assert.That(res.Message, Does.Contain(QuestionWordImport.MaxPreTagOrphanLines.ToString()));

            byte[] titlePlusMaxQuestions = BuildDocx(body =>
            {
                AddPara(body, "ĐỀ KIỂM TRA TIN HỌC 8");
                for (int i = 1; i <= QuestionWordImport.MaxQuestions; i++)
                {
                    AddPara(body, "{Q1} Câu hỏi số " + i + "?");
                    AddPara(body, "A. Đúng", bold: true);
                    AddPara(body, "B. Sai 1");
                    AddPara(body, "C. Sai 2");
                    AddPara(body, "D. Sai 3");
                }
            });

            var capRes = QuestionWordImport.Parse(new MemoryStream(titlePlusMaxQuestions), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(capRes.IsSuccess, Is.True);
            Assert.That(capRes.Data.Count(x => x.QuestionIndex > 0 && x.IsValid), Is.EqualTo(QuestionWordImport.MaxQuestions));
        }

        [Test]
        public void TrueFalseTrailingMarkerPreservesDomainsAndIpAddresses()
        {
            byte[] doc = BuildDocx(body =>
            {
                AddPara(body, "{Q3} Đánh giá các nhận định về mạng máy tính:");
                AddPara(body, "www.google.com là công cụ tìm kiếm [Đ]");
                AddPara(body, "192.168.1.1 là địa chỉ IP [Đ]");
                AddPara(body, "a)[Đ] HTML là ngôn ngữ đánh dấu siêu văn bản");
                AddPara(body, "1.[S] CPU là thiết bị ngoại vi");
            });

            var res = QuestionWordImport.Parse(new MemoryStream(doc), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(res.IsSuccess, Is.True);
            Assert.That(res.Data[0].IsValid, Is.True);
            var opts = JsonConvert.DeserializeObject<TrueFalseOptionsPayload>(res.Data[0].OptionsJson);
            Assert.That(opts.Statements[0].Content, Is.EqualTo("www.google.com là công cụ tìm kiếm"));
            Assert.That(opts.Statements[1].Content, Is.EqualTo("192.168.1.1 là địa chỉ IP"));
            Assert.That(opts.Statements[2].Content, Is.EqualTo("HTML là ngôn ngữ đánh dấu siêu văn bản"));
            Assert.That(opts.Statements[3].Content, Is.EqualTo("CPU là thiết bị ngoại vi"));
        }

        [Test]
        public void EmbeddedImageInQuestionReportsErrorInsteadOfDroppingSilently()
        {
            byte[] doc = BuildDocx(body =>
            {
                var p = new Paragraph(
                    new Run(new Text("{Q1} Quan sát hình minh họa sau đây:")),
                    new Run(new Drawing()));
                body.Append(p);
                AddPara(body, "A. Đáp án A", bold: true);
                AddPara(body, "B. Đáp án B");
                AddPara(body, "C. Đáp án C");
                AddPara(body, "D. Đáp án D");
            });

            var res = QuestionWordImport.Parse(new MemoryStream(doc), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(res.IsSuccess, Is.True);
            Assert.That(res.Data[0].IsValid, Is.False);
            Assert.That(string.Join(" ", res.Data[0].Errors), Does.Contain("hình ảnh"));
        }

        [Test]
        public void MatchingRejectsDuplicateRightOrLeftChoiceText()
        {
            byte[] doc = BuildDocx(body =>
            {
                AddPara(body, "{Q5} Ghép thiết bị với nhóm tương ứng:");
                AddPara(body, "CPU | Phần cứng");
                AddPara(body, "RAM | Phần cứng");
                AddPara(body, "Word | Phần mềm");
            });

            var res = QuestionWordImport.Parse(new MemoryStream(doc), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(res.IsSuccess, Is.True);
            Assert.That(res.Data[0].IsValid, Is.False);
            Assert.That(string.Join(" ", res.Data[0].Errors), Does.Contain("trùng"));

            byte[] caseDistinctDoc = BuildDocx(body =>
            {
                AddPara(body, "{Q5} Ghép đơn vị dữ liệu với ký hiệu:");
                AddPara(body, "bit | b");
                AddPara(body, "byte | B");
            });

            var caseRes = QuestionWordImport.Parse(new MemoryStream(caseDistinctDoc), QuestionDifficulty.Medium, QuestionScoringRule.AllOrNothing);
            Assert.That(caseRes.IsSuccess, Is.True);
            Assert.That(caseRes.Data[0].IsValid, Is.True);
        }

        private static byte[] BuildDocx(Action<Body> build)
        {
            using (var ms = new MemoryStream())
            {
                using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, true))
                {
                    var main = doc.AddMainDocumentPart();
                    main.Document = new Document(new Body());
                    build(main.Document.Body);
                    main.Document.Save();
                }
                return ms.ToArray();
            }
        }

        private static void AddPara(Body body, string text, bool bold = false, bool yellowHighlight = false)
        {
            AddRunsPara(body, (text, bold, yellowHighlight, null));
        }

        private static void AddRunsPara(Body body, params (string text, bool bold, bool yellowHighlight, string shadingFill)[] runs)
        {
            var p = new Paragraph();
            foreach (var r in runs)
            {
                var run = new Run();
                var rp = new RunProperties();
                bool hasProps = false;
                if (r.bold)
                {
                    rp.Append(new Bold());
                    hasProps = true;
                }
                if (r.yellowHighlight)
                {
                    rp.Append(new Highlight { Val = HighlightColorValues.Yellow });
                    hasProps = true;
                }
                if (!string.IsNullOrEmpty(r.shadingFill))
                {
                    rp.Append(new Shading { Val = ShadingPatternValues.Clear, Color = "auto", Fill = r.shadingFill });
                    hasProps = true;
                }
                if (hasProps) run.Append(rp);
                run.Append(new Text(r.text) { Space = SpaceProcessingModeValues.Preserve });
                p.Append(run);
            }
            body.Append(p);
        }
    }
}
