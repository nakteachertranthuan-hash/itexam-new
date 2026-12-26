using itexam_v2.Common.Models;
using itexam_v2.Helpers.Email;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Auth;
using itexam_v2.Services;
using System.Net;
using System.Web.Mvc;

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

        [AllowAnonymous]
        public ActionResult Preview()
        {
            // Truyền model mẫu khớp với @model của email view
            var sampleModel = "123"; // Thay đổi theo model thực tế của bạn
            //var sampleModel = new PasswordResetEmailViewModel();
            // Ví dụ view nằm tại ~/Views/Emails/ExamResult.cshtml
            string html = RazorViewRenderer.RenderViewToString(
                this.ControllerContext,
                "~/Views/Emails/LoginTransferCode.cshtml",
                sampleModel
            );

            return Content(html, "text/html; charset=utf-8");
        }
        [HttpGet]
        [AllowAnonymous]
        public ActionResult Privacy()
        {
            ViewBag.Title = "Chính sách quyền riêng tư";
            if (QaIsolation.Enabled) ViewBag.QaSmoke = true;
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