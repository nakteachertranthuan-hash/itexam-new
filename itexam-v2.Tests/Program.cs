using System;
using NUnitLite;

namespace ItExam.Tests
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--question-key-inventory")
                return itexam_v2.Tests.QuestionKeyInventory.Run();
            if (args.Length == 4 && args[0] == "--import-durability-probe")
            {
                try { itexam_v2.Tests.AdminImportProcessProbe.Run(args[1], args[2], args[3]); return 0; }
                catch (Exception ex)
                {
                    // Fixed type categories only, never raw SQL or workbook/receipt data.
                    Console.Error.WriteLine("Synthetic import child failed: " + ex.GetType().Name +
                        (ex.InnerException == null ? "" : ":" + ex.InnerException.GetType().Name));
                    return 1;
                }
            }
            return new AutoRun().Execute(args);
        }
    }
}
