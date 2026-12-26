using System;
using System.Collections.Generic;
using System.Configuration;
using System.Threading.Tasks;
using Google.Apis.Auth;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Models.Auth;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Giao diện đa hình cho các phương thức xác thực (Local, Google, và có thể mở rộng thêm Microsoft/Zalo sau này).
    /// </summary>
    public interface IAuthProvider
    {
        AuthProviderType ProviderType { get; }
        Task<model_Result<AuthIdentityResult>> VerifyTokenOrInputAsync(AuthCredentialRequest request);
    }

    /// <summary>
    /// Xác thực định dạng đầu vào cho tài khoản nội bộ (Local).
    /// </summary>
    public class LocalAuthProvider : IAuthProvider
    {
        public AuthProviderType ProviderType => AuthProviderType.Local;

        public Task<model_Result<AuthIdentityResult>> VerifyTokenOrInputAsync(AuthCredentialRequest request)
        {
            if (request == null ||
                string.IsNullOrWhiteSpace(request.UsernameOrEmail) ||
                string.IsNullOrWhiteSpace(request.Password))
            {
                return Task.FromResult(model_Result<AuthIdentityResult>.Fail("Vui lòng nhập đầy đủ tài khoản và mật khẩu."));
            }

            string cleanIdentifier = request.UsernameOrEmail.Trim();
            var identity = new AuthIdentityResult
            {
                Provider = AuthProviderType.Local,
                ProviderKey = cleanIdentifier,
                Email = cleanIdentifier.Contains("@") ? cleanIdentifier : null,
                RawPassword = request.Password
            };

            return Task.FromResult(model_Result<AuthIdentityResult>.Success(identity));
        }
    }

    /// <summary>
    /// Xác thực id_token trả về từ Google Sign-In trực tiếp với máy chủ chứng thực của Google.
    /// </summary>
    public class GoogleAuthProvider : IAuthProvider
    {
        public AuthProviderType ProviderType => AuthProviderType.Google;

        public async Task<model_Result<AuthIdentityResult>> VerifyTokenOrInputAsync(AuthCredentialRequest request)
        {
            if (QaIsolation.Enabled) return model_Result<AuthIdentityResult>.Fail(QaIsolation.BlockedMessage);
            if (request == null || string.IsNullOrWhiteSpace(request.GoogleIdToken))
            {
                return model_Result<AuthIdentityResult>.Fail("Không nhận được mã xác thực (ID Token) từ Google.");
            }

            string clientId = ConfigurationManager.AppSettings["GoogleAuth:ClientId"];
            if (string.IsNullOrWhiteSpace(clientId))
            {
                return model_Result<AuthIdentityResult>.Fail("Hệ thống chưa cấu hình 'GoogleAuth:ClientId' trong Web.config.");
            }

            try
            {
                var validationSettings = new GoogleJsonWebSignature.ValidationSettings
                {
                    Audience = new[] { clientId.Trim() }
                };

                // Giải mã và kiểm tra chữ ký RSA + hạn sử dụng của id_token
                GoogleJsonWebSignature.Payload payload = await GoogleJsonWebSignature.ValidateAsync(
                    request.GoogleIdToken,
                    validationSettings);

                if (payload == null || string.IsNullOrWhiteSpace(payload.Subject) || string.IsNullOrWhiteSpace(payload.Email))
                {
                    return model_Result<AuthIdentityResult>.Fail("Thông tin tài khoản Google không hợp lệ.");
                }

                if (!payload.EmailVerified)
                {
                    return model_Result<AuthIdentityResult>.Fail("Tài khoản Google này chưa được xác minh địa chỉ Email.");
                }

                var identity = new AuthIdentityResult
                {
                    Provider = AuthProviderType.Google,
                    ProviderKey = payload.Subject, // Mã định danh duy nhất không bao giờ đổi của Google User
                    Email = payload.Email.Trim().ToLowerInvariant(),
                    FullName = !string.IsNullOrWhiteSpace(payload.Name) ? payload.Name.Trim() : payload.Email.Split('@')[0]
                };

                return model_Result<AuthIdentityResult>.Success(identity);
            }
            catch (InvalidJwtException)
            {
                return model_Result<AuthIdentityResult>.Fail("Phiên xác thực Google đã hết hạn hoặc không hợp lệ. Vui lòng thử lại.");
            }
            catch (Exception ex)
            {
                return model_Result<AuthIdentityResult>.Fail($"Lỗi xác thực với Google: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Nhà máy cung cấp đúng IAuthProvider theo AuthProviderType.
    /// </summary>
    public interface IAuthProviderFactory
    {
        IAuthProvider GetProvider(AuthProviderType providerType);
    }

    public class AuthProviderFactory : IAuthProviderFactory
    {
        private readonly IDictionary<AuthProviderType, IAuthProvider> _providers;

        public AuthProviderFactory()
        {
            _providers = new Dictionary<AuthProviderType, IAuthProvider>
            {
                { AuthProviderType.Local, new LocalAuthProvider() }
            };
            // Functional QA uses the real local provider without constructing any Google provider.
            if (!QaIsolation.Enabled)
                _providers.Add(AuthProviderType.Google, new GoogleAuthProvider());
        }

        public IAuthProvider GetProvider(AuthProviderType providerType)
        {
            if (_providers.TryGetValue(providerType, out IAuthProvider provider))
            {
                return provider;
            }
            throw new NotSupportedException($"Phương thức xác thực '{providerType}' chưa được hỗ trợ.");
        }
    }
}