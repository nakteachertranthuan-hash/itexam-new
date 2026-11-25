using System.Net;
using System.Web.Mvc;
using itexam_v2.Common.Models;
using itexam_v2.Helpers.Session;

namespace itexam_v2.Controllers
{
    public class HomeController : Controller
    {
        private readonly ISessionHelper _sessionHelper;

        public HomeController()
        {
            _sessionHelper = new SessionHelper();
        }

        [HttpGet]
        [AllowAnonymous]
        public ActionResult Index()
        {
            return View();
        }

        /// <summary>
        /// Trang thông báo từ chối truy cập (HTTP 403 Forbidden) khi người dùng vào chức năng khác phân quyền.
        /// </summary>
        [HttpGet]
        [AllowAnonymous]
        public ActionResult AccessDenied()
        {
            // Giữ giao diện tùy chỉnh của ứng dụng, ngăn IIS hiển thị trang lỗi 403 mặc định
            Response.StatusCode = (int)HttpStatusCode.Forbidden;
            Response.TrySkipIisCustomErrors = true;

            UserSessionModel currentUser = _sessionHelper.GetCurrentSession();
            return View(currentUser);
        }
    }
}