using System;
using itexam_v2.Common.Enums;

namespace itexam_v2.Models.Cloud
{
    /// <summary>
    /// Yêu cầu khởi tạo phiên Resumable Upload trực tiếp từ trình duyệt.
    /// </summary>
    public class CloudUploadSessionRequest
    {
        public string FileName { get; set; }
        public string SourceMimeType { get; set; }
        public long TotalSizeBytes { get; set; }
        public string ParentFolderId { get; set; }
        public string ClientOrigin { get; set; }
        public CloudNativeDocType ConvertToNativeType { get; set; } = CloudNativeDocType.None;
    }

    /// <summary>
    /// Kết quả khởi tạo phiên Resumable Upload.
    /// </summary>
    public class CloudUploadSessionResult
    {
        public Uri UploadSessionUri { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public int RecommendedChunkSizeBytes { get; set; }
        public string TargetMimeType { get; set; }
        public bool IsNativeDoc { get; set; }
    }

    /// <summary>
    /// Thông tin chi tiết (Metadata) của tệp trên Google Drive kèm các đường dẫn nhúng Iframe.
    /// </summary>
    public class CloudFileMetadata
    {
        public string CloudFileId { get; set; }
        public string FileName { get; set; }
        public string MimeType { get; set; }
        public long? SizeBytes { get; set; }
        public string Checksum { get; set; }
        public string WebViewLink { get; set; }
        public string WebContentLink { get; set; }

        /// <summary>
        /// Đường dẫn nhúng Iframe tối giản thanh công cụ để Học sinh thực hành trực tiếp trên web.
        /// </summary>
        public string EmbedEditUrl { get; set; }

        /// <summary>
        /// Đường dẫn nhúng Iframe chế độ Chỉ xem (Preview) để Giáo viên chấm bài nhanh.
        /// </summary>
        public string EmbedPreviewUrl { get; set; }
    }

    /// <summary>
    /// Thông tin một nút thư mục trên Google Drive phục vụ hiển thị cây thư mục.
    /// </summary>
    public class CloudFolderItem
    {
        public string FolderId { get; set; }
        public string FolderName { get; set; }
        public string ParentFolderId { get; set; }
        public string DisplayPath { get; set; }
        public int Level { get; set; }
    }

    /// <summary>
    /// Kết quả sau khi thiết lập hoặc hạ quyền truy cập trên Google Drive.
    /// </summary>
    public class CloudPermissionResult
    {
        public string PermissionId { get; set; }
        public DrivePermissionRole AppliedRole { get; set; }
        public string WebViewLink { get; set; }
        public string EmbedEditUrl { get; set; }
        public string EmbedPreviewUrl { get; set; }
    }
}