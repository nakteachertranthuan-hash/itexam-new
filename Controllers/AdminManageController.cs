using System;
using System.IO;
using System.Linq;
using System.Web;
using System.Threading.Tasks;
using System.Web.Mvc;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Filters;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Admin;
using itexam_v2.Services.Admin;

namespace itexam_v2.Controllers
{
    [CustomAuth(UserRole.Admin)]
    public class AdminManageController : Controller
    {
        private readonly ItExamDbContext _db;
        private readonly ISessionHelper _sessionHelper;
        private readonly IAdminManageService _adminService;
        private readonly IAdminUserImportService _importService;
        private readonly IActivationReissueService _reissueService;
        private readonly ISchoolYearRolloverService _rolloverService;

        public AdminManageController()
        {
            _db = new ItExamDbContext();
            _sessionHelper = new SessionHelper();
            _adminService = new AdminManageService(_db);
            _importService = new AdminUserImportService(_db);
            _reissueService = new ActivationReissueService(_db);
            _rolloverService = new SchoolYearRolloverService(_db);
        }

        [HttpGet]
        public async Task<ActionResult> Index()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _adminService.GetIndexInitDataAsync(currentUser);
            if (SubmittedPracticeRepair.CanRepair(currentUser))
                ViewBag.SubmittedPracticeRepairStatus = SubmittedPracticeRepair.Status;
            return View(result.Data);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public ActionResult RepairSubmittedPracticeFiles()
        {
            if (!SubmittedPracticeRepair.CanRepair(_sessionHelper.GetCurrentSession()))
                return new HttpStatusCodeResult(403);

            SubmittedPracticeRepair.Start();
            return RedirectToAction("Index");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> CreateSubject(AdminSubjectCreateInputModel model)
        {
            if (!ModelState.IsValid)
            {
                string err = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault() ?? "Dữ liệu môn học không hợp lệ.";
                return Json(model_Result<AdminSubjectOption>.Fail(err));
            }

            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.CreateSubjectAsync(model, currentUser));
        }

        // --- 1. TRƯỜNG HỌC ---
        [HttpGet]
        public async Task<JsonResult> GetSchools()
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _adminService.GetSchoolsAsync(currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveSchool(AdminSchoolUpsertInputModel model)
        {
            if (!ModelState.IsValid)
            {
                string err = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault() ?? "Dữ liệu trường học không hợp lệ.";
                return Json(model_Result<int>.Fail(err));
            }
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.SaveSchoolAsync(model, currentUser));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ToggleSchoolStatus(int schoolId)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.ToggleSchoolStatusAsync(schoolId, currentUser));
        }

        // --- 2. LỚP HỌC ---
        [HttpGet]
        public async Task<JsonResult> GetClasses(int? schoolId, GradeLevel? grade, string schoolYear)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _adminService.GetClassesAsync(schoolId, grade, schoolYear, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveClass(AdminClassUpsertInputModel model)
        {
            if (!ModelState.IsValid)
            {
                string err = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault() ?? "Dữ liệu lớp học không hợp lệ.";
                return Json(model_Result<int>.Fail(err));
            }
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.SaveClassAsync(model, currentUser));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ToggleClassStatus(int classId, bool lockOnly = false)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.ToggleClassStatusAsync(classId, currentUser, lockOnly));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DeleteClass(int classId)
        {
            return Json(await _adminService.DeleteClassAsync(classId, _sessionHelper.GetCurrentSession()));
        }

        // --- 3. TÀI KHOẢN ---
        [HttpGet]
        public async Task<JsonResult> GetUsers(AdminUserFilterInputModel filter)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _adminService.GetUsersAsync(filter, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveUser(AdminUserUpsertInputModel model)
        {
            if (!ModelState.IsValid)
            {
                string err = ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).FirstOrDefault() ?? "Dữ liệu tài khoản không hợp lệ.";
                return Json(model_Result<int>.Fail(err));
            }
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.SaveUserAsync(model, currentUser));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ToggleUserStatus(int userId, bool lockOnly = false)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.ToggleUserStatusAsync(userId, currentUser, lockOnly));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> DeleteUser(int userId)
        {
            return Json(await _adminService.DeleteUserAsync(userId, _sessionHelper.GetCurrentSession()));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ResetUserPassword(int userId, string newPassword)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.ResetUserPasswordAsync(userId, newPassword, currentUser));
        }

        // --- 4. PHÂN CÔNG GIÁO VIÊN ---
        [HttpGet]
        public async Task<JsonResult> GetTeacherAssignmentMatrix(int teacherId, int subjectId, string schoolYear)
        {
            var currentUser = _sessionHelper.GetCurrentSession();
            var result = await _adminService.GetTeacherAssignmentMatrixAsync(teacherId, subjectId, schoolYear, currentUser);
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> SaveTeacherAssignments(SaveTeacherAssignmentsInputModel model)
        {
            if (!ModelState.IsValid)
            {
                return Json(model_Result<int>.Fail("Dữ liệu phân công chưa đầy đủ."));
            }
            var currentUser = _sessionHelper.GetCurrentSession();
            return Json(await _adminService.SaveTeacherAssignmentsAsync(model, currentUser));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _db?.Dispose();
            base.Dispose(disposing);
        }

        // --- 5. NHẬP TÀI KHOẢN TỪ EXCEL ---
        [HttpGet]
        public ActionResult ImportUsersModal()
        {
            return PartialView("_ImportUsersModal");
        }

        [HttpGet]
        public async Task<ActionResult> DownloadImportUsersTemplate(int? schoolId, string schoolYear)
        {
            var result = await _importService.BuildTemplateAsync(schoolId, schoolYear, _sessionHelper.GetCurrentSession());
            if (!result.IsSuccess)
            {
                Response.StatusCode = 400;
                return Content(result.Message, "text/plain");
            }

            return File(result.Data, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Mau_nhap_tai_khoan.xlsx");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewImportUsers(HttpPostedFileBase file, int? schoolId, string schoolYear)
        {
            try
            {
                var result = Json(await _importService.PreviewAsync(file?.InputStream, file?.FileName, schoolId, schoolYear, _sessionHelper.GetCurrentSession()));
                result.MaxJsonLength = int.MaxValue;
                return result;
            }
            catch (Exception ex)
            {
                return Json(model_Result<AdminImportResultViewModel>.Fail(
                    AdminUserImportService.DescribeFailure(ex, "kiểm tra tệp Excel")));
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ExecuteImportUsers(HttpPostedFileBase file, int? schoolId, string schoolYear)
        {
            var owner = _sessionHelper.GetCurrentSession();
            var sessionId = Session?.SessionID;
            if (owner == null || string.IsNullOrEmpty(sessionId))
                return Json(model_Result<Guid>.Fail("Phiên đăng nhập đã hết hạn. Vui lòng đăng nhập lại."));

            if (file == null || file.ContentLength == 0)
                return Json(model_Result<Guid>.Fail("Vui lòng chọn tệp Excel (.xlsx)."));
            string fileName = file.FileName;
            if (!string.Equals(Path.GetExtension(fileName), ".xlsx", StringComparison.OrdinalIgnoreCase))
                return Json(model_Result<Guid>.Fail("Chỉ nhận tệp Excel .xlsx."));
            if (file.ContentLength > AdminUserImport.MaxFileBytes)
                return Json(model_Result<Guid>.Fail("Tệp vượt quá " + (AdminUserImport.MaxFileBytes / 1024 / 1024) + " MB."));

            try
            {
                using (var copy = new MemoryStream(file.ContentLength))
                {
                    await file.InputStream.CopyToAsync(copy);
                    return Json(AdminUserImportJobs.Start(copy.ToArray(), fileName, schoolId, schoolYear, owner, sessionId));
                }
            }
            catch (Exception ex)
            {
                return Json(model_Result<Guid>.Fail(AdminUserImportService.DescribeFailure(ex, "nhận tệp Excel")));
            }
        }

        [HttpGet]
        public JsonResult ImportUsersProgress(Guid id)
        {
            Response.Cache.SetCacheability(HttpCacheability.NoCache);
            Response.Cache.SetNoStore();
            var progress = AdminUserImportJobs.Find(id, _sessionHelper.GetCurrentSession(), Session.SessionID);
            var result = Json(progress == null
                ? model_Result<AdminUserImportProgress>.Fail("Không còn tìm thấy lượt nhập. Máy chủ có thể đã khởi động lại hoặc kết quả đã hết hạn. Hãy kiểm tra danh sách tài khoản trước khi thử lại.")
                : model_Result<AdminUserImportProgress>.Success(progress), JsonRequestBehavior.AllowGet);
            result.MaxJsonLength = int.MaxValue;
            return result;
        }
    
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ReissueActivationCodes(int[] userIds)
        {
            var result = Json(await _reissueService.ReissueAsync(userIds, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ActivateStudentWithDefaultPassword(int studentId)
        {
            return Json(await _reissueService.ActivateStudentWithDefaultPasswordAsync(studentId, _sessionHelper.GetCurrentSession()));
        }

        // --- 6. KẾT THÚC NĂM HỌC & CHUYỂN LỚP ---
        [HttpGet]
        public async Task<JsonResult> GetRolloverClassRoster(int sourceClassId, string targetSchoolYear)
        {
            var result = await _rolloverService.GetClassRosterForRolloverAsync(
                sourceClassId, targetSchoolYear, _sessionHelper.GetCurrentSession());
            return Json(result, JsonRequestBehavior.AllowGet);
        }

        [HttpGet]
        public async Task<ActionResult> DownloadRolloverTemplate(int? schoolId, int? sourceClassId, string targetSchoolYear)
        {
            var result = await _rolloverService.BuildTemplateAsync(
                schoolId, sourceClassId, targetSchoolYear, _sessionHelper.GetCurrentSession());
            if (!result.IsSuccess)
            {
                Response.StatusCode = 400;
                return Content(result.Message, "text/plain");
            }

            return File(result.Data, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "Mau_chuyen_lop.xlsx");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewClassRollover(RolloverBatchRequest request)
        {
            var result = Json(await _rolloverService.PreviewBatchAsync(request, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ExecuteClassRollover(RolloverBatchRequest request)
        {
            var result = Json(await _rolloverService.ExecuteBatchAsync(request, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> PreviewClassRolloverExcel(HttpPostedFileBase file, int? schoolId, int? sourceClassId, string targetSchoolYear)
        {
            var result = Json(await _rolloverService.PreviewExcelAsync(
                schoolId, sourceClassId, targetSchoolYear, file?.InputStream, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<JsonResult> ExecuteClassRolloverExcel(HttpPostedFileBase file, int? schoolId, int? sourceClassId, string targetSchoolYear, bool closeSourceClassIfEmpty = false)
        {
            var result = Json(await _rolloverService.ExecuteExcelAsync(
                schoolId, sourceClassId, targetSchoolYear, closeSourceClassIfEmpty, file?.InputStream, _sessionHelper.GetCurrentSession()));
            result.MaxJsonLength = int.MaxValue;
            return result;
        }

        [HttpGet]
        public async Task<JsonResult> GetStudentClassHistories(int? schoolId, int? classId, string schoolYear, int? studentId)
        {
            var result = await _rolloverService.GetClassHistoriesAsync(
                schoolId, classId, schoolYear, studentId, _sessionHelper.GetCurrentSession());
            return Json(result, JsonRequestBehavior.AllowGet);
        }
    }
}