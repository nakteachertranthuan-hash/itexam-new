using System;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Web;
using System.Web.Security;
using itexam_v2.Common.Models;

namespace itexam_v2.Helpers.Session
{
    /// <summary>
    /// Giao diện trừu tượng hóa việc đọc/ghi phiên đăng nhập để tầng Service không phụ thuộc trực tiếp vào HttpContext.
    /// </summary>
    public interface ISessionHelper
    {
        UserSessionModel GetCurrentSession();
        void SetSession(UserSessionModel sessionModel);
        void SetAuthCookie(UserSessionModel session);
        void RenewAuthCookie(string username, TimeSpan minimumLifetime);
        void ClearSession();
    }

    /// <summary>
    /// Quản lý đối tượng UserSessionModel trong HttpContext.Current.Session kết hợp FormsAuthentication.
    /// </summary>
    public class SessionHelper : ISessionHelper
    {
        public const string SessionKey = "ITEXAM_V2_USER_SESSION";

        /// <summary>
        /// Lấy thông tin phiên đăng nhập hiện tại từ bộ nhớ Session.
        /// </summary>
        public UserSessionModel GetCurrentSession()
        {
            var context = HttpContext.Current;
            if (context?.Session == null)
            {
                return null;
            }

            return context.Session[SessionKey] as UserSessionModel;
        }

        /// <summary>
        /// Lưu thông tin người dùng vào Session và cấp phát FormsAuthentication Cookie.
        /// </summary>
        public void SetSession(UserSessionModel sessionModel)
        {
            if (sessionModel == null)
            {
                throw new ArgumentNullException(nameof(sessionModel));
            }

            var context = HttpContext.Current;
            if (context?.Session != null)
            {
                sessionModel.LastVerifiedAt = DateTime.Now;
                context.Session.Timeout = (int)SessionIdlePolicy.ForRole(sessionModel.Role).TotalMinutes;
                context.Session[SessionKey] = sessionModel;
            }
        }
        /// <summary>
        /// Gọi riêng hàm này ở Controller lúc người dùng bấm nút Đăng nhập thành công
        /// </summary>
        public void SetAuthCookie(UserSessionModel session)
        {
            IssueAuthCookie(HttpContext.Current, session.Username, DateTime.Now, SessionIdlePolicy.ForRole(session.Role));
        }

        public void RenewAuthCookie(string username, TimeSpan minimumLifetime)
        {
            var context = HttpContext.Current;
            if (context == null || string.IsNullOrEmpty(username)) return;

            FormsAuthenticationTicket ticket = null;
            var value = context.Request.Cookies[FormsAuthentication.FormsCookieName]?.Value;
            if (!string.IsNullOrEmpty(value))
            {
                try { ticket = FormsAuthentication.Decrypt(value); }
                catch (CryptographicException) { }
                catch (ArgumentException) { }
            }

            var now = DateTime.Now;
            if (NeedsAuthCookieRenewal(ticket, username, now, minimumLifetime))
                IssueAuthCookie(context, username, now, minimumLifetime);
        }

        private static void IssueAuthCookie(HttpContext context, string username, DateTime now, TimeSpan lifetime)
        {
            if (FormsAuthentication.RequireSSL && !context.Request.IsSecureConnection)
                throw new HttpException("A secure connection is required to issue an authentication cookie.");

            var cookie = FormsAuthentication.GetAuthCookie(username, createPersistentCookie: false);
            cookie.Value = FormsAuthentication.Encrypt(CreateAuthTicket(username, now, lifetime, cookie.Path));
            context.Response.Cookies.Set(cookie);
        }

        internal static FormsAuthenticationTicket CreateAuthTicket(string username, DateTime now, TimeSpan lifetime, string cookiePath)
        {
            return new FormsAuthenticationTicket(2, username, now, now + lifetime, false, string.Empty, cookiePath);
        }

        internal static bool NeedsAuthCookieRenewal(FormsAuthenticationTicket ticket, string username,
            DateTime now, TimeSpan minimumLifetime)
        {
            return ticket == null || !string.Equals(ticket.Name, username, StringComparison.OrdinalIgnoreCase) ||
                ticket.Expiration < now + minimumLifetime;
        }

        /// <summary>
        /// Xóa toàn bộ dữ liệu phiên và thu hồi Cookie xác thực khi đăng xuất hoặc phát hiện bất thường.
        /// </summary>
        public void ClearSession()
        {
            var context = HttpContext.Current;
            if (context?.Session != null)
            {
                // 1. Hủy Session
                context.Session.Remove(SessionKey);
                context.Session.Clear();
                context.Session.Abandon();

            }
            // 2. Thu hồi Cookie trên trình duyệt
            FormsAuthentication.SignOut();
            ResetRequestPrincipal(context);
        }

        internal static void ResetRequestPrincipal(HttpContext context)
        {
            var anonymous = new GenericPrincipal(new GenericIdentity(string.Empty), Array.Empty<string>());
            context.User = anonymous;
            Thread.CurrentPrincipal = anonymous;
        }
    }
}