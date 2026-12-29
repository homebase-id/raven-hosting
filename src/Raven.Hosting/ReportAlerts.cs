using Homebase.SignupGuard;

namespace Raven.Hosting;

/// <summary>
/// Tells of new abuse reports where the sign-up guard's alerts go: its log lines and chat group. Only a report's number:
/// what the person wrote stays in the database.
/// </summary>
/// <remarks>
/// Anyone can file reports, so only the first few in an hour are told one by one: a flood must not bury the other alerts.
/// </remarks>
public class ReportAlerts(SignupGuardService guard, UpgradeOptions site, TimeProvider time)
{
    public const int MostPerHour = 5;

    private readonly HourlyAllowance _allowance = new(MostPerHour, time);

    public void Tell(long reportId)
    {
        var allowed = _allowance.Next();
        if (allowed == Allowed.No)
        {
            return;
        }
        var readAt = ("read_at", site.UrlOf($"{AdminPages.Root}/reports")!);
        guard.Alert(allowed == Allowed.SayMore
            ? new GuardAlert("abuse_reports_many", [readAt])
            : new GuardAlert("abuse_report", [("id", $"{reportId}"), readAt]));
    }
}
