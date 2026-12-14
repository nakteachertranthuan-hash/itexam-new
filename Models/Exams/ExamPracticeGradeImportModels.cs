using System.Collections.Generic;

namespace itexam_v2.Models.Exams
{
    public class PracticeGradeTemplateRow
    {
        public int ExamId { get; set; }
        public int AttemptId { get; set; }
        public int QuestionId { get; set; }
        public int DisplayOrder { get; set; }
        public string FileName { get; set; }
        public string StudentName { get; set; }
        public string ClassName { get; set; }
        public decimal? MaxScore { get; set; }
        public decimal? ExistingScore { get; set; }
        public string ExistingFeedback { get; set; }
    }

    public class PracticeGradeImportParsedRow
    {
        public int RowNumber { get; set; }
        public string RawExamId { get; set; }
        public int? ExamId { get; set; }
        public string RawFileName { get; set; }
        public int? AttemptId { get; set; }
        public int? QuestionId { get; set; }
        public string StudentNameInFile { get; set; }
        public string Feedback { get; set; }
        public string RawScore { get; set; }
        public decimal? Score { get; set; }
        public bool IsSkipped { get; set; }
        public string ParseError { get; set; }
    }

    public class PracticeGradeImportPreviewRow
    {
        public int RowNumber { get; set; }
        public int? ExamId { get; set; }
        public int? AttemptId { get; set; }
        public int? QuestionId { get; set; }
        public int? DisplayOrder { get; set; }
        public string FileName { get; set; }
        public string StudentName { get; set; }
        public string ClassName { get; set; }
        public decimal? CurrentScore { get; set; }
        public decimal? NewScore { get; set; }
        public decimal? MaxScore { get; set; }
        public string Feedback { get; set; }
        public string Status { get; set; }
        public string Message { get; set; }
    }

    public class PracticeGradeImportPreviewResult
    {
        public int ExamId { get; set; }
        public string ExamTitle { get; set; }
        public int TotalRows { get; set; }
        public int ValidCount { get; set; }
        public int OverwriteCount { get; set; }
        public int SkippedCount { get; set; }
        public int ErrorCount { get; set; }
        public List<PracticeGradeImportPreviewRow> Rows { get; set; } = new List<PracticeGradeImportPreviewRow>();
    }

    public class PracticeGradeImportCommitResult
    {
        public int ExamId { get; set; }
        public int AppliedCount { get; set; }
        public int OverwrittenCount { get; set; }
        public int SkippedCount { get; set; }
        public int ErrorCount { get; set; }
        public List<PracticeGradeImportPreviewRow> Rows { get; set; } = new List<PracticeGradeImportPreviewRow>();
    }
}
