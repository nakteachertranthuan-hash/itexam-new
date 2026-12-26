using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using System.Web.Security;
using itexam_v2.Common.Enums;
using itexam_v2.Common.Models;
using itexam_v2.Data;
using itexam_v2.Helpers.Session;
using itexam_v2.Models.Entities;
using Microsoft.AspNet.SignalR;
using Microsoft.AspNet.SignalR.Hubs;

namespace itexam_v2.Services.Auth
{
    public static class LoginAlertTicket
    {
        private const string Purpose = "LoginAlertHub";

        public static string Issue(UserSessionModel session)
        {
            if (session == null || string.IsNullOrEmpty(session.SecurityStamp)) return null;
            string payload = string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}|{3}", session.UserId,
                session.SecurityStamp, (int)session.Role, DateTime.UtcNow.AddMinutes(2).Ticks);
            return HttpServerUtility.UrlTokenEncode(MachineKey.Protect(Encoding.UTF8.GetBytes(payload), Purpose));
        }

        internal static bool TryRead(string ticket, DateTime now, out UserSessionModel session)
        {
            session = null;
            if (string.IsNullOrWhiteSpace(ticket) || ticket.Length > 512) return false;
            try
            {
                var encoded = HttpServerUtility.UrlTokenDecode(ticket);
                if (encoded == null) return false;
                var plaintext = MachineKey.Unprotect(encoded, Purpose);
                if (plaintext == null) return false;
                var parts = Encoding.UTF8.GetString(plaintext).Split('|');
                if (parts.Length != 4 || !int.TryParse(parts[0], out int userId) || userId <= 0 ||
                    string.IsNullOrEmpty(parts[1]) || !int.TryParse(parts[2], out int role) ||
                    !Enum.IsDefined(typeof(UserRole), role) || !long.TryParse(parts[3], out long expiry) || expiry <= now.Ticks)
                    return false;
                session = new UserSessionModel { UserId = userId, SecurityStamp = parts[1], Role = (UserRole)role };
                return true;
            }
            catch (CryptographicException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }
        }

        internal static string AuthorizedGroup(AppUser user, UserSessionModel session, string username, DateTime now)
        {
            return session != null &&
                LoginDeviceGuardService.MatchesSession(user, session, now, SessionIdlePolicy.ForRole(session.Role)) &&
                string.Equals(user.Username, username, StringComparison.OrdinalIgnoreCase)
                ? GroupName(user.Id, user.SecurityStamp)
                : null;
        }

        internal static string GroupName(int userId, string stamp) => $"u:{userId}:{stamp}";
    }

    public interface ILoginAlertsClient
    {
        Task alertsChanged();
    }

    [HubName("loginAlerts")]
    public sealed class LoginAlertsHub : Hub<ILoginAlertsClient>
    {
        public override Task OnConnected() => JoinCurrentGroupAsync();
        public override Task OnReconnected() => JoinCurrentGroupAsync();

        private async Task JoinCurrentGroupAsync()
        {
            if (!LoginAlertTicket.TryRead(Context.QueryString["ticket"], DateTime.UtcNow, out var session))
                throw new HubException("Invalid login alert connection.");

            string username = ReadFormsUsername();
            if (username == null) throw new HubException("Invalid login alert connection.");
            using (var db = new ItExamDbContext())
            {
                var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == session.UserId);
                var group = LoginAlertTicket.AuthorizedGroup(user, session, username, DateTime.UtcNow);
                if (group == null) throw new HubException("Invalid login alert connection.");
                await Groups.Add(Context.ConnectionId, group);
                await Clients.Caller.alertsChanged();
            }
        }

        private string ReadFormsUsername()
        {
            if (!Context.RequestCookies.TryGetValue(FormsAuthentication.FormsCookieName, out var cookie) ||
                string.IsNullOrEmpty(cookie?.Value)) return null;
            try
            {
                var ticket = FormsAuthentication.Decrypt(cookie.Value);
                return ticket != null && !ticket.Expired ? ticket.Name : null;
            }
            catch (CryptographicException) { return null; }
            catch (ArgumentException) { return null; }
        }
    }

    internal sealed class RevalidateLoginAlertGroups : HubPipelineModule
    {
        public override Func<HubDescriptor, IRequest, IList<string>, IList<string>> BuildRejoiningGroups(
            Func<HubDescriptor, IRequest, IList<string>, IList<string>> rejoiningGroups)
        {
            return (hub, request, groups) => hub.HubType == typeof(LoginAlertsHub)
                ? Array.Empty<string>()
                : rejoiningGroups(hub, request, groups);
        }
    }

    public interface ILoginAlertNotifier
    {
        Task NotifyAsync(params int[] userIds);
    }

    // Isolation never starts SignalR nor dispatches notifications.
    internal sealed class QaDisabledLoginAlertNotifier : ILoginAlertNotifier
    {
        public Task NotifyAsync(params int[] userIds) => Task.CompletedTask;
    }

    internal sealed class SignalRLoginAlertNotifier : ILoginAlertNotifier
    {
        private readonly ItExamDbContext _db;

        public SignalRLoginAlertNotifier(ItExamDbContext db)
        {
            _db = db;
        }

        public async Task NotifyAsync(params int[] userIds)
        {
            if (userIds.Length == 0) return;
            try
            {
                var users = await _db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToListAsync();
                var context = GlobalHost.ConnectionManager.GetHubContext<LoginAlertsHub, ILoginAlertsClient>();
                foreach (var user in users)
                {
                    await PublishForCurrentSessionAsync(user, DateTime.UtcNow, group => context.Clients.Group(group).alertsChanged());
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("Login alert push failed: {0}", ex.GetType().Name);
            }
        }

        internal static Task PublishForCurrentSessionAsync(AppUser user, DateTime now, Func<string, Task> publish)
        {
            return LoginDeviceGuardService.HasValidSession(user, now)
                ? publish(LoginAlertTicket.GroupName(user.Id, user.SecurityStamp))
                : Task.CompletedTask;
        }
    }
}
