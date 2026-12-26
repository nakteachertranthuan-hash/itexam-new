using NUnitLite;

namespace ItExam.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--question-key-inventory")
                return itexam_v2.Tests.QuestionKeyInventory.Run();
            if (args.Length == 3 && args[0] == "--import-handoff-probe")
            {
                try { return itexam_v2.Tests.AdminStudentImportBatchLifecycleTests.RunHandoffProbe(args[1], args[2]); }
                catch (System.Exception) { return 29; } // fixed category only; no SQL, key or receipt diagnostics
            }
            return new AutoRun().Execute(args);
        }
    }
}
