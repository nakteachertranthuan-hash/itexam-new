using System.Linq;
using System.Threading.Tasks;
using System.Web.Mvc;
using System.Web.SessionState;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Auth;

namespace itexam_v2.Controllers
{
    [SessionState(SessionStateBehavior.ReadOnly)]
    public sealed class LoginAlertsController : Controller
    {
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SessionPing(bool userActivity = false, int? examAttemptId = null)
        {
            using (var db = new ItExamDbContext())
            {
                var sessionHelper = new SessionHelper();
                var session = sessionHelper.GetCurrentSession();
                var state = await new LoginDeviceGuardService(db).PingAsync(session, userActivity, examAttemptId);
                if (state?.RenewAuthCookie == true)
                    sessionHelper.RenewAuthCookie(session.Username, SessionIdlePolicy.ForRole(session.Role));
                return Json(new
                {
                    active = state != null,
                    ticket = state == null ? null : LoginAlertTicket.Issue(session),
                    notices = state?.Owner.Select(n => new
                    {
                        id = n.Id, createdAt = n.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                        ip = n.IpAddress, device = n.UserAgent
                    }).ToArray(),
                    teacherNotices = state?.Teacher.Select(n => new
                    {
                        id = n.Id, createdAt = n.CreatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
                        ip = n.IpAddress, device = n.UserAgent, fullName = n.FullName,
                        username = n.Username, className = n.ClassName
                    }).ToArray()
                });
            }
        }
    }
}
