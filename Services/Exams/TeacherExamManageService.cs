using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Threading.Tasks;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Models.Entities;
using itexam_v2.Models.Teacher;
using itexam_v2.Services.Auth;
using itexam_v2.Services.Questions;

namespace itexam_v2.Services.Exams
{
    public interface ITeacherExamManageService
    {
        Task<model_Result<List<QuestionBankListItemViewModel>>> GetQuestionBankAsync(QuestionFilterInputModel filter, UserSessionModel currentUser = null);
        Task<model_Result<int>> SaveQuestionAsync(QuestionUpsertViewModel model);
        Task<model_Result<int>> SaveExamWithQuestionsAsync(ExamUpsertViewModel model);
        Task<model_Result<QuestionUpsertViewModel>> GetQuestionDetailAsync(int questionId, UserSessionModel currentUser = null);
        Task<model_Result<List<ExamManageListItemViewModel>>> GetTeacherExamsAsync(ExamFilterInputModel filter, UserSessionModel currentUser = null);
        Task<model_Result<ExamDetailForEditViewModel>> GetExamDetailForEditAsync(int examId, UserSessionModel currentUser = null);
        Task<model_Result<bool>> ToggleExamPublishStatusAsync(int examId);
        Task<model_Result<string>> UpdateExamAccessCodeAsync(int examId, string accessCode);
    }

    public class TeacherExamManageService : ITeacherExamManageService
    {
        private readonly ItExamDbContext _db;
        private readonly IAuthVerificationService _authVerificationService;
        private readonly IQuestionStrategyFactory _questionStrategyFactory;
        private readonly IAccessScopeService _accessScope;

        public TeacherExamManageService(
            ItExamDbContext db,
            IAuthVerificationService authVerificationService,
            IQuestionStrategyFactory questionStrategyFactory,
            IAccessScopeService accessScope = null)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _authVerificationService = authVerificationService ?? throw new ArgumentNullException(nameof(authVerificationService));
            _questionStrategyFactory = questionStrategyFactory ?? throw new ArgumentNullException(nameof(questionStrategyFactory));
            _accessScope = accessScope ?? new AccessScopeService(_db);
        }

        public async Task<model_Result<List<QuestionBankListItemViewModel>>> GetQuestionBankAsync(
            QuestionFilterInputModel filter,
            UserSessionModel currentUser = null)
        {
            IQueryable<Question> query = _db.Questions
                .AsNoTracking()
                .Where(q => q.IsActive);

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue)
            {
                query = query.Where(q => q.SchoolId == null || q.SchoolId == adminSchoolId);
            }
            else if (currentUser != null && !currentUser.IsAdmin)
            {
                int subjectId = _accessScope.GetEffectiveTeacherSubjectId(currentUser);
                int? schoolId = currentUser.SchoolId;
                query = query.Where(q => q.SubjectId == subjectId
                                         && (q.SchoolId == null || q.SchoolId == schoolId));
            }

            if (filter != null)
            {
                if (filter.Grade.HasValue)
                {
                    GradeLevel targetGrade = filter.Grade.Value;
                    query = query.Where(q => q.Grade == targetGrade);
                }

                if (filter.QuestionType.HasValue)
                {
                    QuestionType targetType = filter.QuestionType.Value;
                    query = query.Where(q => q.QuestionType == targetType);
                }

                if (filter.Difficulty.HasValue)
                {
                    QuestionDifficulty targetDiff = filter.Difficulty.Value;
                    query = query.Where(q => q.Difficulty == targetDiff);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(q => q.ContentHtml.Contains(kw));
                }
            }

            var items = await ProjectQuestionBank(query
                .OrderByDescending(q => q.Id)
                .Take(200), adminSchoolId)
                .ToListAsync();

            foreach (var item in items)
            {
                item.QuestionTypeName = GetQuestionTypeFriendlyName(item.QuestionType);
            }

            return model_Result<List<QuestionBankListItemViewModel>>.Success(items);
        }

        internal static IQueryable<QuestionBankListItemViewModel> ProjectQuestionBank(IQueryable<Question> query, int? adminSchoolId)
        {
            return query.Select(q => new QuestionBankListItemViewModel
            {
                Id = q.Id,
                Grade = q.Grade,
                QuestionType = q.QuestionType,
                Difficulty = q.Difficulty,
                ScoringRule = q.ScoringRule,
                ContentHtml = q.ContentHtml,
                UsageCount = q.ExamQuestions.Count(eq =>
                    !adminSchoolId.HasValue || eq.Exam.SchoolId == null || eq.Exam.SchoolId == adminSchoolId),
                CreatedAt = q.CreatedAt
            });
        }

        public async Task<model_Result<int>> SaveQuestionAsync(QuestionUpsertViewModel model)
        {
            if (model == null)
            {
                return model_Result<int>.Fail("Dữ liệu câu hỏi không hợp lệ.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Chỉ Giáo viên hoặc Quản trị viên mới có quyền thêm/sửa câu hỏi.");
            }

            IQuestionStrategy strategy = _questionStrategyFactory.GetStrategy(model.QuestionType);
            var payloadValidation = strategy.ValidatePayload(model.OptionsJson, model.AnswerKeyJson);
            if (!payloadValidation.IsSuccess)
            {
                return model_Result<int>.Fail(payloadValidation.Message);
            }

            Question entity;
            if (model.Id.HasValue && model.Id.Value > 0)
            {
                entity = await _db.Questions.FirstOrDefaultAsync(q => q.Id == model.Id.Value && q.IsActive);
                if (entity == null)
                {
                    return model_Result<int>.Fail("Không tìm thấy câu hỏi cần cập nhật.");
                }

                if (!_accessScope.CanModifyTeachingMaterial(currentUser, entity.SchoolId, entity.SubjectId))
                {
                    return model_Result<int>.Fail("Bạn không có quyền chỉnh sửa câu hỏi thuộc trường hoặc môn học khác.");
                }

                if (entity.QuestionType != model.QuestionType)
                {
                    var oldType = entity.QuestionType;
                    var matrixPools = await _db.ExamQuestions
                        .Where(eq => eq.QuestionId == entity.Id && eq.Exam.QuestionMatrixJson != null)
                        .Select(eq => new
                        {
                            eq.Exam.QuestionMatrixJson,
                            Available = eq.Exam.ExamQuestions.Count(item => item.Question.IsActive &&
                                item.Question.QuestionType == oldType)
                        }).ToListAsync();
                    if (matrixPools.Any(pool => ExamQuestionMatrix.LosingQuestionBreaksQuota(
                        pool.QuestionMatrixJson, oldType, pool.Available)))
                        return model_Result<int>.Fail("Đổi loại câu hỏi sẽ làm thiếu câu trong ma trận. Hãy cập nhật ma trận của đề trước.");
                }

                entity.Grade = model.Grade;
                entity.QuestionType = model.QuestionType;
                entity.Difficulty = model.Difficulty;
                entity.ScoringRule = model.ScoringRule;
                entity.ContentHtml = model.ContentHtml.Trim();
                entity.OptionsJson = model.OptionsJson.Trim();
                entity.AnswerKeyJson = model.AnswerKeyJson.Trim();
                entity.ExplanationHtml = model.ExplanationHtml?.Trim();
                entity.UpdatedAt = DateTime.Now;
            }
            else
            {
                entity = new Question
                {
                    Grade = model.Grade,
                    QuestionType = model.QuestionType,
                    Difficulty = model.Difficulty,
                    ScoringRule = model.ScoringRule,
                    ContentHtml = model.ContentHtml.Trim(),
                    OptionsJson = model.OptionsJson.Trim(),
                    AnswerKeyJson = model.AnswerKeyJson.Trim(),
                    ExplanationHtml = model.ExplanationHtml?.Trim(),
                    IsActive = true,
                    SchoolId = currentUser.SchoolId,
                    SubjectId = _accessScope.GetEffectiveTeacherSubjectId(currentUser),
                    CreatedByUserId = currentUser.UserId,
                    CreatedAt = DateTime.Now
                };
                _db.Questions.Add(entity);
            }

            await _db.SaveChangesAsync();
            return model_Result<int>.Success(entity.Id, "Lưu câu hỏi vào ngân hàng thành công!");
        }

        public async Task<model_Result<int>> SaveExamWithQuestionsAsync(ExamUpsertViewModel model)
        {
            if (model == null || model.SelectedQuestions == null || !model.SelectedQuestions.Any())
            {
                return model_Result<int>.Fail("Vui lòng chọn ít nhất một câu hỏi từ ngân hàng để đưa vào đề kiểm tra.");
            }

            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<int>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            UserSessionModel currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<int>.Fail("Bạn không có quyền tạo hoặc chỉnh sửa đề kiểm tra.");
            }

            var distinctPicked = model.SelectedQuestions
                .GroupBy(x => x.QuestionId)
                .Select(g => g.First())
                .ToList();

            var pickedIds = distinctPicked.Select(x => x.QuestionId).ToList();

            var validQuestionQuery = _db.Questions
                .AsNoTracking()
                .Where(q => pickedIds.Contains(q.Id) && q.IsActive);

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue)
            {
                validQuestionQuery = validQuestionQuery.Where(q => q.SchoolId == null || q.SchoolId == adminSchoolId);
            }
            else if (!currentUser.IsAdmin)
            {
                int subjectId = _accessScope.GetEffectiveTeacherSubjectId(currentUser);
                int? schoolId = currentUser.SchoolId;
                validQuestionQuery = validQuestionQuery.Where(q => q.SubjectId == subjectId
                                                                   && (q.SchoolId == null || q.SchoolId == schoolId));
            }

            var validTypes = await validQuestionQuery.Select(q => q.QuestionType).ToListAsync();
            if (validTypes.Count != pickedIds.Count)
            {
                return model_Result<int>.Fail("Một số câu hỏi được chọn không tồn tại hoặc nằm ngoài phạm vi trường/môn học của bạn.");
            }

            if (!ExamQuestionMatrix.TryParse(model.QuestionMatrixJson, out var matrix))
                return model_Result<int>.Fail("Ma trận phải có ít nhất một câu hỏi và số câu của mỗi loại phải là số nguyên không âm.");

            string normalizedMatrix = null;
            if (matrix != null)
            {
                var pool = validTypes.ToLookup(type => type);
                foreach (var entry in matrix)
                {
                    int available = pool[entry.Key].Count();
                    if (entry.Value > available)
                        return model_Result<int>.Fail($"Loại \"{GetQuestionTypeFriendlyName(entry.Key)}\" chỉ có {available} câu trong kho đề.");
                }
                normalizedMatrix = ExamQuestionMatrix.Serialize(matrix);
            }

            using (var transaction = _db.Database.BeginTransaction())
            {
                try
                {
                    Exam examEntity;
                    if (model.Id.HasValue && model.Id.Value > 0)
                    {
                        var existingExamQuery = adminSchoolId.HasValue
                            ? _db.Exams.Include(e => e.ExamQuestions.Select(eq => eq.Question))
                            : _db.Exams.Include(e => e.ExamQuestions);
                        examEntity = await existingExamQuery.FirstOrDefaultAsync(e => e.Id == model.Id.Value);

                        if (examEntity == null)
                        {
                            return model_Result<int>.Fail("Không tìm thấy đề kiểm tra cần chỉnh sửa.");
                        }

                        if (!_accessScope.CanModifyTeachingMaterial(currentUser, examEntity.SchoolId, examEntity.SubjectId))
                        {
                            return model_Result<int>.Fail("Bạn không có quyền chỉnh sửa đề kiểm tra thuộc trường hoặc môn học khác.");
                        }

                        if (!CanReplaceExamPool(currentUser, examEntity.ExamQuestions))
                        {
                            return model_Result<int>.Fail("Không thể lưu đề có câu hỏi ngoài phạm vi của bạn. Vui lòng liên hệ quản trị viên hệ thống.");
                        }

                        examEntity.AccessCode = string.IsNullOrWhiteSpace(model.AccessCode) ? null : model.AccessCode.Trim();
                        examEntity.QuestionMatrixJson = normalizedMatrix;
                        examEntity.Grade = model.Grade;
                        examEntity.Title = model.Title.Trim();
                        examEntity.Description = model.Description?.Trim();
                        examEntity.DurationMinutes = model.DurationMinutes;
                        examEntity.MaxAttempts = model.MaxAttempts;
                        examEntity.ShuffleQuestions = model.ShuffleQuestions;
                        examEntity.ShuffleOptions = model.ShuffleOptions;
                        examEntity.IsPublished = model.IsPublished;

                        _db.ExamQuestions.RemoveRange(examEntity.ExamQuestions);
                        await _db.SaveChangesAsync();
                    }
                    else
                    {
                        examEntity = new Exam
                        {
                            AccessCode = string.IsNullOrWhiteSpace(model.AccessCode) ? null : model.AccessCode.Trim(),
                            QuestionMatrixJson = normalizedMatrix,
                            Grade = model.Grade,
                            Title = model.Title.Trim(),
                            Description = model.Description?.Trim(),
                            DurationMinutes = model.DurationMinutes,
                            MaxAttempts = model.MaxAttempts,
                            ShuffleQuestions = model.ShuffleQuestions,
                            ShuffleOptions = model.ShuffleOptions,
                            IsPublished = model.IsPublished,
                            SchoolId = currentUser.SchoolId,
                            SubjectId = _accessScope.GetEffectiveTeacherSubjectId(currentUser),
                            CreatedByUserId = currentUser.UserId,
                            CreatedAt = DateTime.Now
                        };
                        _db.Exams.Add(examEntity);
                        await _db.SaveChangesAsync();
                    }

                    int orderIdx = 1;
                    foreach (var item in distinctPicked)
                    {
                        _db.ExamQuestions.Add(new ExamQuestion
                        {
                            ExamId = examEntity.Id,
                            QuestionId = item.QuestionId,
                            Score = item.Score > 0 ? item.Score : 1.0m,
                            OrderIndex = item.OrderIndex > 0 ? item.OrderIndex : orderIdx++
                        });
                    }

                    await _db.SaveChangesAsync();
                    transaction.Commit();

                    return model_Result<int>.Success(examEntity.Id, "Lưu đề kiểm tra thành công!");
                }
                catch (Exception ex)
                {
                    transaction.Rollback();
                    return model_Result<int>.Fail($"Lỗi hệ thống khi lưu đề kiểm tra: {ex.Message}");
                }
            }
        }

        internal static bool CanReplaceExamPool(UserSessionModel currentUser, IEnumerable<ExamQuestion> examQuestions)
        {
            return !AccessScopeService.GetSchoolAdminId(currentUser).HasValue ||
                examQuestions.All(eq => eq.Question != null && AccessScopeService.CanSchoolAdminReadMaterial(currentUser, eq.Question.SchoolId));
        }

        public async Task<model_Result<List<ExamManageListItemViewModel>>> GetTeacherExamsAsync(
            ExamFilterInputModel filter,
            UserSessionModel currentUser = null)
        {
            IQueryable<Exam> query = _db.Exams.AsNoTracking();

            var adminSchoolId = AccessScopeService.GetSchoolAdminId(currentUser);
            if (adminSchoolId.HasValue)
            {
                query = query.Where(e => e.SchoolId == null || e.SchoolId == adminSchoolId);
            }
            else if (currentUser != null && !currentUser.IsAdmin)
            {
                int subjectId = _accessScope.GetEffectiveTeacherSubjectId(currentUser);
                int? schoolId = currentUser.SchoolId;
                query = query.Where(e => e.SubjectId == subjectId
                                         && (e.SchoolId == null || e.SchoolId == schoolId));
            }

            if (filter != null)
            {
                if (filter.Grade.HasValue)
                {
                    GradeLevel targetGrade = filter.Grade.Value;
                    query = query.Where(e => e.Grade == targetGrade);
                }

                if (filter.IsPublished.HasValue)
                {
                    bool status = filter.IsPublished.Value;
                    query = query.Where(e => e.IsPublished == status);
                }

                if (!string.IsNullOrWhiteSpace(filter.Keyword))
                {
                    string kw = filter.Keyword.Trim();
                    query = query.Where(e => e.Title.Contains(kw) || (e.AccessCode != null && e.AccessCode.Contains(kw)));
                }
            }

            var rawExams = await query
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => new
                {
                    e.Id,
                    e.Grade,
                    e.Title,
                    e.Description,
                    e.AccessCode,
                    e.QuestionMatrixJson,
                    e.DurationMinutes,
                    e.MaxAttempts,
                    e.IsPublished,
                    QuestionCount = e.ExamQuestions.Count(eq => !adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId),
                    ActiveTypes = e.ExamQuestions.Where(eq => e.QuestionMatrixJson != null && eq.Question.IsActive &&
                            (!adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId))
                        .Select(eq => eq.Question.QuestionType),
                    TotalScore = e.ExamQuestions
                        .Where(eq => !adminSchoolId.HasValue || eq.Question.SchoolId == null || eq.Question.SchoolId == adminSchoolId)
                        .Select(eq => (decimal?)eq.Score).Sum() ?? 0m,
                    AttemptCount = e.ExamAttempts.Count(a => !adminSchoolId.HasValue || a.Student.SchoolId == adminSchoolId),
                    e.CreatedAt
                })
                .ToListAsync();

            var resultList = rawExams.Select(e => new ExamManageListItemViewModel
            {
                Id = e.Id,
                Grade = e.Grade,
                Title = e.Title,
                Description = e.Description,
                AccessCode = e.AccessCode,
                QuestionMatrixJson = e.QuestionMatrixJson,
                DurationMinutes = e.DurationMinutes,
                MaxAttempts = e.MaxAttempts,
                IsPublished = e.IsPublished,
                QuestionCount = e.QuestionCount,
                EffectiveQuestionCount = ExamQuestionMatrix.GetEffectiveCount(e.QuestionMatrixJson, e.QuestionCount, e.ActiveTypes),
                TotalScore = e.TotalScore,
                AttemptCount = e.AttemptCount,
                CreatedAtText = e.CreatedAt.ToString("dd/MM/yyyy HH:mm")
            }).ToList();

            return model_Result<List<ExamManageListItemViewModel>>.Success(resultList);
        }

        public async Task<model_Result<ExamDetailForEditViewModel>> GetExamDetailForEditAsync(
            int examId,
            UserSessionModel currentUser = null)
        {
            if (examId <= 0)
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Mã kỳ kiểm tra không hợp lệ.");
            }

            var exam = await _db.Exams
                .Include(e => e.ExamQuestions.Select(eq => eq.Question))
                .AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == examId);

            if (exam == null)
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (currentUser != null && !_accessScope.CanAccessTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<ExamDetailForEditViewModel>.Fail("Bạn không có quyền xem chi tiết kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            var detailVm = new ExamDetailForEditViewModel
            {
                Id = exam.Id,
                Grade = exam.Grade,
                Title = exam.Title,
                Description = exam.Description,
                AccessCode = exam.AccessCode,
                QuestionMatrixJson = exam.QuestionMatrixJson,
                DurationMinutes = exam.DurationMinutes,
                MaxAttempts = exam.MaxAttempts,
                ShuffleQuestions = exam.ShuffleQuestions,
                ShuffleOptions = exam.ShuffleOptions,
                IsPublished = exam.IsPublished,
                Questions = exam.ExamQuestions
                    .Where(eq => eq.Question != null && AccessScopeService.CanSchoolAdminReadMaterial(currentUser, eq.Question.SchoolId))
                    .OrderBy(eq => eq.OrderIndex)
                    .Select(eq => new ExamQuestionDetailPickItem
                    {
                        QuestionId = eq.QuestionId,
                        Grade = eq.Question.Grade,
                        QuestionType = eq.Question.QuestionType,
                        QuestionTypeName = GetQuestionTypeFriendlyName(eq.Question.QuestionType),
                        ContentHtml = eq.Question.ContentHtml,
                        Score = eq.Score,
                        OrderIndex = eq.OrderIndex
                    })
                    .ToList()
            };

            return model_Result<ExamDetailForEditViewModel>.Success(detailVm);
        }

        public async Task<model_Result<bool>> ToggleExamPublishStatusAsync(int examId)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<bool>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<bool>.Fail("Bạn không có quyền thay đổi trạng thái kỳ kiểm tra.");
            }

            var exam = await _db.Exams.FirstOrDefaultAsync(e => e.Id == examId);
            if (exam == null)
            {
                return model_Result<bool>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (!_accessScope.CanModifyTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<bool>.Fail("Bạn không có quyền bật/tắt kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            exam.IsPublished = !exam.IsPublished;
            await _db.SaveChangesAsync();

            string msg = exam.IsPublished
                ? $"Đã BẬT kỳ kiểm tra \"{exam.Title}\" cho học sinh."
                : $"Đã TẮT (ẩn) kỳ kiểm tra \"{exam.Title}\".";

            return model_Result<bool>.Success(exam.IsPublished, msg);
        }

        public async Task<model_Result<string>> UpdateExamAccessCodeAsync(int examId, string accessCode)
        {
            var verifySession = await _authVerificationService.VerifyActiveSessionAsync(forceDbCheck: true, requireCompletedProfile: false);
            if (!verifySession.IsSuccess)
            {
                return model_Result<string>.SessionFail(verifySession.VerifyStatus, verifySession.Message);
            }

            var currentUser = verifySession.Data;
            if (!currentUser.IsTeacher && !currentUser.IsAdmin)
            {
                return model_Result<string>.Fail("Bạn không có quyền cập nhật mã kỳ kiểm tra.");
            }

            string cleanCode = string.IsNullOrWhiteSpace(accessCode) ? null : accessCode.Trim();
            if (cleanCode != null && cleanCode.Length > 50)
            {
                return model_Result<string>.Fail("Mã kỳ kiểm tra không được vượt quá 50 ký tự.");
            }

            var exam = await _db.Exams.FirstOrDefaultAsync(e => e.Id == examId);
            if (exam == null)
            {
                return model_Result<string>.Fail("Không tìm thấy kỳ kiểm tra.");
            }

            if (!_accessScope.CanModifyTeachingMaterial(currentUser, exam.SchoolId, exam.SubjectId))
            {
                return model_Result<string>.Fail("Bạn không có quyền cập nhật mã kỳ kiểm tra thuộc trường hoặc môn học khác.");
            }

            exam.AccessCode = cleanCode;
            await _db.SaveChangesAsync();

            string msg = string.IsNullOrEmpty(cleanCode)
                ? "Đã gỡ bỏ yêu cầu mã kỳ kiểm tra."
                : $"Đã cập nhật mã kỳ kiểm tra thành: {cleanCode}";

            return model_Result<string>.Success(cleanCode, msg);
        }

        private static string GetQuestionTypeFriendlyName(QuestionType qType)
        {
            switch (qType)
            {
                case QuestionType.SingleChoice:
                    return "1 lựa chọn đúng";
                case QuestionType.MultipleChoice:
                    return "Nhiều lựa chọn đúng";
                case QuestionType.TrueFalseCluster:
                    return "Đúng / Sai (4 ý)";
                case QuestionType.FillInBlankDragDrop:
                    return "Điền từ kéo thả";
                case QuestionType.Matching:
                    return "Ghép nối cột A - B";
                default:
                    return qType.ToString();
            }
        }

        public async Task<model_Result<QuestionUpsertViewModel>> GetQuestionDetailAsync(
            int questionId,
            UserSessionModel currentUser = null)
        {
            if (questionId <= 0)
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Mã câu hỏi không hợp lệ.");
            }

            var question = await _db.Questions
                .AsNoTracking()
                .Where(q => q.Id == questionId && q.IsActive)
                .Select(q => new
                {
                    q.Id,
                    q.Grade,
                    q.QuestionType,
                    q.Difficulty,
                    q.ScoringRule,
                    q.ContentHtml,
                    q.OptionsJson,
                    q.AnswerKeyJson,
                    q.ExplanationHtml,
                    q.SchoolId,
                    q.SubjectId
                })
                .FirstOrDefaultAsync();

            if (question == null)
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Không tìm thấy câu hỏi hoặc câu hỏi đã bị vô hiệu hóa.");
            }

            if (currentUser != null && !_accessScope.CanAccessTeachingMaterial(currentUser, question.SchoolId, question.SubjectId))
            {
                return model_Result<QuestionUpsertViewModel>.Fail("Bạn không có quyền xem chi tiết câu hỏi thuộc trường hoặc môn học khác.");
            }

            return model_Result<QuestionUpsertViewModel>.Success(new QuestionUpsertViewModel
            {
                Id = question.Id,
                Grade = question.Grade,
                QuestionType = question.QuestionType,
                Difficulty = question.Difficulty,
                ScoringRule = question.ScoringRule,
                ContentHtml = question.ContentHtml,
                OptionsJson = question.OptionsJson,
                AnswerKeyJson = question.AnswerKeyJson,
                ExplanationHtml = question.ExplanationHtml
            });
        }
    }
}