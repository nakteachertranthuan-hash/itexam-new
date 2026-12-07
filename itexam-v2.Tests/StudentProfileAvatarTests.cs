using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Controllers;
using itexam_v2.Filters;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services;
using itexam_v2.Services.Admin;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using NUnit.Framework;
using StudentProfileRules = itexam_v2.Services.Auth.AccountProfileRules;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class StudentProfileAvatarTests
    {
        private class FakeR2StorageService : IR2StorageService
        {
            public bool FailUpload { get; set; }
            public List<string> UploadedFolders { get; } = new List<string>();
            public List<string> UploadedKeys { get; } = new List<string>();
            public List<string> DeletedKeys { get; } = new List<string>();
            private int _counter;

            public Task<string> UploadBytesAsync(byte[] content, string contentType, string extension,
                string parentFolder = "avatars", string fileLabel = "avatar")
            {
                if (FailUpload)
                {
                    throw new InvalidOperationException("Simulated R2 outage");
                }

                _counter++;
                UploadedFolders.Add(parentFolder);
                string key = $"{parentFolder}/test_{_counter}{extension}";
                UploadedKeys.Add(key);
                return Task.FromResult(key);
            }

            public Task<R2UploadService.FileDownloadResult> DownloadFileFromR2WithMetadata(string fileName)
            {
                return Task.FromResult(new R2UploadService.FileDownloadResult
                {
                    FileContent = new byte[] { 1, 2, 3 },
                    ContentType = "image/jpeg",
                    OriginalFileName = "avatar.jpg"
                });
            }

            public Task DeleteFilesAsync(List<string> keys)
            {
                if (keys != null)
                {
                    DeletedKeys.AddRange(keys);
                }
                return Task.CompletedTask;
            }
        }

        private static byte[] CreateTestImageBytes(int width, int height, ImageFormat format, bool attachFakeGpsExif = false)
        {
            using (var bmp = new Bitmap(width, height))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.CornflowerBlue);
                }

                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, format);
                    byte[] raw = ms.ToArray();

                    if (attachFakeGpsExif && format.Equals(ImageFormat.Jpeg) && raw.Length > 2)
                    {
                        // Inject a JPEG APP1 EXIF segment containing GPS marker text right after SOI (FF D8)
                        byte[] payload = Encoding.ASCII.GetBytes("Exif\0\0FAKE-GPS-10.762622,106.660172");
                        int segLen = payload.Length + 2;
                        using (var outMs = new MemoryStream())
                        {
                            outMs.Write(raw, 0, 2); // FF D8
                            outMs.WriteByte(0xFF);
                            outMs.WriteByte(0xE1); // APP1
                            outMs.WriteByte((byte)((segLen >> 8) & 0xFF));
                            outMs.WriteByte((byte)(segLen & 0xFF));
                            outMs.Write(payload, 0, payload.Length);
                            outMs.Write(raw, 2, raw.Length - 2);
                            return outMs.ToArray();
                        }
                    }

                    return raw;
                }
            }
        }

        #region AvatarImageProcessor Tests

        [Test]
        public void ValidateAndProcess_LargeJpegWithGpsExif_ResizesAndStripsMetadata()
        {
            byte[] input = CreateTestImageBytes(1200, 800, ImageFormat.Jpeg, attachFakeGpsExif: true);
            Assert.That(Encoding.ASCII.GetString(input), Does.Contain("FAKE-GPS-"));

            var result = AvatarImageProcessor.ValidateAndProcess(input);

            Assert.That(result.IsSuccess, Is.True, result.Message);
            Assert.That(result.Data.ContentType, Is.EqualTo("image/jpeg"));
            Assert.That(result.Data.Extension, Is.EqualTo(".jpg"));
            Assert.That(result.Data.Width, Is.LessThanOrEqualTo(AvatarImageProcessor.MaxAvatarDimension));
            Assert.That(result.Data.Height, Is.LessThanOrEqualTo(AvatarImageProcessor.MaxAvatarDimension));
            Assert.That(result.Data.Width, Is.EqualTo(512));
            Assert.That(result.Data.Height, Is.EqualTo(341));
            Assert.That(Encoding.ASCII.GetString(result.Data.Content), Does.Not.Contain("FAKE-GPS-"),
                "EXIF/GPS payload must be stripped when re-encoding avatar.");
        }

        [Test]
        public void ValidateAndProcess_ValidPng_PreservesPngFormatAndResizes()
        {
            byte[] input = CreateTestImageBytes(640, 640, ImageFormat.Png);

            var result = AvatarImageProcessor.ValidateAndProcess(input);

            Assert.That(result.IsSuccess, Is.True, result.Message);
            Assert.That(result.Data.ContentType, Is.EqualTo("image/png"));
            Assert.That(result.Data.Extension, Is.EqualTo(".png"));
            Assert.That(result.Data.Width, Is.EqualTo(512));
            Assert.That(result.Data.Height, Is.EqualTo(512));
        }

        [Test]
        public void ValidateAndProcess_FakeTextFileDisguisedAsImage_IsRejected()
        {
            byte[] htmlPayload = Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>");

            var result = AvatarImageProcessor.ValidateAndProcess(htmlPayload);

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Does.Contain("JPG").And.Contain("PNG"));
        }

        [Test]
        public void ValidateAndProcess_CorruptedJpegMagicBytes_IsRejected()
        {
            byte[] corrupted = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x01, 0x02, 0x03, 0x04 };

            var result = AvatarImageProcessor.ValidateAndProcess(corrupted);

            Assert.That(result.IsSuccess, Is.False);
        }

        [Test]
        public void ValidateAndProcess_Exceeds2MbLimit_IsRejected()
        {
            byte[] oversized = new byte[AvatarImageProcessor.MaxAvatarBytes + 1];
            oversized[0] = 0xFF;
            oversized[1] = 0xD8;
            oversized[2] = 0xFF;

            var result = AvatarImageProcessor.ValidateAndProcess(oversized);

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Does.Contain("2 MB"));
        }

        [Test]
        public void ValidateAndProcess_PngHeaderDecompressionBomb_IsRejectedBeforeDecode()
        {
            // Minimal PNG signature + IHDR claiming 20000x20000 pixels (no pixel payload needed)
            byte[] bombPng = new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D,
                (byte)'I', (byte)'H', (byte)'D', (byte)'R',
                0x00, 0x00, 0x4E, 0x20, // width = 20000
                0x00, 0x00, 0x4E, 0x20, // height = 20000
                0x08, 0x02, 0x00, 0x00, 0x00
            };

            var result = AvatarImageProcessor.ValidateAndProcess(bombPng);

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Does.Contain("Kích thước ảnh"));
        }

        [Test]
        public void ValidateAndProcess_JpegHeaderExceedingPixelCap_IsRejectedBeforeDecode()
        {
            // SOI + SOF0 claiming 6000x6000 = 36 MP (> 25 MP cap)
            byte[] bombJpeg = new byte[]
            {
                0xFF, 0xD8,
                0xFF, 0xC0, 0x00, 0x0B, 0x08,
                0x17, 0x70, // height = 6000
                0x17, 0x70, // width = 6000
                0x01, 0x01, 0x11, 0x00,
                0xFF, 0xD9
            };

            var result = AvatarImageProcessor.ValidateAndProcess(bombJpeg);

            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Message, Does.Contain("Kích thước ảnh"));
        }

        [Test]
        public void GetInitials_HandlesVietnameseNamesAndFallback()
        {
            Assert.That(AvatarImageProcessor.GetInitials("Nguyễn Minh Anh", "anhnm"), Is.EqualTo("NA"));
            Assert.That(AvatarImageProcessor.GetInitials("Linh", "linh01"), Is.EqualTo("LI"));
            Assert.That(AvatarImageProcessor.GetInitials("A", "a01"), Is.EqualTo("A"));
            Assert.That(AvatarImageProcessor.GetInitials("", "hs001"), Is.EqualTo("HS"));
            Assert.That(AvatarImageProcessor.GetInitials(null, null), Is.EqualTo("HS"));
        }

        #endregion

        #region Password Rules Tests

        [Test]
        public void ApplyLocalPasswordChange_ValidCurrentPassword_UpdatesHashAndRotatesSecurityStamp()
        {
            var user = new AppUser
            {
                Id = 10,
                Username = "hs10",
                Role = UserRole.Student,
                IsActive = true,
                PasswordHash = PasswordHasherHelper.HashPassword("OldPass123"),
                SecurityStamp = "old-stamp"
            };

            var res = StudentProfileRules.ApplyLocalPasswordChange(user, "OldPass123", "NewPass456", "NewPass456");

            Assert.That(res.IsSuccess, Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("NewPass456", user.PasswordHash), Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("OldPass123", user.PasswordHash), Is.False);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo("old-stamp"));
        }

        [Test]
        public void ApplyLocalPasswordChange_WrongCurrentPassword_Fails()
        {
            string originalHash = PasswordHasherHelper.HashPassword("CorrectPass1");
            var user = new AppUser
            {
                IsActive = true,
                PasswordHash = originalHash,
                SecurityStamp = "stamp-1"
            };

            var res = StudentProfileRules.ApplyLocalPasswordChange(user, "WrongPassword", "NewPass456", "NewPass456");

            Assert.That(res.IsSuccess, Is.False);
            Assert.That(user.PasswordHash, Is.EqualTo(originalHash));
            Assert.That(user.SecurityStamp, Is.EqualTo("stamp-1"));
        }

        [Test]
        public void ApplyLocalPasswordChange_GoogleOnlyUserWithoutLocalPassword_Fails()
        {
            var user = new AppUser
            {
                IsActive = true,
                PasswordHash = null,
                SecurityStamp = "stamp-google"
            };

            var res = StudentProfileRules.ApplyLocalPasswordChange(user, "anything", "NewPass456", "NewPass456");

            Assert.That(res.IsSuccess, Is.False);
        }

        [Test]
        public void ApplyInitialLocalPassword_GoogleOnlyUser_SucceedsWithoutCurrentOrGooglePassword()
        {
            var user = new AppUser
            {
                IsActive = true,
                PasswordHash = null,
                SecurityStamp = "stamp-google"
            };

            var res = StudentProfileRules.ApplyInitialLocalPassword(user, "LocalPass123", "LocalPass123");

            Assert.That(res.IsSuccess, Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("LocalPass123", user.PasswordHash), Is.True);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo("stamp-google"));
        }

        [Test]
        public void ApplyInitialLocalPassword_AlreadyHasLocalPassword_Fails()
        {
            var user = new AppUser
            {
                IsActive = true,
                PasswordHash = PasswordHasherHelper.HashPassword("Existing123"),
                SecurityStamp = "stamp-1"
            };

            var res = StudentProfileRules.ApplyInitialLocalPassword(user, "AnotherPass456", "AnotherPass456");

            Assert.That(res.IsSuccess, Is.False);
        }

        #endregion

        #region Ownership & R2 Avatar Transaction Tests

        [Test]
        public void CanOwnProfile_OnlyAllowsMatchingActiveStudent()
        {
            var studentSession = new UserSessionModel { UserId = 42, Role = UserRole.Student };
            var otherStudentSession = new UserSessionModel { UserId = 99, Role = UserRole.Student };
            var teacherSession = new UserSessionModel { UserId = 42, Role = UserRole.Teacher };

            var student = new AppUser { Id = 42, Role = UserRole.Student, IsActive = true };
            var inactiveStudent = new AppUser { Id = 42, Role = UserRole.Student, IsActive = false };
            var teacher = new AppUser { Id = 42, Role = UserRole.Teacher, IsActive = true };
            var admin = new AppUser { Id = 42, Role = UserRole.Admin, IsActive = true };

            Assert.That(StudentProfileRules.CanOwnProfile(student, studentSession), Is.True);
            Assert.That(StudentProfileRules.CanOwnProfile(student, otherStudentSession), Is.False);
            Assert.That(StudentProfileRules.CanOwnProfile(student, teacherSession), Is.False);
            Assert.That(StudentProfileRules.CanOwnProfile(inactiveStudent, studentSession), Is.False);
            Assert.That(StudentProfileRules.CanOwnProfile(teacher, studentSession), Is.False);
            Assert.That(StudentProfileRules.CanOwnProfile(admin, studentSession), Is.False);
            Assert.That(StudentProfileRules.CanOwnProfile(null, studentSession), Is.False);
        }

        [Test]
        public void IsAllowedAvatarVersion_RejectsCopiedVersionFromAnotherStudent()
        {
            string studentAKey = "avatars/students/1/a1b2c3.jpg";
            string studentBKey = "avatars/students/2/z9y8x7.jpg";
            string studentAVersion = StudentProfileRules.AvatarVersionFor(studentAKey);
            string studentBVersion = StudentProfileRules.AvatarVersionFor(studentBKey);

            Assert.That(StudentProfileRules.IsAllowedAvatarVersion(studentAKey, null), Is.True);
            Assert.That(StudentProfileRules.IsAllowedAvatarVersion(studentAKey, studentAVersion), Is.True);
            Assert.That(StudentProfileRules.IsAllowedAvatarVersion(studentAKey, studentBVersion), Is.False,
                "Copying another student's avatar URL version token must be denied.");
        }

        [Test]
        public async Task ReplaceAvatarCoreAsync_Success_UploadsToStudentFolderSavesAndDeletesOldKey()
        {
            var fakeR2 = new FakeR2StorageService();
            var student = new AppUser
            {
                Id = 7,
                Role = UserRole.Student,
                IsActive = true,
                AvatarKey = "avatars/students/7/old_avatar.jpg"
            };
            byte[] jpegBytes = CreateTestImageBytes(300, 300, ImageFormat.Jpeg);

            var res = await StudentProfileRules.ReplaceAvatarCoreAsync(
                student,
                jpegBytes,
                fakeR2,
                () => Task.CompletedTask);

            Assert.That(res.IsSuccess, Is.True);
            Assert.That(fakeR2.UploadedFolders, Is.EqualTo(new[] { "avatars/students/7" }));
            Assert.That(student.AvatarKey, Is.EqualTo(fakeR2.UploadedKeys[0]));
            Assert.That(fakeR2.DeletedKeys, Is.EqualTo(new[] { "avatars/students/7/old_avatar.jpg" }));
        }

        [Test]
        public async Task ReplaceAvatarCoreAsync_DbSaveFails_KeepsOldAvatarAndCleansUpNewR2Object()
        {
            var fakeR2 = new FakeR2StorageService();
            string oldKey = "avatars/students/7/old_avatar.jpg";
            var student = new AppUser
            {
                Id = 7,
                Role = UserRole.Student,
                IsActive = true,
                AvatarKey = oldKey
            };
            byte[] jpegBytes = CreateTestImageBytes(300, 300, ImageFormat.Jpeg);

            var res = await StudentProfileRules.ReplaceAvatarCoreAsync(
                student,
                jpegBytes,
                fakeR2,
                () => Task.FromException(new InvalidOperationException("Simulated DB failure")));

            Assert.That(res.IsSuccess, Is.False);
            Assert.That(student.AvatarKey, Is.EqualTo(oldKey), "Old avatar key must be preserved when DB save fails.");
            Assert.That(fakeR2.DeletedKeys, Is.EqualTo(new[] { fakeR2.UploadedKeys[0] }),
                "Newly uploaded orphan object must be deleted on DB save failure.");
            Assert.That(fakeR2.DeletedKeys, Does.Not.Contain(oldKey));
        }

        [Test]
        public async Task ReplaceAvatarCoreAsync_R2UploadFails_KeepsOldAvatarAndDoesNotSaveDb()
        {
            var fakeR2 = new FakeR2StorageService { FailUpload = true };
            string oldKey = "avatars/students/7/old_avatar.jpg";
            var student = new AppUser
            {
                Id = 7,
                Role = UserRole.Student,
                IsActive = true,
                AvatarKey = oldKey
            };
            bool saveCalled = false;
            byte[] jpegBytes = CreateTestImageBytes(300, 300, ImageFormat.Jpeg);

            var res = await StudentProfileRules.ReplaceAvatarCoreAsync(
                student,
                jpegBytes,
                fakeR2,
                () => { saveCalled = true; return Task.CompletedTask; });

            Assert.That(res.IsSuccess, Is.False);
            Assert.That(saveCalled, Is.False);
            Assert.That(student.AvatarKey, Is.EqualTo(oldKey));
            Assert.That(fakeR2.DeletedKeys, Is.Empty);
        }

        [Test]
        public async Task RemoveAvatarCoreAsync_Success_ClearsKeyAndDeletesFromR2()
        {
            var fakeR2 = new FakeR2StorageService();
            string oldKey = "avatars/students/7/old_avatar.jpg";
            var student = new AppUser
            {
                Id = 7,
                Role = UserRole.Student,
                IsActive = true,
                AvatarKey = oldKey
            };

            var res = await StudentProfileRules.RemoveAvatarCoreAsync(
                student,
                fakeR2,
                () => Task.CompletedTask);

            Assert.That(res.IsSuccess, Is.True);
            Assert.That(student.AvatarKey, Is.Null);
            Assert.That(fakeR2.DeletedKeys, Is.EqualTo(new[] { oldKey }));
        }

        [Test]
        public async Task RemoveAvatarCoreAsync_DbSaveFails_RestoresOldKeyAndDoesNotDeleteFromR2()
        {
            var fakeR2 = new FakeR2StorageService();
            string oldKey = "avatars/students/7/old_avatar.jpg";
            var student = new AppUser
            {
                Id = 7,
                Role = UserRole.Student,
                IsActive = true,
                AvatarKey = oldKey
            };

            var res = await StudentProfileRules.RemoveAvatarCoreAsync(
                student,
                fakeR2,
                () => Task.FromException(new InvalidOperationException("DB error")));

            Assert.That(res.IsSuccess, Is.False);
            Assert.That(student.AvatarKey, Is.EqualTo(oldKey));
            Assert.That(fakeR2.DeletedKeys, Is.Empty);
        }

        [Test]
        public async Task CleanupDeletedUserAvatarAsync_DeletesAvatarKeyFromR2()
        {
            var fakeR2 = new FakeR2StorageService();
            string avatarKey = "avatars/students/7/profile.jpg";

            await AdminManageService.CleanupDeletedUserAvatarAsync(avatarKey, () => fakeR2);

            Assert.That(fakeR2.DeletedKeys, Is.EqualTo(new[] { avatarKey }));
        }

        [Test]
        public async Task CleanupDeletedUserAvatarAsync_NoAvatarKey_DoesNotResolveR2Factory()
        {
            bool factoryCalled = false;

            await AdminManageService.CleanupDeletedUserAvatarAsync(null, () => { factoryCalled = true; return null; });
            await AdminManageService.CleanupDeletedUserAvatarAsync("   ", () => { factoryCalled = true; return null; });

            Assert.That(factoryCalled, Is.False);
        }

        [Test]
        public void CleanupDeletedUserAvatarAsync_R2FactoryThrows_SwallowsException()
        {
            Assert.DoesNotThrowAsync(async () =>
                await AdminManageService.CleanupDeletedUserAvatarAsync(
                    "avatars/students/7/profile.jpg",
                    () => throw new InvalidOperationException("Missing R2 credentials")));
        }

        #endregion

        #region Controller Security Attribute Tests

        [TestCase(nameof(AccountController.TeacherProfile), typeof(HttpGetAttribute))]
        [TestCase(nameof(AccountController.TeacherAvatar), typeof(HttpGetAttribute))]
        [TestCase(nameof(AccountController.UploadTeacherAvatar), typeof(HttpPostAttribute))]
        [TestCase(nameof(AccountController.RemoveTeacherAvatar), typeof(HttpPostAttribute))]
        [TestCase(nameof(AccountController.ChangeTeacherPassword), typeof(HttpPostAttribute))]
        [TestCase(nameof(AccountController.SetTeacherLocalPassword), typeof(HttpPostAttribute))]
        public void TeacherProfileActions_AreTeacherOnlyAndProtectPosts(string actionName, Type httpVerb)
        {
            var method = typeof(AccountController).GetMethod(actionName);
            Assert.That(method.GetCustomAttribute(httpVerb), Is.Not.Null);
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            var roles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(roles.GetValue(auth), Is.EqualTo(new[] { UserRole.Teacher }));
            Assert.That(auth.VerifyWithDatabase, Is.True);
            Assert.That(method.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Null);
            if (httpVerb == typeof(HttpPostAttribute))
            {
                Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            }
        }

        [TestCase(UserRole.Teacher, 7, true, true)]
        [TestCase(UserRole.Teacher, 8, true, false)]
        [TestCase(UserRole.Teacher, 7, false, false)]
        [TestCase(UserRole.Student, 7, true, false)]
        [TestCase(UserRole.Admin, 7, true, false)]
        public void TeacherProfileOwnership_RequiresMatchingActiveTeacher(UserRole role, int id, bool active, bool allowed)
        {
            var user = new AppUser { Id = 7, Role = UserRole.Teacher, IsActive = active };
            var session = new UserSessionModel { UserId = id, Role = role };
            Assert.That(AccountProfileRules.CanOwnProfile(user, session, UserRole.Teacher), Is.EqualTo(allowed));
        }

        [TestCase(UserRole.Admin, null, 7, true, true)]
        [TestCase(UserRole.Admin, 3, 7, true, true)]
        [TestCase(UserRole.Admin, null, 8, true, false)]
        [TestCase(UserRole.Admin, 3, 7, false, false)]
        [TestCase(UserRole.Teacher, 3, 7, true, false)]
        public void AdminPasswordChange_RequiresMatchingActiveAdmin(UserRole sessionRole, int? schoolId, int sessionUserId, bool active, bool allowed)
        {
            var admin = new AppUser { Id = 7, Role = UserRole.Admin, SchoolId = schoolId, IsActive = active };
            var session = new UserSessionModel { UserId = sessionUserId, Role = sessionRole, SchoolId = schoolId };

            Assert.That(AccountProfileRules.CanChangeOwnPassword(admin, session, UserRole.Admin), Is.EqualTo(allowed));
            Assert.That(AccountProfileRules.CanOwnProfile(admin, session, UserRole.Admin), Is.False);
        }

        [Test]
        public void ChangeAdminPassword_IsAdminOnlyPostWithCsrfAndChangesOnlyThePassword()
        {
            var method = typeof(AccountController).GetMethod(nameof(AccountController.ChangeAdminPassword));
            Assert.That(method.GetParameters().Select(p => p.ParameterType), Is.EqualTo(new[] { typeof(ChangePasswordViewModel) }));
            Assert.That(method.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);
            var auth = method.GetCustomAttribute<CustomAuthAttribute>();
            var roles = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(roles.GetValue(auth), Is.EqualTo(new[] { UserRole.Admin }));
            Assert.That(auth.VerifyWithDatabase, Is.True);

            var admin = new AppUser
            {
                Id = 7,
                Role = UserRole.Admin,
                Username = "admin_truong",
                FullName = "Admin Trường",
                SchoolId = 3,
                IsActive = true,
                PasswordHash = PasswordHasherHelper.HashPassword("OldPass123")
            };
            var oldStamp = admin.SecurityStamp;

            var wrong = AccountProfileRules.ApplyLocalPasswordChange(admin, "Sai123", "NewPass456", "NewPass456");
            Assert.That(wrong.IsSuccess, Is.False);
            Assert.That(PasswordHasherHelper.VerifyPassword("OldPass123", admin.PasswordHash), Is.True);

            var changed = AccountProfileRules.ApplyLocalPasswordChange(admin, "OldPass123", "NewPass456", "NewPass456");
            Assert.That(changed.IsSuccess, Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("NewPass456", admin.PasswordHash), Is.True);
            Assert.That(admin.SecurityStamp, Is.Not.EqualTo(oldStamp));
            Assert.That(admin.Username, Is.EqualTo("admin_truong"));
            Assert.That(admin.FullName, Is.EqualTo("Admin Trường"));
            Assert.That(admin.SchoolId, Is.EqualTo(3));
        }

        private static AppUser CreateTeacher()
        {
            return new AppUser
            {
                Id = 7,
                Role = UserRole.Teacher,
                FullName = "Cô Thu",
                SchoolId = 1,
                School = new School { Id = 1, SchoolName = "Trường THCS A" },
                SubjectId = 1,
                Subject = new Subject { Id = 1, SubjectName = "Tin học" }
            };
        }

        [Test]
        public void TeacherProfile_DisplaysDisplayNameSchoolAndActiveAssignments()
        {
            var teacher = CreateTeacher();
            var assignments = new[]
            {
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "7A" }, Subject = teacher.Subject },
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "7A" }, Subject = new Subject { SubjectName = "Toán" } },
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "6A" }, Subject = teacher.Subject },
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 2, ClassName = "7B" }, Subject = new Subject { SubjectName = "Lý" } },
                new TeacherClassAssignment { TeacherId = 8, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "7C" } },
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "7D", IsActive = false } },
                new TeacherClassAssignment { TeacherId = 7, SchoolClass = new SchoolClass { SchoolId = 1, ClassName = "7E" }, IsActive = false }
            };

            var activeAssignments = AccountProfileRules.ActiveTeacherAssignments(assignments.AsQueryable(), teacher.Id, teacher.SchoolId.Value);
            var profile = AccountProfileRules.BuildProfile(teacher, activeAssignments);

            Assert.That(profile.IsTeacher, Is.True);
            Assert.That(profile.FullName, Is.EqualTo("Cô Thu"));
            Assert.That(profile.SchoolName, Is.EqualTo("Trường THCS A"));
            Assert.That(profile.AssignedClasses, Is.EqualTo(new[] { "6A", "7A" }));
            Assert.That(profile.AssignedSubjects, Is.EquivalentTo(new[] { "Tin học", "Toán" }));
        }

        [TestCase("OldPass123", true)]
        [TestCase("WrongPassword", false)]
        public void TeacherPasswordPost_ChangesOnlyPasswordWithValidCurrentPassword(string currentPassword, bool succeeds)
        {
            var teacher = CreateTeacher();
            teacher.PasswordHash = PasswordHasherHelper.HashPassword("OldPass123");
            var oldStamp = teacher.SecurityStamp;
            var form = new NameValueCollection
            {
                { "CurrentPassword", currentPassword },
                { "NewPassword", "NewPass456" },
                { "ConfirmPassword", "NewPass456" },
                { "FullName", "Tên bị sửa" },
                { "SchoolId", "55" },
                { "ClassId", "56" },
                { "SubjectId", "57" },
                { "TeacherAssignments[0].ClassId", "58" },
                { "TeacherAssignments[0].SubjectId", "59" }
            };
            var inputType = typeof(AccountController).GetMethod(nameof(AccountController.ChangeTeacherPassword)).GetParameters().Single().ParameterType;
            var binding = new ModelBindingContext
            {
                ModelMetadata = ModelMetadataProviders.Current.GetMetadataForType(null, inputType),
                ValueProvider = new NameValueCollectionValueProvider(form, CultureInfo.InvariantCulture)
            };
            var model = (ChangePasswordViewModel)new DefaultModelBinder().BindModel(new ControllerContext(), binding);

            var result = AccountProfileRules.ApplyLocalPasswordChange(teacher, model.CurrentPassword, model.NewPassword, model.ConfirmPassword);

            Assert.That(result.IsSuccess, Is.EqualTo(succeeds));
            Assert.That(PasswordHasherHelper.VerifyPassword(succeeds ? "NewPass456" : "OldPass123", teacher.PasswordHash), Is.True);
            Assert.That(teacher.SecurityStamp != oldStamp, Is.EqualTo(succeeds));
            Assert.That(teacher.FullName, Is.EqualTo("Cô Thu"));
            Assert.That(teacher.SchoolId, Is.EqualTo(1));
            Assert.That(teacher.ClassId, Is.Null);
            Assert.That(teacher.SubjectId, Is.EqualTo(1));
            Assert.That(teacher.TeacherAssignments, Is.Empty);
        }

        [Test]
        public async Task TeacherAvatarPost_ReplacesAndRemovesOnlyTheTeachersAvatar()
        {
            Assert.That(typeof(AccountController).GetMethod(nameof(AccountController.UploadTeacherAvatar)).GetParameters()
                .Select(p => p.ParameterType), Is.EqualTo(new[] { typeof(HttpPostedFileBase) }));
            Assert.That(typeof(AccountController).GetMethod(nameof(AccountController.RemoveTeacherAvatar)).GetParameters(), Is.Empty);
            Assert.That(typeof(AccountController).GetMethod(nameof(AccountController.SetTeacherLocalPassword)).GetParameters()
                .Select(p => p.ParameterType), Is.EqualTo(new[] { typeof(SetLocalPasswordViewModel) }));

            var teacher = CreateTeacher();
            var storage = new FakeR2StorageService();
            var previousKey = teacher.AvatarKey = "avatars/teachers/7/old.jpg";
            var persistedKeys = new List<string>();
            Func<Task> persist = () => { persistedKeys.Add(teacher.AvatarKey); return Task.CompletedTask; };
            var jpeg = CreateTestImageBytes(300, 300, ImageFormat.Jpeg);

            var replaced = await AccountProfileRules.ReplaceAvatarCoreAsync(teacher, jpeg, storage, persist, UserRole.Teacher);
            Assert.That(replaced.IsSuccess, Is.True);
            Assert.That(storage.UploadedFolders, Is.EqualTo(new[] { "avatars/teachers/7" }));
            Assert.That(teacher.AvatarKey, Is.EqualTo(storage.UploadedKeys.Single()));
            Assert.That(AccountProfileRules.IsAllowedAvatarVersion(teacher.AvatarKey, AccountProfileRules.AvatarVersionFor(previousKey)), Is.False);
            var removed = await AccountProfileRules.RemoveAvatarCoreAsync(teacher, storage, persist, UserRole.Teacher);

            Assert.That(removed.IsSuccess, Is.True);
            Assert.That(teacher.AvatarKey, Is.Null);
            Assert.That(persistedKeys, Is.EqualTo(new[] { storage.UploadedKeys.Single(), null }));
            Assert.That(storage.DeletedKeys, Is.EqualTo(new[] { previousKey, storage.UploadedKeys.Single() }));
            Assert.That(teacher.FullName, Is.EqualTo("Cô Thu"));
            Assert.That(teacher.SchoolId, Is.EqualTo(1));
            Assert.That(teacher.ClassId, Is.Null);
            Assert.That(teacher.SubjectId, Is.EqualTo(1));
            Assert.That(teacher.TeacherAssignments, Is.Empty);
        }

        [TestCase(nameof(AccountController.Profile), typeof(HttpGetAttribute), false)]
        [TestCase(nameof(AccountController.MyAvatar), typeof(HttpGetAttribute), false)]
        [TestCase(nameof(AccountController.UploadAvatar), typeof(HttpPostAttribute), true)]
        [TestCase(nameof(AccountController.RemoveAvatar), typeof(HttpPostAttribute), true)]
        [TestCase(nameof(AccountController.ChangePassword), typeof(HttpPostAttribute), true)]
        [TestCase(nameof(AccountController.SetLocalPassword), typeof(HttpPostAttribute), true)]
        public void AccountController_ProfileActions_EnforceStudentOnlyAuthAndCsrf(
            string actionName, Type expectedHttpVerbAttr, bool expectAntiForgery)
        {
            MethodInfo method = typeof(AccountController).GetMethod(
                actionName,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            Assert.That(method, Is.Not.Null, $"Action AccountController.{actionName} must exist.");

            var authAttr = method.GetCustomAttribute<CustomAuthAttribute>();
            Assert.That(authAttr, Is.Not.Null, $"{actionName} must have [CustomAuth].");

            var rolesField = typeof(CustomAuthAttribute).GetField("_allowedRoles", BindingFlags.NonPublic | BindingFlags.Instance);
            var allowedRoles = (UserRole[])rolesField.GetValue(authAttr);
            Assert.That(allowedRoles, Is.EqualTo(new[] { UserRole.Student }),
                $"{actionName} must be restricted to Student role only.");
            Assert.That(authAttr.VerifyWithDatabase, Is.True,
                $"{actionName} must verify session ownership against the database.");

            Assert.That(method.GetCustomAttribute(expectedHttpVerbAttr), Is.Not.Null,
                $"{actionName} must declare [{expectedHttpVerbAttr.Name}].");

            var antiForgery = method.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>();
            if (expectAntiForgery)
            {
                Assert.That(antiForgery, Is.Not.Null, $"{actionName} must declare [ValidateAntiForgeryToken].");
            }
        }

        [TestCase(typeof(ChangePasswordViewModel), nameof(ChangePasswordViewModel.CurrentPassword))]
        [TestCase(typeof(ChangePasswordViewModel), nameof(ChangePasswordViewModel.NewPassword))]
        [TestCase(typeof(ChangePasswordViewModel), nameof(ChangePasswordViewModel.ConfirmPassword))]
        [TestCase(typeof(SetLocalPasswordViewModel), nameof(SetLocalPasswordViewModel.NewPassword))]
        [TestCase(typeof(SetLocalPasswordViewModel), nameof(SetLocalPasswordViewModel.ConfirmPassword))]
        public void PasswordViewModels_AllowHtmlPunctuationInPasswords(Type modelType, string propertyName)
        {
            PropertyInfo prop = modelType.GetProperty(propertyName);
            Assert.That(prop, Is.Not.Null);
            Assert.That(prop.GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null,
                $"{modelType.Name}.{propertyName} must have [AllowHtml] so passwords containing '<a' are not rejected by MVC request validation.");
        }

        #endregion
    }
}
