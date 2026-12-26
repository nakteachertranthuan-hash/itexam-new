using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Mvc;
using System.Web.Routing;
using itexam_v2.Common.Enums;
using itexam_v2.Controllers;
using itexam_v2.Helpers.Security;
using itexam_v2.Models.Auth;
using itexam_v2.Models.Entities;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Email;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace itexam_v2.Tests
{
    [TestFixture]
    public class PasswordResetTests
    {
        private static AppUser CreateUser(int id, string username, string email, bool isActive = true, string googleEmail = null)
        {
            var user = new AppUser
            {
                Id = id,
                Username = username,
                Email = email,
                FullName = "Nguyễn Văn A",
                IsActive = isActive,
                Role = UserRole.Student,
                SecurityStamp = "old-stamp"
            };

            if (googleEmail != null)
            {
                user.UserLogins.Add(new UserLogin
                {
                    UserId = id,
                    Provider = AuthProviderType.Google,
                    ProviderKey = "google-sub-" + id,
                    ProviderEmail = googleEmail
                });
            }

            return user;
        }

        private class FakeHttpMessageHandler : HttpMessageHandler
        {
            public HttpRequestMessage LastRequest { get; private set; }
            public string LastBody { get; private set; }
            public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
            public string ResponseBody { get; set; } = "{\"id\":\"msg-1\"}";

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                LastRequest = request;
                LastBody = request.Content != null ? await request.Content.ReadAsStringAsync() : null;
                return new HttpResponseMessage(StatusCode)
                {
                    Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json")
                };
            }
        }

        [TestCase("/TeacherDashboard", "/TeacherDashboard")]
        [TestCase("//external.example", null)]
        public void ExpiredLoginForm_RedirectsWithNoticeAndOnlyLocalReturnUrl(string returnUrl, string expected)
        {
            var request = new ExpiredFormRequest();
            request.Values.Form["ReturnUrl"] = returnUrl;
            var context = CreateExpiredFormContext(request);

            new ExpiredFormFilter().OnException(context);

            Assert.That(context.ExceptionHandled, Is.True);
            Assert.That(context.HttpContext.Response.Headers[ExpiredFormFilter.ResponseHeader], Is.Null);
            Assert.That(context.Controller.TempData[ExpiredFormFilter.NoticeKey], Is.EqualTo(ExpiredFormFilter.Notice));
            var redirect = (RedirectToRouteResult)context.Result;
            Assert.That(redirect.RouteValues["controller"], Is.EqualTo("Account"));
            Assert.That(redirect.RouteValues["action"], Is.EqualTo("Login"));
            Assert.That(redirect.RouteValues["returnUrl"], Is.EqualTo(expected));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExpiredJsonForm_ReturnsFriendlyFailureWithoutIisReplacement(bool useAjaxHeader)
        {
            var request = new ExpiredFormRequest();
            if (useAjaxHeader) request.Headers["X-Requested-With"] = "XMLHttpRequest";
            else request.AcceptsJson = true;
            var context = CreateExpiredFormContext(request, "GoogleLogin");

            new ExpiredFormFilter().OnException(context);

            Assert.That(context.ExceptionHandled, Is.True);
            Assert.That(context.HttpContext.Response.StatusCode, Is.EqualTo(400));
            Assert.That(context.HttpContext.Response.Headers[ExpiredFormFilter.ResponseHeader], Is.EqualTo("1"));
            Assert.That(context.HttpContext.Response.TrySkipIisCustomErrors, Is.True);
            var failure = (itexam_v2.Common.Models.model_Result<object>)((JsonResult)context.Result).Data;
            Assert.That(failure.IsSuccess, Is.False);
            Assert.That(failure.Message, Is.EqualTo(ExpiredFormFilter.Notice));
        }

        [TestCase("https://school.test/Account/Activate", "/Account/Activate")]
        [TestCase("https://external.example/Account/Activate", null)]
        public void ExpiredOtherForm_RedirectsOnlyToSameOrigin(string referrer, string expected)
        {
            var context = CreateExpiredFormContext(new ExpiredFormRequest { Referrer = new Uri(referrer) }, "Activate");
            new ExpiredFormFilter().OnException(context);

            Assert.That(context.ExceptionHandled, Is.True);
            if (expected != null)
                Assert.That(((RedirectResult)context.Result).Url, Is.EqualTo(expected));
            else
            {
                Assert.That(context.HttpContext.Response.StatusCode, Is.EqualTo(400));
                Assert.That(((ContentResult)context.Result).Content, Is.EqualTo(ExpiredFormFilter.Notice));
            }
        }

        private static ExceptionContext CreateExpiredFormContext(ExpiredFormRequest request, string action = "Login")
        {
            var route = new RouteData();
            route.Values["controller"] = "Account";
            route.Values["action"] = action;
            var controller = new ExpiredFormController();
            return new ExceptionContext(new ControllerContext(new ExpiredFormContext(request), route, controller),
                new HttpAntiForgeryException("internal validation detail"));
        }

        private sealed class ExpiredFormController : Controller { }

        private sealed class ExpiredFormContext : HttpContextBase
        {
            public ExpiredFormContext(HttpRequestBase request) { Request = request; }
            public override HttpRequestBase Request { get; }
            public override HttpResponseBase Response { get; } = new ExpiredFormResponse();
        }

        private sealed class ExpiredFormRequest : HttpRequestBase
        {
            internal ExpiredFormValues Values { get; } = new ExpiredFormValues();
            internal Uri Referrer { get; set; }
            internal bool AcceptsJson { get; set; }
            public override NameValueCollection Headers { get; } = new NameValueCollection();
            public override UnvalidatedRequestValuesBase Unvalidated => Values;
            public override string[] AcceptTypes => AcceptsJson ? new[] { "application/json" } : null;
            public override string ContentType => "application/x-www-form-urlencoded";
            public override Uri Url => new Uri("https://school.test/Account/Login");
            public override Uri UrlReferrer => Referrer;
        }

        private sealed class ExpiredFormValues : UnvalidatedRequestValuesBase
        {
            public override NameValueCollection Form { get; } = new NameValueCollection();
            public override NameValueCollection QueryString { get; } = new NameValueCollection();
        }

        private sealed class ExpiredFormResponse : HttpResponseBase
        {
            public override NameValueCollection Headers { get; } = new NameValueCollection();
            public override int StatusCode { get; set; }
            public override bool TrySkipIisCustomErrors { get; set; }
        }

        [Test]
        public void PasswordStrengthPolicy_AcceptsStrongPassword_IncludingAngleBracket()
        {
            var r1 = PasswordStrengthPolicy.Validate("Strong@123");
            var r2 = PasswordStrengthPolicy.Validate("Strong<123");

            Assert.That(r1.IsValid, Is.True);
            Assert.That(r1.Errors, Is.Empty);
            Assert.That(r2.IsValid, Is.True);
        }

        [TestCase("Ab1@", false, Description = "Too short")]
        [TestCase("strong@123", false, Description = "Missing uppercase")]
        [TestCase("STRONG@123", false, Description = "Missing lowercase")]
        [TestCase("Strong@abc", false, Description = "Missing digit")]
        [TestCase("Strong1234", false, Description = "Missing special char")]
        [TestCase("Strong @123", false, Description = "Contains whitespace")]
        [TestCase("Ábcdef1!", false, Description = "Accented uppercase does not count as ASCII A-Z")]
        [TestCase("Abcdef1á", false, Description = "Accented letter does not count as special char")]
        public void PasswordStrengthPolicy_RejectsWeakPasswords(string password, bool expectedValid)
        {
            var result = PasswordStrengthPolicy.Validate(password);
            Assert.That(result.IsValid, Is.EqualTo(expectedValid));
            Assert.That(result.Errors, Is.Not.Empty);
        }

        [Test]
        public void FindEligibleGoogleVerifiedUser_AllowsOnlyActiveGoogleLinkedExactEmail()
        {
            var users = new List<AppUser>
            {
                CreateUser(1, "local_only", "local@gmail.com", isActive: true, googleEmail: null),
                CreateUser(2, "inactive_gg", "inactive@gmail.com", isActive: false, googleEmail: "inactive@gmail.com"),
                CreateUser(3, "active_gg", "old@example.com", isActive: true, googleEmail: "Verified.Student@gmail.com")
            };

            string matchedEmail;

            // Tài khoản chưa liên kết Google -> từ chối
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(users, "local@gmail.com", out matchedEmail), Is.Null);

            // Tài khoản bị vô hiệu hóa -> từ chối
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(users, "inactive@gmail.com", out matchedEmail), Is.Null);

            // Email không trùng ProviderEmail đã xác minh Google -> từ chối
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(users, "old@example.com", out matchedEmail), Is.Null);

            // Email không có trong DB -> từ chối
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(users, "spam@gmail.com", out matchedEmail), Is.Null);

            // Khớp chính xác email Google (không phân biệt hoa thường) -> chấp nhận
            var found = PasswordResetRules.FindEligibleGoogleVerifiedUser(users, "  verified.student@gmail.com ", out matchedEmail);
            Assert.That(found, Is.Not.Null);
            Assert.That(found.Id, Is.EqualTo(3));
            Assert.That(matchedEmail, Is.EqualTo("verified.student@gmail.com"));
        }

        [Test]
        public void FindEligibleGoogleVerifiedUser_FailsClosed_WhenGoogleProviderEmailIsMissing()
        {
            var legacyUsers = new List<AppUser>
            {
                CreateUser(4, "legacy_null_gg", "legacy@gmail.com", isActive: true, googleEmail: ""),
                new AppUser
                {
                    Id = 5,
                    Username = "legacy_null_gg_2",
                    Email = "legacy2@gmail.com",
                    IsActive = true,
                    UserLogins = new List<UserLogin>
                    {
                        new UserLogin
                        {
                            UserId = 5,
                            Provider = AuthProviderType.Google,
                            ProviderKey = "google-sub-5",
                            ProviderEmail = null
                        }
                    }
                }
            };

            string matchedEmail;
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(legacyUsers, "legacy@gmail.com", out matchedEmail), Is.Null);
            Assert.That(matchedEmail, Is.Null);
            Assert.That(PasswordResetRules.FindEligibleGoogleVerifiedUser(legacyUsers, "legacy2@gmail.com", out matchedEmail), Is.Null);
            Assert.That(matchedEmail, Is.Null);
        }

        [Test]
        public void GoogleWorkspaceEmailService_RejectsRevokedRepoTrackedSaPath_AndAcceptsExternalPath()
        {
            var ex1 = Assert.Catch(() => GoogleWorkspaceEmailService.ResolveExternalKeyPath(null, null));
            Assert.That(ex1.GetType().Name, Is.EqualTo("ConfigurationErrorsException"));

            var ex2 = Assert.Catch(() => GoogleWorkspaceEmailService.ResolveExternalKeyPath(null, "/App_Data/SA.json"));
            Assert.That(ex2.GetType().Name, Is.EqualTo("ConfigurationErrorsException"));

            var ex3 = Assert.Catch(() => GoogleWorkspaceEmailService.ResolveExternalKeyPath("~/App_Data/SA.json", null));
            Assert.That(ex3.GetType().Name, Is.EqualTo("ConfigurationErrorsException"));

            string resolved = GoogleWorkspaceEmailService.ResolveExternalKeyPath("C:\\secrets\\itexam-gmail-sa.json", null);
            Assert.That(resolved, Is.EqualTo("C:\\secrets\\itexam-gmail-sa.json"));
        }

        [Test]
        public void GoogleWorkspaceEmailService_FallsBackToDeploymentKeyOnlyWhenNothingIsConfigured()
        {
            Assert.That(GoogleWorkspaceEmailService.ResolveKeyPath(null, " "), Is.EqualTo("~/App_Data/keys_sa.json"));
            Assert.That(GoogleWorkspaceEmailService.ResolveKeyPath("C:\\secrets\\env.json", "~/App_Data/keys_sa.json"),
                Is.EqualTo("C:\\secrets\\env.json"));
            Assert.That(GoogleWorkspaceEmailService.ResolveKeyPath(null, "D:\\secrets\\setting.json"),
                Is.EqualTo("D:\\secrets\\setting.json"));
            Assert.That(GoogleWorkspaceEmailService.ResolveKeyPath(null, "~/App_Data/keys_sa.json"),
                Is.EqualTo("~/App_Data/keys_sa.json"));

            var legacyEnv = Assert.Catch(() => GoogleWorkspaceEmailService.ResolveKeyPath("~/App_Data/SA.json", null));
            Assert.That(legacyEnv.GetType().Name, Is.EqualTo("ConfigurationErrorsException"));
            var legacySetting = Assert.Catch(() => GoogleWorkspaceEmailService.ResolveKeyPath(null, "\\App_Data\\SA.json"));
            Assert.That(legacySetting.GetType().Name, Is.EqualTo("ConfigurationErrorsException"));
        }

        [Test]
        public void DocumentedConfig_PointsDriveAtTheSameDeploymentKeyAsEmail()
        {
            string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(
                TestContext.CurrentContext.TestDirectory, "..", "..", "..", "AppSettings.example.config"));
            string config = System.IO.File.ReadAllText(path);

            var drive = System.Text.RegularExpressions.Regex.Match(config,
                "<add\\s+key=\"GoogleDrive:ServiceAccountKeyPath\"\\s+value=\"([^\"]*)\"");
            Assert.That(drive.Success, Is.True);
            Assert.That(drive.Groups[1].Value, Is.EqualTo(GoogleWorkspaceEmailService.DeploymentKeyPath));
            Assert.That(config, Does.Not.Contain("key=\"" + GoogleWorkspaceEmailService.ServiceAccountKeyPathAppSetting + "\""));
            Assert.That(GoogleWorkspaceEmailService.ResolveKeyPath(null, null), Is.EqualTo(drive.Groups[1].Value));
        }

        [Test]
        public void GenerateVerificationCode_ProducesSixNumericDigits()
        {
            for (int i = 0; i < 20; i++)
            {
                string code = PasswordResetRules.GenerateVerificationCode();
                Assert.That(code.Length, Is.EqualTo(6));
                Assert.That(code.All(char.IsDigit), Is.True);
            }
        }

        [Test]
        public void IsWithinResendCooldown_EnforcesSixtySecondWindow()
        {
            var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            int wait;

            Assert.That(PasswordResetRules.IsWithinResendCooldown(now.AddSeconds(-20), now, out wait), Is.True);
            Assert.That(wait, Is.EqualTo(40));

            Assert.That(PasswordResetRules.IsWithinResendCooldown(now.AddSeconds(-60), now, out wait), Is.False);
            Assert.That(wait, Is.EqualTo(0));
        }

        [Test]
        public void EvaluateVerificationCode_SucceedsOnMatchingCode_AndRevokesAfterFiveWrongAttempts()
        {
            var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            var token = new PasswordResetToken
            {
                UserId = 3,
                VerifiedEmail = "verified@gmail.com",
                CodeHash = PasswordResetRules.ComputeSha256Hex("482910"),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(10)
            };

            // 4 lần sai -> vẫn chưa bị thu hồi
            for (int i = 1; i <= 4; i++)
            {
                var wrong = PasswordResetRules.EvaluateVerificationCode(token, "000000", now.AddMinutes(1));
                Assert.That(wrong.IsSuccess, Is.False);
                Assert.That(token.FailedAttempts, Is.EqualTo(i));
                Assert.That(token.IsRevoked, Is.False);
            }

            // Lần sai thứ 5 -> thu hồi token
            var fifth = PasswordResetRules.EvaluateVerificationCode(token, "000000", now.AddMinutes(1));
            Assert.That(fifth.IsSuccess, Is.False);
            Assert.That(token.IsRevoked, Is.True);

            // Sau khi thu hồi, nhập đúng mã cũng bị từ chối
            var afterRevoke = PasswordResetRules.EvaluateVerificationCode(token, "482910", now.AddMinutes(1));
            Assert.That(afterRevoke.IsSuccess, Is.False);

            // Token mới hợp lệ -> xác minh thành công
            var freshToken = new PasswordResetToken
            {
                UserId = 3,
                VerifiedEmail = "verified@gmail.com",
                CodeHash = PasswordResetRules.ComputeSha256Hex("482910"),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(10)
            };
            var ok = PasswordResetRules.EvaluateVerificationCode(freshToken, "482910", now.AddMinutes(2));
            Assert.That(ok.IsSuccess, Is.True);
        }

        [Test]
        public void EvaluateVerificationCode_RejectsExpiredCode()
        {
            var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            var token = new PasswordResetToken
            {
                CodeHash = PasswordResetRules.ComputeSha256Hex("123456"),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(10)
            };

            var expired = PasswordResetRules.EvaluateVerificationCode(token, "123456", now.AddMinutes(11));
            Assert.That(expired.IsSuccess, Is.False);
            Assert.That(token.IsRevoked, Is.True);
        }

        [Test]
        public void EvaluateResetSession_RequiresVerifiedTokenAndRejectsTamperedOrExpired()
        {
            var now = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            var unverified = new PasswordResetToken
            {
                CodeHash = PasswordResetRules.ComputeSha256Hex("123456"),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(10)
            };

            Assert.That(PasswordResetRules.EvaluateResetSession(unverified, "anything", now).IsSuccess, Is.False);

            string sessionToken = PasswordResetRules.GenerateResetSessionToken();
            var verified = new PasswordResetToken
            {
                CodeHash = PasswordResetRules.ComputeSha256Hex("123456"),
                CreatedAtUtc = now,
                ExpiresAtUtc = now.AddMinutes(10),
                VerifiedAtUtc = now.AddMinutes(1),
                ResetSessionTokenHash = PasswordResetRules.ComputeSha256Hex(sessionToken),
                ResetSessionExpiresAtUtc = now.AddMinutes(16)
            };

            Assert.That(PasswordResetRules.EvaluateResetSession(verified, "wrong-token", now.AddMinutes(2)).IsSuccess, Is.False);
            Assert.That(PasswordResetRules.EvaluateResetSession(verified, sessionToken, now.AddMinutes(2)).IsSuccess, Is.True);
            Assert.That(PasswordResetRules.EvaluateResetSession(verified, sessionToken, now.AddMinutes(17)).IsSuccess, Is.False);
            Assert.That(verified.IsRevoked, Is.True);
        }

        [Test]
        public void FlowBinding_RejectsStaleTabForDifferentAccountOrToken()
        {
            string tab1Binding = PasswordResetRules.ComputeFlowBinding("token-account-1", 101);
            Assert.That(PasswordResetRules.IsFlowBindingValid("token-account-1", 101, tab1Binding), Is.True);
            Assert.That(PasswordResetRules.IsFlowBindingValid("token-account-2", 202, tab1Binding), Is.False);
            Assert.That(PasswordResetRules.IsFlowBindingValid("token-account-1", 202, tab1Binding), Is.False);
            Assert.That(PasswordResetRules.IsFlowBindingValid("token-account-1", 101, null), Is.False);
        }

        [Test]
        public void ApplyPasswordReset_UpdatesPasswordHashRotatesSecurityStampAndConsumesToken()
        {
            var now = new DateTime(2026, 11, 26, 12, 5, 0, DateTimeKind.Utc);
            var user = CreateUser(10, "hs_test", "hs@gmail.com", isActive: true, googleEmail: "hs@gmail.com");
            var token = new PasswordResetToken { UserId = 10, VerifiedEmail = "hs@gmail.com" };

            // Mật khẩu yếu -> từ chối
            var weak = PasswordResetRules.ApplyPasswordReset(user, token, "123456", "123456", now);
            Assert.That(weak.IsSuccess, Is.False);
            Assert.That(token.UsedAtUtc, Is.Null);

            // Xác nhận không khớp -> từ chối
            var mismatch = PasswordResetRules.ApplyPasswordReset(user, token, "Strong@123", "Strong@124", now);
            Assert.That(mismatch.IsSuccess, Is.False);
            Assert.That(token.UsedAtUtc, Is.Null);

            // Hợp lệ -> đổi mật khẩu, đổi SecurityStamp, đánh dấu token đã dùng
            var ok = PasswordResetRules.ApplyPasswordReset(user, token, "Strong@123", "Strong@123", now);
            Assert.That(ok.IsSuccess, Is.True);
            Assert.That(PasswordHasherHelper.VerifyPassword("Strong@123", user.PasswordHash), Is.True);
            Assert.That(user.SecurityStamp, Is.Not.EqualTo("old-stamp"));
            Assert.That(token.UsedAtUtc, Is.EqualTo(now));
            Assert.That(token.IsRevoked, Is.True);
        }

        [Test]
        public void GoogleWorkspaceEmailService_BuildRawMimeMessage_EncodesUtf8AndStripsHeaderInjection()
        {
            string rawBase64Url = GoogleWorkspaceEmailService.BuildRawMimeMessage(
                "no-reply@itexam.online",
                "ITExam\r\nBcc: evil@attacker.com",
                "student@gmail.com",
                "Mã xác minh\r\nInjected: yes",
                "<p>Mã của bạn: <strong>654321</strong></p>");

            Assert.That(rawBase64Url, Does.Not.Contain("+"));
            Assert.That(rawBase64Url, Does.Not.Contain("/"));
            Assert.That(rawBase64Url, Does.Not.Contain("="));

            string padded = rawBase64Url.Replace('-', '+').Replace('_', '/');
            while (padded.Length % 4 != 0) padded += "=";
            string mime = Encoding.UTF8.GetString(Convert.FromBase64String(padded));

            Assert.That(mime, Does.Contain("To: student@gmail.com\r\n"));
            Assert.That(mime, Does.Contain("Content-Type: text/html; charset=UTF-8\r\n"));
            Assert.That(mime, Does.Not.Contain("\r\nBcc:"));
            Assert.That(mime, Does.Not.Contain("\r\nInjected:"));
        }

        [Test]
        public async Task GoogleWorkspaceEmailService_SendHtmlEmailAsync_PostsBearerRawPayloadToGmailApi()
        {
            var handler = new FakeHttpMessageHandler();
            using (var httpClient = new HttpClient(handler))
            {
                var service = new GoogleWorkspaceEmailService(
                    httpClient,
                    ct => Task.FromResult("fake-sa-token"),
                    "no-reply@itexam.online",
                    "ItexamEmailSender");

                await service.SendHtmlEmailAsync("student@gmail.com", "[ITExam] Mã xác minh", "<h1>123456</h1>");

                Assert.That(handler.LastRequest, Is.Not.Null);
                Assert.That(handler.LastRequest.Method, Is.EqualTo(HttpMethod.Post));
                Assert.That(handler.LastRequest.RequestUri.ToString(),
                    Is.EqualTo("https://gmail.googleapis.com/gmail/v1/users/me/messages/send"));
                Assert.That(handler.LastRequest.Headers.Authorization.Scheme, Is.EqualTo("Bearer"));
                Assert.That(handler.LastRequest.Headers.Authorization.Parameter, Is.EqualTo("fake-sa-token"));

                var json = JObject.Parse(handler.LastBody);
                Assert.That(json["raw"]?.ToString(), Is.Not.Null.And.Not.Empty);
            }
        }

        [Test]
        public void GoogleWorkspaceEmailService_MapsAppDataKeyWithoutFallingBackToWorkingDirectory()
        {
            string file = Path.GetFullPath("keys_sa.json");
            string requestedPath = null;
            string mappedPath = GoogleWorkspaceEmailService.ResolvePhysicalKeyPath(
                GoogleWorkspaceEmailService.DeploymentKeyPath, path =>
                {
                    requestedPath = path;
                    return file;
                });

            Assert.That(requestedPath, Is.EqualTo("~/App_Data/keys_sa.json"));
            Assert.That(mappedPath, Is.EqualTo(file));
            Assert.That(GoogleWorkspaceEmailService.ResolvePhysicalKeyPath(file, _ => throw new InvalidOperationException()),
                Is.EqualTo(file));
            var error = Assert.Throws<EmailDeliveryException>(() =>
                GoogleWorkspaceEmailService.ResolvePhysicalKeyPath(GoogleWorkspaceEmailService.DeploymentKeyPath, _ => null));
            Assert.That(error.Stage, Is.EqualTo(EmailDeliveryStage.CredentialKeyLoad));
            Assert.That(error.Message, Does.Contain("MapPath returned no physical"));
        }

        [TestCase("render", "Render", "render_failed", "Không thể tạo email chứa mã OTP")]
        [TestCase("missing sender", "CredentialKeyLoad", "sender_missing", "Dịch vụ email OTP chưa sẵn sàng")]
        [TestCase("invalid sender", "CredentialKeyLoad", "sender_invalid", "Dịch vụ email OTP chưa sẵn sàng")]
        [TestCase("token", "TokenDelegation", "delegation_token_failed", "Không thể xác thực dịch vụ gửi email OTP")]
        [TestCase("gmail", "GmailApi", "gmail_http_403", "Không thể gửi email chứa mã OTP")]
        [NonParallelizable]
        public async Task DeviceTransferEmail_ReportsSafeErrorAndTrace(string scenario, string stage, string reason, string userMessage)
        {
            const string recipient = "student@gmail.com";
            const string code = "123456";
            const string sensitiveDetail = "fake-key-or-provider-detail";
            var handler = new FakeHttpMessageHandler
            {
                StatusCode = HttpStatusCode.Forbidden,
                ResponseBody = sensitiveDetail
            };
            using (var httpClient = new HttpClient(handler))
            using (var output = new StringWriter())
            using (var listener = new TextWriterTraceListener(output))
            {
                var service = new GoogleWorkspaceEmailService(httpClient,
                    _ => scenario == "token" ? throw new InvalidOperationException(sensitiveDetail) : Task.FromResult("fake-token"),
                    scenario == "missing sender" ? null : scenario == "invalid sender" ? "not a mailbox" : "no-reply@itexam.online",
                    "ITExam");
                Trace.Listeners.Add(listener);
                try
                {
                    var result = await LoginDeviceGuardService.DeliverTransferCodeAsync(recipient, code, service,
                        value => scenario == "render" ? throw new InvalidOperationException(value + sensitiveDetail) : value);
                    Assert.That(result.IsSuccess, Is.False);
                    Assert.That(result.Message, Does.StartWith(userMessage).And.Not.Contain(sensitiveDetail));
                    listener.Flush();
                    var log = output.ToString();
                    Assert.That(log, Does.Contain("stage=" + stage).And.Contain("reason=" + reason));
                    var id = System.Text.RegularExpressions.Regex.Match(log, @"ITExam error id=([0-9a-f]{32})");
                    Assert.That(id.Success, Is.True);
                    Assert.That(result.Message, Does.Contain(id.Groups[1].Value));
                    Assert.That(log, Does.Not.Contain(recipient).And.Not.Contain("s***@gmail.com")
                        .And.Not.Contain(code).And.Not.Contain(sensitiveDetail).And.Not.Contain("fake-token"));
                    Assert.That(result.Message, Does.Not.Contain(reason).And.Not.Contain(recipient).And.Not.Contain(code));
                    Assert.That(handler.LastRequest != null, Is.EqualTo(scenario == "gmail"));
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                }
            }
        }

        [Test]
        public void AccountController_PasswordResetActions_HaveExpectedHttpMethodsAndAntiForgery()
        {
            var type = typeof(AccountController);

            var forgotGet = type.GetMethod("ForgotPassword", Type.EmptyTypes);
            var forgotPost = type.GetMethod("ForgotPassword", new[] { typeof(ForgotPasswordViewModel) });
            var verifyGet = type.GetMethod("VerifyResetCode", Type.EmptyTypes);
            var verifyPost = type.GetMethod("VerifyResetCode", new[] { typeof(VerifyResetCodeViewModel) });
            var resetGet = type.GetMethod("ResetPassword", Type.EmptyTypes);
            var resetPost = type.GetMethod("ResetPassword", new[] { typeof(ResetPasswordViewModel) });

            Assert.That(forgotGet?.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            Assert.That(forgotGet?.GetCustomAttribute<AllowAnonymousAttribute>(), Is.Not.Null);

            Assert.That(forgotPost?.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(forgotPost?.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);

            Assert.That(verifyGet?.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            Assert.That(verifyPost?.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(verifyPost?.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);

            Assert.That(resetGet?.GetCustomAttribute<HttpGetAttribute>(), Is.Not.Null);
            Assert.That(resetPost?.GetCustomAttribute<HttpPostAttribute>(), Is.Not.Null);
            Assert.That(resetPost?.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>(), Is.Not.Null);

            Assert.That(typeof(ResetPasswordViewModel).GetProperty("NewPassword").GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
            Assert.That(typeof(ResetPasswordViewModel).GetProperty("ConfirmPassword").GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
            Assert.That(typeof(LoginViewModel).GetProperty("Password").GetCustomAttribute<AllowHtmlAttribute>(), Is.Not.Null);
        }
        private const string TestSecretCodeHash = "pbkdf2-sha256$100000$AAECAwQFBgcICQoLDA0ODw==$k6r+BFPbtmE36snWT4rcm6y2KmQ7CRiWbKgkb9EC7ys=";

        [Test]
        public void LoginTransferSecretCode_MatchesOnlyTheHashedCode()
        {
            Assert.That(LoginDeviceGuardService.SecretCodeMatches(TestSecretCodeHash, "test-code"), Is.True);
            Assert.That(LoginDeviceGuardService.SecretCodeMatches(TestSecretCodeHash, "test-codE"), Is.False);
            Assert.That(LoginDeviceGuardService.SecretCodeMatches(TestSecretCodeHash, ""), Is.False);
            Assert.That(LoginDeviceGuardService.SecretCodeMatches(TestSecretCodeHash, null), Is.False);
            Assert.That(LoginDeviceGuardService.SecretCodeMatches("test-code", "test-code"), Is.False);
            Assert.That(LoginDeviceGuardService.SecretCodeMatches(null, "test-code"), Is.False);
        }

        [Test]
        public void LoginTransferSecretCode_OnlyAdminsAndTeachersWithAValidHash()
        {
            Assert.That(LoginDeviceGuardService.CanUseSecretCode(UserRole.Admin, TestSecretCodeHash), Is.True);
            Assert.That(LoginDeviceGuardService.CanUseSecretCode(UserRole.Teacher, TestSecretCodeHash), Is.True);
            Assert.That(LoginDeviceGuardService.CanUseSecretCode(UserRole.Student, TestSecretCodeHash), Is.False);
            Assert.That(LoginDeviceGuardService.CanUseSecretCode(UserRole.Admin, null), Is.False);
            Assert.That(LoginDeviceGuardService.CanUseSecretCode(UserRole.Admin, "pbkdf2-sha256$1000$AAAAAAAAAAAAAAAAAAAAAA==$AAAA"), Is.False);
        }

        [Test]
        public void LoginTransferSecretCode_RequiresEmailOtpToBeUnavailable()
        {
            var request = new LoginTransferRequest();
            Assert.That(LoginDeviceGuardService.EmailCodeUnavailable(request, hasVerifiedEmail: false), Is.True);
            Assert.That(LoginDeviceGuardService.EmailCodeUnavailable(request, hasVerifiedEmail: true), Is.False);
            request.CodeSentAt = DateTime.UtcNow;
            request.CodeHash = "pending-otp";
            Assert.That(LoginDeviceGuardService.EmailCodeUnavailable(request, hasVerifiedEmail: true), Is.False);
            request.CodeHash = null;
            Assert.That(LoginDeviceGuardService.EmailCodeUnavailable(request, hasVerifiedEmail: true), Is.True);
        }
    }
}
