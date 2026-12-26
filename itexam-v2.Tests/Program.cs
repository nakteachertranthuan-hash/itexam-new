using NUnitLite;

namespace ItExam.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--question-key-inventory")
                return itexam_v2.Tests.QuestionKeyInventory.Run();
            if (args.Length == 1 && args[0] == "--compatibility-inventory")
                return itexam_v2.Tests.CompatibilityInventory.Run(includeKeys: true);
            if (args.Length == 1 && args[0] == "--richtext-inventory")
                return itexam_v2.Tests.CompatibilityInventory.Run(includeKeys: false);
            return new AutoRun().Execute(args);
        }
    }
}
