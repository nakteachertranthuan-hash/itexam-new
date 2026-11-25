using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace itexam_v2.Helpers
{
    public enum EncryptionResult
    {
        Success = 0,
        Error = 1,
        NotFound = 2,
        NotMatch = 3,
    }
    public static class CNString
    {
        #region Mã hóa dữ liệu
        readonly static string PasswordHash = "Tr@nMinhThu@n";
        readonly static string SaltKey = "ThuyDuong_H@iLam";
        readonly static string VIKey = "@1B2c3D4e5f6G7H8";
        public static string Encrypt(this string str)
        {
            if (str == null) return null;
            string result = "";
            byte[] plainTextByte = Encoding.UTF8.GetBytes(str);
            byte[] keyBytes = new Rfc2898DeriveBytes(PasswordHash, Encoding.ASCII.GetBytes(SaltKey)).GetBytes(256 / 8);
            var symmatrickey = new RijndaelManaged() { Mode = CipherMode.CBC, Padding = PaddingMode.Zeros };
            var encrytor = symmatrickey.CreateEncryptor(keyBytes, Encoding.ASCII.GetBytes(VIKey));

            byte[] cipherTextBytes;
            using (var memoryStram = new System.IO.MemoryStream())
            {
                using (var cryptoStream = new CryptoStream(memoryStram, encrytor, CryptoStreamMode.Write))
                {
                    cryptoStream.Write(plainTextByte, 0, plainTextByte.Count());
                    cryptoStream.FlushFinalBlock();
                    cipherTextBytes = memoryStram.ToArray();
                    cryptoStream.Close();
                }
                memoryStram.Close();
            }
            result = Convert.ToBase64String(cipherTextBytes);
            return result;
        }
        public static string Decrypt(this string str)
        {
            try
            {
                if (str == null) return "";
                string result = "";
                str = str.Replace(" ", "+");//Dòng code này để thay thế khoảng trắng thành dấu cộng để không bị lỗi lúc giải mãi
                byte[] cipherTextBytes = Convert.FromBase64String(str);
                byte[] keyBytes = new Rfc2898DeriveBytes(PasswordHash, Encoding.ASCII.GetBytes(SaltKey)).GetBytes(256 / 8);
                var symmetricKey = new RijndaelManaged() { Mode = CipherMode.CBC, Padding = PaddingMode.None };
                var decryptor = symmetricKey.CreateDecryptor(keyBytes, Encoding.ASCII.GetBytes(VIKey));
                var memoryStream = new System.IO.MemoryStream(cipherTextBytes);
                var crytoStream = new CryptoStream(memoryStream, decryptor, CryptoStreamMode.Read);
                byte[] plaintTextBytes = new byte[cipherTextBytes.Length];
                int decryptedByreCount = crytoStream.Read(plaintTextBytes, 0, plaintTextBytes.Length);
                memoryStream.Close();
                crytoStream.Close();
                result = Encoding.UTF8.GetString(plaintTextBytes, 0, decryptedByreCount).TrimEnd("\0".ToCharArray());
                return result;
            }
            catch
            {
                return null;
            }
        }
        public static (string, EncryptionResult) DecryptWithResult(this string str)
        {
            try
            {
                string result = str.Decrypt();
                return (result, EncryptionResult.Success);
            }
            catch
            {
                return (null, EncryptionResult.Error);
            }
        }
        #endregion
    }
}