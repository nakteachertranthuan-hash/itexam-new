using System;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Services.Auth;
using itexam_v2.Services.CloudStorage;
using itexam_v2.Services.Exams;
using itexam_v2.Services.Questions;

namespace itexam_v2.App_Start
{
    /// <summary>
    /// One common exam controller dependency graph per request. The controller owns its
    /// DbContext and disposes it; this graph neither owns nor reopens that context.
    /// Intentional independently-scoped storage/worker operations are unchanged.
    /// </summary>
    internal sealed class ExamRequestServices
    {
        internal IAuthVerificationService Auth { get; }
        internal IQuestionStrategyFactory Questions { get; }
        internal GoogleDriveStorageProvider Storage { get; }
        internal IExamPracticeService Practice { get; }
        internal ExamWorkflowService Workflow { get; }

        internal ExamRequestServices(ItExamDbContext db, ISessionHelper session,
            GoogleDriveStorageProvider storage = null)
        {
            if (db == null) throw new ArgumentNullException(nameof(db));
            if (session == null) throw new ArgumentNullException(nameof(session));
            Auth = new AuthVerificationService(db, session);
            Questions = new QuestionStrategyFactory();
            Storage = storage ?? new GoogleDriveStorageProvider();
            Practice = new ExamPracticeService(db, Auth, Storage);
            Workflow = new ExamWorkflowService(db, Auth, Questions, practiceService: Practice);
        }
    }
}
