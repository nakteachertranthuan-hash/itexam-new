using System;
using System.Configuration;
using System.Globalization;
using itexam_v2.Common.Enums;

namespace itexam_v2.Helpers.Session
{
    internal static class SessionIdlePolicy
    {
        private static readonly TimeSpan Teacher = ReadTimeout("Teacher", 60);
        private static readonly TimeSpan Student = ReadTimeout("Student", 30);
        private static readonly TimeSpan Default = ReadTimeout("Default", 20);

        internal static TimeSpan ForRole(UserRole role)
        {
            switch (role)
            {
                case UserRole.Teacher: return Teacher;
                case UserRole.Student: return Student;
                default: return Default;
            }
        }

        private static TimeSpan ReadTimeout(string role, int defaultMinutes)
        {
            var value = ConfigurationManager.AppSettings["LoginSession:" + role + "IdleMinutes"];
            return TimeSpan.FromMinutes(int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes)
                && minutes > 0 && minutes <= 525600 ? minutes : defaultMinutes);
        }
    }
}
