using NUnitLite;

namespace ItExam.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--question-key-inventory")
                return itexam_v2.Tests.QuestionKeyInventory.Run();
            return new AutoRun().Execute(args);
        }
    }
}
