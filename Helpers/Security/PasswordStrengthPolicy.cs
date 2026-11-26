using System.Collections.Generic;
using System.Linq;

namespace itexam_v2.Helpers.Security
{
    public class PasswordStrengthResult
    {
        public bool HasMinLength { get; set; }
        public bool HasMaxLength { get; set; }
        public bool HasUppercase { get; set; }
        public bool HasLowercase { get; set; }
        public bool HasDigit { get; set; }
        public bool HasSpecialChar { get; set; }
        public bool HasNoWhitespace { get; set; }

        public List<string> Errors { get; set; } = new List<string>();

        public bool IsValid =>
            HasMinLength &&
            HasMaxLength &&
            HasUppercase &&
            HasLowercase &&
            HasDigit &&
            HasSpecialChar &&
            HasNoWhitespace;

        public int PassedCriteriaCount
        {
            get
            {
                int count = 0;
                if (HasMinLength && HasMaxLength) count++;
                if (HasUppercase) count++;
                if (HasLowercase) count++;
                if (HasDigit) count++;
                if (HasSpecialChar) count++;
                return count;
            }
        }
    }

    /// <summary>
    /// Quy tắc mật khẩu mạnh dùng chung ở máy chủ (đồng bộ với PasswordStrengthValidator ở client JS).
    /// </summary>
    public static class PasswordStrengthPolicy
    {
        public const int MinLength = 8;
        public const int MaxLength = 100;

        public static PasswordStrengthResult Validate(string password)
        {
            var result = new PasswordStrengthResult();
            string value = password ?? string.Empty;

            result.HasMinLength = value.Length >= MinLength;
            result.HasMaxLength = value.Length <= MaxLength;
            result.HasUppercase = value.Any(c => c >= 'A' && c <= 'Z');
            result.HasLowercase = value.Any(c => c >= 'a' && c <= 'z');
            result.HasDigit = value.Any(c => c >= '0' && c <= '9');
            result.HasSpecialChar = value.Any(c => !char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c));
            result.HasNoWhitespace = value.Length > 0 && !value.Any(char.IsWhiteSpace);

            if (!result.HasMinLength)
                result.Errors.Add(string.Format("Mật khẩu phải có ít nhất {0} ký tự.", MinLength));
            if (!result.HasMaxLength)
                result.Errors.Add(string.Format("Mật khẩu không được vượt quá {0} ký tự.", MaxLength));
            if (!result.HasUppercase)
                result.Errors.Add("Mật khẩu phải có ít nhất 1 chữ cái in hoa (A-Z).");
            if (!result.HasLowercase)
                result.Errors.Add("Mật khẩu phải có ít nhất 1 chữ cái thường (a-z).");
            if (!result.HasDigit)
                result.Errors.Add("Mật khẩu phải có ít nhất 1 chữ số (0-9).");
            if (!result.HasSpecialChar)
                result.Errors.Add("Mật khẩu phải có ít nhất 1 ký tự đặc biệt (ví dụ: !@#$%^&*).");
            if (value.Length > 0 && !result.HasNoWhitespace)
                result.Errors.Add("Mật khẩu không được chứa khoảng trắng.");

            return result;
        }
    }
}
