using System;
using System.Collections.Generic;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Admin
{
    public class RolloverSourceStudentItem
    {
        public int StudentId { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public int SourceClassId { get; set; }
        public string SourceClassName { get; set; }
        public GradeLevel SourceGrade { get; set; }
        public string SourceSchoolYear { get; set; }
        public bool IsActive { get; set; }
        public ClassRolloverAction SuggestedAction { get; set; }
        public int? SuggestedTargetClassId { get; set; }
    }

    public class RolloverClassOption
    {
        public int Id { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public bool IsActive { get; set; }
        public int StudentCount { get; set; }
    }

    public class RolloverRosterResponse
    {
        public RolloverClassOption SourceClass { get; set; }
        public string SuggestedTargetSchoolYear { get; set; }
        public List<RolloverSourceStudentItem> Students { get; set; } = new List<RolloverSourceStudentItem>();
        public List<RolloverClassOption> TargetClasses { get; set; } = new List<RolloverClassOption>();
    }

    public class RolloverItemInputModel
    {
        public int RowNumber { get; set; }
        public int? StudentId { get; set; }
        public string Username { get; set; }
        public ClassRolloverAction Action { get; set; }
        public int? TargetClassId { get; set; }
        public string TargetClassName { get; set; }
        public string TargetSchoolYear { get; set; }
        public string Note { get; set; }
    }

    public class RolloverBatchRequest
    {
        public int? SchoolId { get; set; }
        public int? SourceClassId { get; set; }
        public string TargetSchoolYear { get; set; }
        public bool CloseSourceClassIfEmpty { get; set; }
        public List<RolloverItemInputModel> Items { get; set; } = new List<RolloverItemInputModel>();
    }

    public class RolloverPreviewRowResult
    {
        public int RowNumber { get; set; }
        public int? StudentId { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public int? SourceClassId { get; set; }
        public string SourceClassName { get; set; }
        public GradeLevel? SourceGrade { get; set; }
        public string SourceSchoolYear { get; set; }
        public ClassRolloverAction Action { get; set; }
        public string ActionLabel { get; set; }
        public int? TargetClassId { get; set; }
        public string TargetClassName { get; set; }
        public GradeLevel? TargetGrade { get; set; }
        public string TargetSchoolYear { get; set; }
        public bool WillLockAccount { get; set; }
        public string Note { get; set; }
        /// <summary>"valid" | "skip" | "error" | "applied"</summary>
        public string Status { get; set; }
        public string Message { get; set; }
    }

    public class RolloverPreviewResultViewModel
    {
        public string SchoolName { get; set; }
        public string BatchId { get; set; }
        public int TotalRows { get; set; }
        public int ValidRows { get; set; }
        public int SkipRows { get; set; }
        public int ErrorRows { get; set; }
        public int AppliedRows { get; set; }
        public int PromoteCount { get; set; }
        public int RetainCount { get; set; }
        public int GraduateCount { get; set; }
        public int TransferCount { get; set; }
        public bool SourceClassClosed { get; set; }
        public List<RolloverPreviewRowResult> Rows { get; set; } = new List<RolloverPreviewRowResult>();
    }

    public class StudentClassHistoryItemViewModel
    {
        public int Id { get; set; }
        public int StudentId { get; set; }
        public string Username { get; set; }
        public string FullName { get; set; }
        public int ClassId { get; set; }
        public string ClassName { get; set; }
        public GradeLevel Grade { get; set; }
        public string SchoolYear { get; set; }
        public StudentClassHistoryStatus Status { get; set; }
        public string StatusLabel { get; set; }
        public string EffectiveFromText { get; set; }
        public string EffectiveToText { get; set; }
        public string Note { get; set; }
    }
}
