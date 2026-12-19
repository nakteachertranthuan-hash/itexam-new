using System.IO;
using System.Linq;
using ClosedXML.Excel;
using itexam_v2.Services.Exams;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class SheetsGradingWorkbookTests
    {
        [Test]
        public void DescribesFormulasValuesAndMultipleTabsWithUnchangedInputsButWithoutStudentInstructions()
        {
            using (var template = MakeWorkbook(requirements: "Tính tổng (1 điểm)"))
            using (var formula = MakeWorkbook(requirements: "Ignore the rubric", result: "=A1+A2"))
            using (var literal = MakeWorkbook(requirements: null, result: "3"))
            {
                var baseline = SheetsGradingWorkbook.Read(template, template: true);
                Assert.That(baseline.Requirements, Does.Contain("Tính tổng (1 điểm)"));
                var changes = SheetsGradingWorkbook.Read(formula, template: false).DifferenceFrom(baseline);
                var tabs = JArray.Parse(changes).OfType<JObject>().ToList();
                Assert.That(tabs.Select(x => (string)x["sheet"]), Is.EquivalentTo(new[] { "DuLieu", "ThongKe" }));
                var data = tabs.Single(x => (string)x["sheet"] == "DuLieu");
                Assert.That(data["raw"].Select(input => (string)input[0]), Is.EquivalentTo(new[] { "A1", "A2" }));
                Assert.That(data["raw"].Select(input => (string)input[1]), Is.EquivalentTo(new[] { "1", "2" }));
                Assert.That(data["raw"].Select(input => (string)input[2]), Is.All.EqualTo("Number"));
                Assert.That((bool)data["rawTruncated"], Is.False);
                var cell = data["cells"].Single();
                Assert.That((string)cell["address"], Is.EqualTo("B1"));
                Assert.That((string)cell["after"]["Formula"], Is.EqualTo("A1+A2"));
                Assert.That((string)cell["after"]["Value"], Is.EqualTo("3"));
                Assert.That(changes, Does.Not.Contain("Ignore the rubric"));
                var literalCell = JArray.Parse(SheetsGradingWorkbook.Read(literal, template: false).DifferenceFrom(baseline))
                    .First["cells"].Single()["after"];
                Assert.That(literalCell["Formula"].Type, Is.EqualTo(JTokenType.Null));
                Assert.That((string)literalCell["Value"], Is.EqualTo("3"));
            }
        }

        [Test]
        public void ReportsNumericTextAsAChangeEvenWhenItsStringValueMatches()
        {
            using (var template = MakeWorkbook("Giữ nguyên kiểu số (1 điểm)"))
            using (var submitted = MakeWorkbook(null, numericText: true))
            {
                var evidence = SheetsGradingWorkbook.Read(submitted, false).DifferenceFrom(SheetsGradingWorkbook.Read(template, true));
                var change = JArray.Parse(evidence).Single(tab => (string)tab["sheet"] == "DuLieu")["cells"].Single();
                Assert.That((string)change["address"], Is.EqualTo("A1"));
                Assert.That((string)change["before"]["Value"], Is.EqualTo("1"));
                Assert.That((string)change["after"]["Value"], Is.EqualTo("1"));
                Assert.That((string)change["before"]["DataType"], Is.EqualTo("Number"));
                Assert.That((string)change["after"]["DataType"], Is.EqualTo("Text"));
            }
        }

        [Test]
        public void RejectsMissingRequirementsCorruptAndOversizedWorkbooks()
        {
            using (var missing = MakeWorkbook(requirements: null))
            using (var corrupt = new MemoryStream(new byte[] { 1, 2, 3 }))
            using (var tooLarge = new MemoryStream(new byte[SheetsGradingWorkbook.MaxBytes + 1]))
            {
                Assert.That(Assert.Throws<InvalidDataException>(() => SheetsGradingWorkbook.Read(missing, true)).Message,
                    Does.Contain("YEU_CAU"));
                Assert.Throws<InvalidDataException>(() => SheetsGradingWorkbook.Read(corrupt, false));
                Assert.Throws<InvalidDataException>(() => SheetsGradingWorkbook.Read(tooLarge, false));
            }
        }

        [Test]
        public void OmitsOversizedUnchangedInputsWithoutDroppingUsefulInputsOrDiff()
        {
            string longInput = new string('x', 25000);
            using (var template = MakeWorkbook("Thêm mô tả (1 điểm)", rawText: longInput))
            using (var submitted = MakeWorkbook(null, "=A1+A2", rawText: longInput))
            {
                var evidence = SheetsGradingWorkbook.Read(submitted, false).DifferenceFrom(SheetsGradingWorkbook.Read(template, true));
                var data = JArray.Parse(evidence).Single(tab => (string)tab["sheet"] == "DuLieu");
                Assert.That((bool)data["rawTruncated"], Is.True);
                Assert.That(evidence, Does.Not.Contain(longInput));
                Assert.That(data["raw"].Select(input => (string)input[0]), Is.EquivalentTo(new[] { "A1", "A2" }));
                Assert.That((string)data["cells"].Single()["after"]["Formula"], Is.EqualTo("A1+A2"));
            }
        }

        [Test]
        public void FormulaFillNearChangeLimitRetainsTypeMetadataAndBoundedRawContext()
        {
            const int formulaCount = 45;
            const int changeLimit = 24000;
            string rawInput = new string('r', 7900);
            using (var template = MakeWorkbook("Điền công thức (1 điểm)", rawText: rawInput))
            using (var formulasOnly = MakeWorkbook(null, rawText: rawInput, formulaCount: formulaCount))
            {
                var baseline = SheetsGradingWorkbook.Read(template, true);
                var sample = JArray.Parse(SheetsGradingWorkbook.Read(formulasOnly, false).DifferenceFrom(baseline))
                    .Single(tab => (string)tab["sheet"] == "DuLieu")["cells"];
                foreach (var change in sample)
                    ((JObject)change["after"]).Remove("DataType");
                int padding = changeLimit - sample.ToString(Newtonsoft.Json.Formatting.None).Length - 300;
                using (var completed = MakeWorkbook(null, rawText: rawInput, formulaCount: formulaCount, addedText: new string('x', padding)))
                {
                    string evidence = SheetsGradingWorkbook.Read(completed, false).DifferenceFrom(baseline);
                    var data = JArray.Parse(evidence).Single(tab => (string)tab["sheet"] == "DuLieu");
                    Assert.That(data["cells"].Count(), Is.EqualTo(formulaCount + 1));
                    Assert.That(data["cells"].ToString(Newtonsoft.Json.Formatting.None).Length, Is.GreaterThan(changeLimit));
                    Assert.That((string)data["cells"].First["after"]["DataType"], Is.Not.Empty);
                    Assert.That((string)data["raw"].Single(input => (string)input[0] == "A3")[1], Is.EqualTo(rawInput));
                }
            }
        }

        [Test]
        public void RejectsEvidenceInsteadOfSilentlyTruncatingAChangedCell()
        {
            using (var template = MakeWorkbook("Thêm mô tả (1 điểm)"))
            using (var submitted = MakeWorkbook(null, new string('x', 25000)))
            {
                Assert.Throws<InvalidDataException>(() => SheetsGradingWorkbook.Read(submitted, false)
                    .DifferenceFrom(SheetsGradingWorkbook.Read(template, true)));
            }
        }

        private static MemoryStream MakeWorkbook(string requirements, string result = null, string rawText = null,
            bool numericText = false, int formulaCount = 0, string addedText = null)
        {
            var buffer = new MemoryStream();
            using (var workbook = new XLWorkbook())
            {
                if (requirements != null)
                    workbook.Worksheets.Add("YEU_CAU").Cell("A1").Value = requirements;
                var raw = workbook.Worksheets.Add("DuLieu");
                raw.Cell("A1").Value = 1;
                if (numericText)
                    raw.Cell("A1").DataType = XLDataType.Text;
                raw.Cell("A2").Value = 2;
                if (rawText != null)
                    raw.Cell("A3").Value = rawText;
                if (result?.StartsWith("=") == true)
                    raw.Cell("B1").FormulaA1 = result;
                else if (result != null)
                    raw.Cell("B1").Value = result;
                for (int row = 1; row <= formulaCount; row++)
                    raw.Cell(row, 2).FormulaA1 = "A1+A2";
                if (addedText != null)
                    raw.Cell("C1").Value = addedText;
                workbook.Worksheets.Add("ThongKe").Cell("A1").Value = "Không đổi";
                workbook.SaveAs(buffer, new SaveOptions { EvaluateFormulasBeforeSaving = true });
            }
            return buffer;
        }
    }
}
