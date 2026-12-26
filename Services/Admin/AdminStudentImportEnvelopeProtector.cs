using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Web.Configuration;
using System.Web.Security;

namespace itexam_v2.Services.Admin
{
    // Dormant phase-two primitive. No job, controller or worker calls this yet.
    internal enum ImportEnvelopeKind { Input = 1, Result = 2 }

    internal sealed class ImportEnvelopeScope
    {
        internal Guid JobId { get; private set; }
        internal int OwnerId { get; private set; }
        internal int DestinationSchoolId { get; private set; }
        internal int Ordinal { get; private set; }
        internal ImportEnvelopeKind Kind { get; private set; }
        internal ImportEnvelopeScope(Guid jobId, int ownerId, int schoolId, int ordinal, ImportEnvelopeKind kind)
        { JobId=jobId; OwnerId=ownerId; DestinationSchoolId=schoolId; Ordinal=ordinal; Kind=kind; }
        internal bool IsValid => JobId!=Guid.Empty && OwnerId>0 && DestinationSchoolId>0 && Ordinal>=1 && Ordinal<=1000 &&
            (Kind==ImportEnvelopeKind.Input || Kind==ImportEnvelopeKind.Result);
        internal string[] Purposes() => new[] { "ITExam.AdminStudentImport.Envelope.v1", JobId.ToString("N"),
            OwnerId.ToString(CultureInfo.InvariantCulture), DestinationSchoolId.ToString(CultureInfo.InvariantCulture),
            Ordinal.ToString(CultureInfo.InvariantCulture), Kind==ImportEnvelopeKind.Input ? "input" : "result" };
    }

    internal static class AdminStudentImportEnvelopeProtector
    {
        internal const int MaxPlainBytes=16384, MaxCipherBytes=24576;
        private static bool IsHex(string value, int min, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length<min || value.Length>max || (value.Length&1)!=0) return false;
            foreach(char c in value)
                if (!(c>='0'&&c<='9'||c>='a'&&c<='f'||c>='A'&&c<='F')) return false;
            return true;
        }

        // Accept only configured AES keys and HMAC SHA-256 or stronger. AutoGenerate,
        // IsolateApps, legacy algorithms and missing/invalid configuration are HOLD.
        internal static bool IsExplicitKeyConfiguration(string validationKey, string decryptionKey,
            string decryption, MachineKeyValidation validation) =>
            IsHex(validationKey,64,128) && IsHex(decryptionKey,64,64) &&
            string.Equals(decryption,"AES",StringComparison.OrdinalIgnoreCase) &&
            (validation==MachineKeyValidation.HMACSHA256 || validation==MachineKeyValidation.HMACSHA384 ||
             validation==MachineKeyValidation.HMACSHA512);

        private static bool Configured()
        {
            var section=WebConfigurationManager.GetSection("system.web/machineKey") as MachineKeySection;
            return section!=null && IsExplicitKeyConfiguration(section.ValidationKey,section.DecryptionKey,
                section.Decryption,section.Validation);
        }

        internal static bool TryProtect(ImportEnvelopeScope scope, byte[] plaintext, out byte[] ciphertext)
        {
            ciphertext=null;
            if (scope==null || !scope.IsValid || plaintext==null || plaintext.Length<1 || plaintext.Length>MaxPlainBytes) return false;
            try
            {
                if (!Configured()) return false;
                var encoded=MachineKey.Protect(plaintext,scope.Purposes());
                if (encoded==null || encoded.Length<1 || encoded.Length>MaxCipherBytes) return false;
                ciphertext=encoded; return true;
            }
            catch (Exception) { return false; } // never emit raw configuration/crypto error or bytes
        }

        internal static bool TryUnprotect(ImportEnvelopeScope scope, byte[] ciphertext, out byte[] plaintext)
        {
            plaintext=null;
            if (scope==null || !scope.IsValid || ciphertext==null || ciphertext.Length<1 || ciphertext.Length>MaxCipherBytes) return false;
            byte[] decoded=null;
            try
            {
                if (!Configured()) return false;
                decoded=MachineKey.Unprotect(ciphertext,scope.Purposes());
                if (decoded==null || decoded.Length<1 || decoded.Length>MaxPlainBytes) return false;
                plaintext=decoded; decoded=null; return true;
            }
            catch (Exception) { return false; } // fail closed, never expose cryptographic detail
            finally { if (decoded!=null) Array.Clear(decoded,0,decoded.Length); }
        }

        // Separate purpose domain for the server-issued 15-minute preview ticket.
        private static string[] PreviewPurposes(ImportLedgerAuthority a) => new[] {
            "ITExam.AdminStudentImport.Preview.v1",a.OwnerId.ToString(CultureInfo.InvariantCulture),
            a.OwnerSchoolId.HasValue?a.OwnerSchoolId.Value.ToString(CultureInfo.InvariantCulture):"global",
            a.DestinationSchoolId.ToString(CultureInfo.InvariantCulture),"year:"+(a.SchoolYear??"none"),
            Convert.ToBase64String(a.SessionDigest),Convert.ToBase64String(a.StampDigest) };
        internal static bool TryProtectPreview(ImportLedgerAuthority a,byte[] plaintext,out byte[] ciphertext)
        {
            ciphertext=null;
            if(a?.IsValid!=true||plaintext==null||plaintext.Length<1||plaintext.Length>1024) return false;
            try
            {
                if(!Configured()) return false;
                var encoded=MachineKey.Protect(plaintext,PreviewPurposes(a));
                if(encoded==null||encoded.Length<1||encoded.Length>2048) return false;
                ciphertext=encoded;return true;
            }
            catch(Exception){return false;}
        }
        internal static bool TryUnprotectPreview(ImportLedgerAuthority a,byte[] ciphertext,out byte[] plaintext)
        {
            plaintext=null;byte[] decoded=null;
            if(a?.IsValid!=true||ciphertext==null||ciphertext.Length<1||ciphertext.Length>2048) return false;
            try
            {
                if(!Configured()) return false;
                decoded=MachineKey.Unprotect(ciphertext,PreviewPurposes(a));
                if(decoded==null||decoded.Length<1||decoded.Length>1024) return false;
                plaintext=decoded;decoded=null;return true;
            }
            catch(Exception){return false;}
            finally{if(decoded!=null)Array.Clear(decoded,0,decoded.Length);}
        }

        internal static byte[] Digest(byte[] bytes)
        {
            if (bytes==null) return null;
            using(var sha=SHA256.Create()) return sha.ComputeHash(bytes);
        }

        internal static bool SameDigest(byte[] a, byte[] b)
        {
            if(a==null||b==null||a.Length!=32||b.Length!=32) return false;
            int diff=0;
            for(int i=0;i<32;i++) diff|=a[i]^b[i];
            return diff==0;
        }
    }
}
