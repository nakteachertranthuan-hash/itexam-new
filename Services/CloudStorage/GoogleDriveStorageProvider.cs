using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Hosting;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Download;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Upload;
using itexam_v2.Common.Enums;
using itexam_v2.Models.Cloud;
using Newtonsoft.Json;

namespace itexam_v2.Services.CloudStorage
{
    /// <summary>
    /// Triển khai lưu trữ và điều khiển tài liệu thực hành trên Google Drive v3 thông qua Service Account.
    /// </summary>
    public class GoogleDriveStorageProvider : ICloudStorageProvider
    {
        public const string PublicLinkPermissionId = "anyoneWithLink";

        private static readonly Lazy<GoogleCredential> _credential = new Lazy<GoogleCredential>(LoadCredentialSync);
        private static readonly Lazy<DriveService> _driveService = new Lazy<DriveService>(CreateDriveService);
        private static readonly HttpClient _httpClient = new HttpClient();

        public CloudProviderType ProviderType => CloudProviderType.GoogleDrive;

        private static GoogleCredential LoadCredentialSync()
        {
            string virtualPath = ConfigurationManager.AppSettings["GoogleDrive:ServiceAccountKeyPath"];
            if (string.IsNullOrWhiteSpace(virtualPath))
            {
                throw new ConfigurationErrorsException("Chưa cấu hình 'GoogleDrive:ServiceAccountKeyPath' trong Web.config.");
            }

            string physicalPath = HostingEnvironment.MapPath(virtualPath) ?? virtualPath;
            if (!System.IO.File.Exists(physicalPath))
            {
                throw new FileNotFoundException("Không tìm thấy tệp JSON của Google Service Account.", physicalPath);
            }

            // Nạp trực tiếp từ file vào bộ nhớ bằng CredentialFactory, cô lập hoàn toàn với biến môi trường hệ thống
            var specificCredential = CredentialFactory.FromFile<ServiceAccountCredential>(physicalPath);
            return specificCredential
                .ToGoogleCredential()
                .CreateScoped(DriveService.ScopeConstants.Drive);
        }

        private static DriveService CreateDriveService()
        {
            return new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = _credential.Value,
                ApplicationName = "itexam_v2_CloudWorkspace"
            });
        }

        // =====================================================================
        // 1. UPLOAD: Khởi tạo phiên Resumable Upload (hỗ trợ CORS)
        // =====================================================================
        public async Task<CloudUploadSessionResult> CreateResumableUploadSessionAsync(
            CloudUploadSessionRequest request,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            bool isNative;
            string targetMimeType = ResolveTargetMimeType(request.ConvertToNativeType, request.SourceMimeType, out isNative);
            string folderId = !string.IsNullOrWhiteSpace(request.ParentFolderId)
                ? request.ParentFolderId
                : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

            string accessToken = await _credential.Value.UnderlyingCredential.GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
            string endpoint = "https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&supportsAllDrives=true&fields=id,name,size,mimeType,md5Checksum,webViewLink,webContentLink";

            using (var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint))
            {
                httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

                if (!string.IsNullOrWhiteSpace(request.ClientOrigin))
                {
                    httpReq.Headers.Add("Origin", request.ClientOrigin);
                }

                httpReq.Headers.Add("X-Upload-Content-Type", request.SourceMimeType);
                httpReq.Headers.Add("X-Upload-Content-Length", request.TotalSizeBytes.ToString());

                var metadata = new
                {
                    name = request.FileName,
                    mimeType = targetMimeType,
                    parents = !string.IsNullOrWhiteSpace(folderId) ? new[] { folderId } : null
                };

                string jsonBody = JsonConvert.SerializeObject(metadata, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });
                httpReq.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

                using (var response = await _httpClient.SendAsync(httpReq, cancellationToken))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string error = await response.Content.ReadAsStringAsync();
                        throw new InvalidOperationException($"Google Drive từ chối tạo phiên Upload (HTTP {(int)response.StatusCode}): {error}");
                    }

                    return new CloudUploadSessionResult
                    {
                        UploadSessionUri = response.Headers.Location,
                        ExpiresAtUtc = DateTime.UtcNow.AddDays(6),
                        RecommendedChunkSizeBytes = 5 * 1024 * 1024,
                        TargetMimeType = targetMimeType,
                        IsNativeDoc = isNative
                    };
                }
            }
        }

        // =====================================================================
        // 2. XỬ LÝ FILE & CÂY THƯ MỤC
        // =====================================================================
        public async Task<IList<CloudFolderItem>> GetSubFoldersTreeAsync(
            string rootFolderId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            try
            {
                string driveId = ConfigurationManager.AppSettings["GoogleDrive:DefaultDriveId"];
                string parentFolderId = !string.IsNullOrWhiteSpace(rootFolderId)
                    ? rootFolderId
                    : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

                var resultTree = new List<CloudFolderItem>();
                var listReq = _driveService.Value.Files.List();
                listReq.SupportsAllDrives = true;
                listReq.IncludeItemsFromAllDrives = true;

                if (!string.IsNullOrWhiteSpace(driveId))
                {
                    listReq.DriveId = driveId;
                    listReq.Corpora = "drive";
                }

                listReq.Q = "mimeType = 'application/vnd.google-apps.folder' and trashed = false";
                listReq.Fields = "files(id, name, parents, driveId)";
                listReq.PageSize = 500;

                var response = await listReq.ExecuteAsync(cancellationToken);
                var allFolders = response.Files ?? new List<Google.Apis.Drive.v3.Data.File>();

                if (allFolders.Count == 0)
                {
                    return resultTree;
                }

                var rootFolderObj = allFolders.FirstOrDefault(f => f.Id == parentFolderId);
                string targetDriveId = rootFolderObj?.DriveId;

                if (!string.IsNullOrEmpty(targetDriveId))
                {
                    allFolders = allFolders.Where(f => f.DriveId == targetDriveId).ToList();
                }
                else if (allFolders.Any(f => f.DriveId == parentFolderId))
                {
                    allFolders = allFolders.Where(f => f.DriveId == parentFolderId).ToList();
                }

                if (!string.IsNullOrEmpty(parentFolderId))
                {
                    BuildFolderHierarchy(allFolders, parentFolderId, 0, "", resultTree);
                }

                if (resultTree.Count == 0)
                {
                    var allFolderIds = new HashSet<string>(allFolders.Select(f => f.Id));
                    var topLevelFolders = allFolders
                        .Where(f => f.Id != parentFolderId && (f.Parents == null || !f.Parents.Any(p => allFolderIds.Contains(p))))
                        .OrderBy(f => f.Name);

                    foreach (var topFolder in topLevelFolders)
                    {
                        resultTree.Add(new CloudFolderItem
                        {
                            FolderId = topFolder.Id,
                            FolderName = topFolder.Name,
                            ParentFolderId = parentFolderId,
                            DisplayPath = $"📁 {topFolder.Name}",
                            Level = 0
                        });

                        BuildFolderHierarchy(allFolders, topFolder.Id, 1, topFolder.Name, resultTree);
                    }
                }

                return resultTree;
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Lỗi khi truy vấn cây thư mục từ Google Drive.", ex);
            }
        }

        public async Task<CloudFileMetadata> GetFileMetadataAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var req = _driveService.Value.Files.Get(cloudFileId);
            req.SupportsAllDrives = true;
            req.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var file = await req.ExecuteAsync(cancellationToken);
            return MapToCloudMetadata(file);
        }

        public async Task<bool> DeleteFileAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var req = _driveService.Value.Files.Delete(cloudFileId);
            req.SupportsAllDrives = true;
            await req.ExecuteAsync(cancellationToken);
            return true;
        }

        // =====================================================================
        // 3. READ: Đọc Stream, Export PDF/Office, Đọc Text
        // =====================================================================
        public async Task<Stream> DownloadFileStreamAsync(
            string cloudFileId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var memoryStream = new MemoryStream();
            var req = _driveService.Value.Files.Get(cloudFileId);
            req.SupportsAllDrives = true;

            var progress = await req.DownloadAsync(memoryStream, cancellationToken);
            if (progress.Status != DownloadStatus.Completed)
            {
                memoryStream.Dispose();
                throw new IOException("Lỗi khi tải luồng dữ liệu từ Google Drive.", progress.Exception);
            }

            memoryStream.Position = 0;
            return memoryStream;
        }

        public async Task<Stream> ExportNativeFileStreamAsync(
            string cloudFileId,
            string exportMimeType,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var memoryStream = new MemoryStream();
            var req = _driveService.Value.Files.Export(cloudFileId, exportMimeType);

            var progress = await req.DownloadAsync(memoryStream, cancellationToken);
            if (progress.Status != DownloadStatus.Completed)
            {
                memoryStream.Dispose();
                throw new IOException("Lỗi khi kết xuất (Export) tài liệu Google Office.", progress.Exception);
            }

            memoryStream.Position = 0;
            return memoryStream;
        }

        public async Task<string> ReadFileAsTextAsync(
            string cloudFileId,
            bool isNativeDoc,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            using (Stream stream = isNativeDoc
                ? await ExportNativeFileStreamAsync(cloudFileId, "text/plain", cancellationToken)
                : await DownloadFileStreamAsync(cloudFileId, cancellationToken))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
            {
                return await reader.ReadToEndAsync();
            }
        }

        // =====================================================================
        // 4. WRITE / EDIT: Tạo mới, Nhân bản từ Template hoặc Ghi đè nội dung
        // =====================================================================
        public async Task<CloudFileMetadata> CreateEmptyNativeDocumentAsync(
            string fileName,
            CloudNativeDocType docType,
            string parentFolderId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            bool isNative;
            string mimeType = ResolveTargetMimeType(docType, "application/octet-stream", out isNative);
            string folderId = !string.IsNullOrWhiteSpace(parentFolderId)
                ? parentFolderId
                : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

            var fileMeta = new Google.Apis.Drive.v3.Data.File
            {
                Name = fileName,
                MimeType = mimeType,
                Parents = !string.IsNullOrWhiteSpace(folderId) ? new[] { folderId } : null
            };

            var req = _driveService.Value.Files.Create(fileMeta);
            req.SupportsAllDrives = true;
            req.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var created = await req.ExecuteAsync(cancellationToken);
            return MapToCloudMetadata(created);
        }

        public async Task<CloudFileMetadata> CopyTemplateFileAsync(
            string templateFileId,
            string newFileName,
            string parentFolderId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            string folderId = !string.IsNullOrWhiteSpace(parentFolderId)
                ? parentFolderId
                : ConfigurationManager.AppSettings["GoogleDrive:DefaultParentFolderId"];

            var copyMeta = new Google.Apis.Drive.v3.Data.File
            {
                Name = newFileName,
                Parents = !string.IsNullOrWhiteSpace(folderId) ? new[] { folderId } : null
            };

            var copyReq = _driveService.Value.Files.Copy(copyMeta, templateFileId);
            copyReq.SupportsAllDrives = true;
            copyReq.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var copiedFile = await copyReq.ExecuteAsync(cancellationToken);
            return MapToCloudMetadata(copiedFile);
        }

        public async Task<CloudFileMetadata> UpdateFileContentAsync(
            string cloudFileId,
            Stream newContentStream,
            string contentMimeType,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var dummyMeta = new Google.Apis.Drive.v3.Data.File();
            var updateReq = _driveService.Value.Files.Update(dummyMeta, cloudFileId, newContentStream, contentMimeType);
            updateReq.SupportsAllDrives = true;
            updateReq.Fields = "id, name, mimeType, size, md5Checksum, webViewLink, webContentLink";

            var progress = await updateReq.UploadAsync(cancellationToken);
            if (progress.Status != UploadStatus.Completed)
            {
                throw new IOException("Không thể cập nhật nội dung tệp lên Google Drive.", progress.Exception);
            }

            return MapToCloudMetadata(updateReq.ResponseBody);
        }

        // =====================================================================
        // 5. CHANGE PERMISSION: Phân quyền, Hạ quyền AnyoneWithLink & Khóa File
        // =====================================================================
        public async Task<CloudPermissionResult> SetFilePermissionAsync(
            string cloudFileId,
            DrivePermissionRole role,
            string targetEmail = null,
            string existingPermissionId = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            string activePermissionId = existingPermissionId;

            if (role == DrivePermissionRole.Private)
            {
                string permToRevoke = !string.IsNullOrWhiteSpace(existingPermissionId)
                    ? existingPermissionId
                    : PublicLinkPermissionId;

                await RevokePermissionAsync(cloudFileId, permToRevoke, cancellationToken);
                activePermissionId = null;
            }
            else if (role == DrivePermissionRole.AnyoneReader || role == DrivePermissionRole.AnyoneWriter)
            {
                string targetRoleName = (role == DrivePermissionRole.AnyoneWriter) ? "writer" : "reader";

                // Ưu tiên tạo hoặc cập nhật trực tiếp quyền "anyoneWithLink" với AllowFileDiscovery = false
                // Google Drive API v3 tự động ghi đè Role nếu quyền "anyone" đã tồn tại mà không cần Delete trước
                var perm = new Permission
                {
                    Type = "anyone",
                    Role = targetRoleName,
                    AllowFileDiscovery = false
                };

                var createReq = _driveService.Value.Permissions.Create(perm, cloudFileId);
                createReq.SupportsAllDrives = true;
                createReq.Fields = "id";

                var createdPerm = await createReq.ExecuteAsync(cancellationToken);
                activePermissionId = createdPerm.Id ?? PublicLinkPermissionId;
            }
            else if (role == DrivePermissionRole.SpecificUser)
            {
                if (!string.IsNullOrWhiteSpace(existingPermissionId) && existingPermissionId != PublicLinkPermissionId)
                {
                    await RevokePermissionAsync(cloudFileId, existingPermissionId, cancellationToken);
                }

                var perm = new Permission
                {
                    Type = "user",
                    Role = "writer",
                    EmailAddress = targetEmail?.Trim()
                };

                var createReq = _driveService.Value.Permissions.Create(perm, cloudFileId);
                createReq.SupportsAllDrives = true;
                createReq.SendNotificationEmail = false;
                createReq.Fields = "id";

                var createdPerm = await createReq.ExecuteAsync(cancellationToken);
                activePermissionId = createdPerm.Id;
            }

            var meta = await GetFileMetadataAsync(cloudFileId, cancellationToken);

            return new CloudPermissionResult
            {
                PermissionId = activePermissionId,
                AppliedRole = role,
                WebViewLink = meta.WebViewLink,
                EmbedEditUrl = meta.EmbedEditUrl,
                EmbedPreviewUrl = meta.EmbedPreviewUrl
            };
        }

        public async Task<bool> RevokePermissionAsync(
            string cloudFileId,
            string permissionId,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(permissionId)) return false;

            try
            {
                var delReq = _driveService.Value.Permissions.Delete(cloudFileId, permissionId);
                delReq.SupportsAllDrives = true;
                await delReq.ExecuteAsync(cancellationToken);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task SetFileReadOnlyAsync(
            string cloudFileId,
            bool isReadOnly,
            string reason = null,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            var contentRestriction = new ContentRestriction
            {
                ReadOnly__ = isReadOnly,
                Reason = isReadOnly
                    ? (reason ?? "Bài thực hành đã đóng hoặc hết thời gian làm bài.")
                    : null
            };

            var fileUpdateData = new Google.Apis.Drive.v3.Data.File
            {
                ContentRestrictions = new List<ContentRestriction> { contentRestriction }
            };

            var request = _driveService.Value.Files.Update(fileUpdateData, cloudFileId);
            // Vá lỗi quan trọng: Bật SupportsAllDrives = true để khóa được file nằm trên Shared Drive
            request.SupportsAllDrives = true;
            request.Fields = "id";

            await request.ExecuteAsync(cancellationToken);
        }

        #region --- Các hàm phụ trợ nội bộ ---
        private static CloudFileMetadata MapToCloudMetadata(Google.Apis.Drive.v3.Data.File gFile)
        {
            string editUrl;
            string previewUrl;
            BuildEmbedUrls(gFile.Id, gFile.MimeType, gFile.WebViewLink, out editUrl, out previewUrl);

            return new CloudFileMetadata
            {
                CloudFileId = gFile.Id,
                FileName = gFile.Name,
                MimeType = gFile.MimeType,
                SizeBytes = gFile.Size,
                Checksum = gFile.Md5Checksum,
                WebViewLink = gFile.WebViewLink,
                WebContentLink = gFile.WebContentLink,
                EmbedEditUrl = editUrl,
                EmbedPreviewUrl = previewUrl
            };
        }

        private static void BuildEmbedUrls(string fileId, string mimeType, string fallbackWebViewLink, out string editUrl, out string previewUrl)
        {
            if (string.Equals(mimeType, "application/vnd.google-apps.document", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/document/d/{fileId}/edit?usp=sharing";// &rm=minimal"; //đoạn &rm=minimal sẽ ẩn thanh menu trên cùng, nhưng có thể gây lỗi hiển thị với một số tài liệu. Nên tạm thời bỏ ra.
                previewUrl = $"https://docs.google.com/document/d/{fileId}/preview";
                return;
            }

            if (string.Equals(mimeType, "application/vnd.google-apps.spreadsheet", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/spreadsheets/d/{fileId}/edit?usp=sharing";// &rm=minimal";
                previewUrl = $"https://docs.google.com/spreadsheets/d/{fileId}/preview";
                return;
            }

            if (string.Equals(mimeType, "application/vnd.google-apps.presentation", StringComparison.OrdinalIgnoreCase))
            {
                editUrl = $"https://docs.google.com/presentation/d/{fileId}/edit?usp=sharing";// &rm=minimal";
                previewUrl = $"https://docs.google.com/presentation/d/{fileId}/preview";
                return;
            }

            editUrl = fallbackWebViewLink ?? $"https://drive.google.com/file/d/{fileId}/view";
            previewUrl = $"https://drive.google.com/file/d/{fileId}/preview";
        }

        private static string ResolveTargetMimeType(CloudNativeDocType docType, string sourceMime, out bool isNative)
        {
            isNative = true;
            switch (docType)
            {
                case CloudNativeDocType.Document:
                    return "application/vnd.google-apps.document";
                case CloudNativeDocType.Spreadsheet:
                    return "application/vnd.google-apps.spreadsheet";
                case CloudNativeDocType.Presentation:
                    return "application/vnd.google-apps.presentation";
                case CloudNativeDocType.PDF:
                    return "application/pdf";
                case CloudNativeDocType.None:
                    isNative = false;
                    if (string.IsNullOrEmpty(sourceMime) || sourceMime == "application/octet-stream")
                    {
                        return "application/vnd.google-apps.folder";
                    }
                    return sourceMime;
                default:
                    isNative = false;
                    return sourceMime;
            }
        }

        private static void BuildFolderHierarchy(
            IList<Google.Apis.Drive.v3.Data.File> allFolders,
            string currentParentId,
            int level,
            string parentPath,
            IList<CloudFolderItem> outputList)
        {
            var children = allFolders
                .Where(f => f.Parents != null && f.Parents.Contains(currentParentId))
                .OrderBy(f => f.Name);

            foreach (var child in children)
            {
                string indent = level == 0 ? "📁 " : new string('\u00A0', level * 4) + "└── 📁 ";
                string fullPath = string.IsNullOrEmpty(parentPath) ? child.Name : $"{parentPath} / {child.Name}";

                outputList.Add(new CloudFolderItem
                {
                    FolderId = child.Id,
                    FolderName = child.Name,
                    ParentFolderId = currentParentId,
                    DisplayPath = $"{indent}{child.Name} ({fullPath})",
                    Level = level
                });

                BuildFolderHierarchy(allFolders, child.Id, level + 1, fullPath, outputList);
            }
        }
        #endregion
    }
}