using System;
using System.Web.Mvc;

namespace itexam_v2.Services.Auth
{
    /// <summary>
    /// Pure pre-session policy for already-admitted functional QA POST requests.
    /// Caller supplies route/identity decisions from the existing isolation gate.
    /// </summary>
    internal static class FunctionalQaPostGate
    {
        internal static bool AllowsIdentity(bool loginPost, bool logoutPost, bool authenticated, bool exactSyntheticFormsTicket)
        {
            if (loginPost && !logoutPost) return !authenticated;
            if (logoutPost && !loginPost) return authenticated && exactSyntheticFormsTicket;
            return false;
        }

        // Validation is read-only; the caller handles denial before SQL session acquisition.
        // Never expose exception messages, generate cookies or instantiate account services.
        internal static int ValidationStatus(Action validate)
        {
            if (validate == null) return 503;
            try { validate(); return 0; }
            catch (HttpAntiForgeryException) { return 400; }
            catch (Exception) { return 503; }
        }
    }
}
