using System;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Entities
{
    public enum LoginTransferStatus
    {
        Pending, Approved, Denied, Expired, Consumed, SessionEnded
    }

    public class LoginTransferRequest
    {
        public int Id { get; set; }
        public int UserId { get; set; }
        public virtual AppUser User { get; set; }
        public string TokenHash { get; set; }
        public string ExpectedStamp { get; set; }
        public AuthProviderType Provider { get; set; }
        public string GoogleSubject { get; set; }
        public string GoogleEmail { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public string IpAddress { get; set; }
        public string UserAgent { get; set; }
        public LoginTransferStatus Status { get; set; }
        public DateTime? DecidedAt { get; set; }
        public int? DecidedByUserId { get; set; }
        public DateTime? NotifiedAt { get; set; }
        public DateTime? TeacherHelpRequestedAt { get; set; }
        public DateTime? TeacherHelpDeniedAt { get; set; }
        public int? TeacherHelpDeniedByUserId { get; set; }
        public string CodeHash { get; set; }
        public string CodeEmail { get; set; }
        public DateTime? CodeSentAt { get; set; }
        public int CodeFailedAttempts { get; set; }
    }
}
