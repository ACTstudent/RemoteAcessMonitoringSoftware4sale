using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Extensions;
using Server.Models;
using Shared.Contracts;

namespace Server.Services;

/// <summary>
/// Builds aggregated chart series and status distributions for the Admin and
/// Teacher dashboards from live SQLite records and connected-client state.
/// </summary>
public static class DashboardChartService
{
    public const int WindowDays = 7;

    public static async Task<AdminDashboardChartsViewModel> BuildAdminDashboardAsync(
        ApplicationDbContext db,
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = ToUtc(utcNow ?? DateTime.UtcNow);
        var (startUtc, dayDates, dayLabels) = BuildSevenDayWindow(nowUtc);

        var sessions7d = await db.LabSessions.AsNoTracking()
            .Where(s => s.StartTime >= startUtc)
            .Select(s => s.StartTime)
            .ToListAsync(cancellationToken);

        var alerts7d = await db.MonitoringAlerts.AsNoTracking()
            .Where(a => a.CreatedAt >= startUtc)
            .Select(a => a.CreatedAt)
            .ToListAsync(cancellationToken);

        var sessionCountsByDay = BucketByLocalDay(sessions7d, dayDates);
        var alertCountsByDay = BucketByLocalDay(alerts7d, dayDates);

        var sevenDayActivity = new List<DailySeriesPoint>(WindowDays);
        for (var i = 0; i < WindowDays; i++)
        {
            sevenDayActivity.Add(new DailySeriesPoint(
                dayLabels[i],
                sessionCountsByDay[i],
                alertCountsByDay[i]));
        }

        var computers = await db.Computers.AsNoTracking()
            .Select(c => c.Status)
            .ToListAsync(cancellationToken);

        var workstationStatus = BuildWorkstationStatusSlices(computers);

        var students = await db.Students.AsNoTracking()
            .Where(s => s.Status != RecordStatus.Archived)
            .Select(s => new { s.Status, s.LockoutEndUtc })
            .ToListAsync(cancellationToken);

        var teachers = await db.Teachers.AsNoTracking()
            .Where(t => t.Status != RecordStatus.Archived)
            .Select(t => new { t.Status, t.LockoutEndUtc })
            .ToListAsync(cancellationToken);

        var admins = await db.Admins.AsNoTracking()
            .Select(a => new { a.IsActive, a.LockoutEndUtc })
            .ToListAsync(cancellationToken);

        var accountHealth = new List<AccountHealthRow>
        {
            BuildAccountHealthRow(
                "Students",
                students.Count(s => IsActiveStatus(s.Status)),
                students.Count(s => !IsActiveStatus(s.Status)),
                students.Count(s => s.LockoutEndUtc.HasValue && ToUtc(s.LockoutEndUtc.Value) > nowUtc),
                "/Admin/Students"),
            BuildAccountHealthRow(
                "Teachers",
                teachers.Count(t => IsActiveStatus(t.Status)),
                teachers.Count(t => !IsActiveStatus(t.Status)),
                teachers.Count(t => t.LockoutEndUtc.HasValue && ToUtc(t.LockoutEndUtc.Value) > nowUtc),
                "/Admin/Teachers"),
            BuildAccountHealthRow(
                "Admins",
                admins.Count(a => a.IsActive),
                admins.Count(a => !a.IsActive),
                admins.Count(a => a.LockoutEndUtc.HasValue && ToUtc(a.LockoutEndUtc.Value) > nowUtc),
                "/Admin/AdminAccounts")
        };

        var rules = await db.RestrictionRules.AsNoTracking()
            .Where(r => r.IsActive)
            .Select(r => new { r.RuleType, r.Mode })
            .ToListAsync(cancellationToken);

        var blacklistCount = await db.BlacklistItems.AsNoTracking()
            .CountAsync(b => b.IsActive, cancellationToken);

        var policyDistribution = new List<HorizontalBarItem>
        {
            new("Blocked Websites", rules.Count(r => r.RuleType == "Website" && r.Mode != "Allow"), "Website policy rules", "#B91C1C"),
            new("Allowed Websites", rules.Count(r => r.RuleType == "Website" && r.Mode == "Allow"), "Whitelist exceptions", "#2F7D4F"),
            new("Monitored Apps", rules.Count(r => r.RuleType == "Application"), "Activity tracking rules", "#1D4ED8"),
            new("Blacklist Entries", blacklistCount, "Global blacklist items", "#B45309")
        };

        var topWebsites = await GetTopWebsitesAsync(db, startUtc, cancellationToken);
        var activeClassesCount = await db.Classes.AsNoTracking().CountAsync(c => !c.IsArchived, cancellationToken);
        var openAlertGroupsCount = await db.MonitoringAlerts.AsNoTracking()
            .Where(a => !a.IsAcknowledged && a.DismissedAt == null)
            .Select(a => a.GroupKey)
            .Distinct()
            .CountAsync(cancellationToken);

        return new AdminDashboardChartsViewModel(
            sevenDayActivity,
            workstationStatus,
            accountHealth,
            policyDistribution,
            topWebsites,
            activeClassesCount,
            openAlertGroupsCount,
            sessions7d.Count,
            alerts7d.Count);
    }

    public static async Task<TeacherDashboardChartsViewModel> BuildTeacherDashboardAsync(
        ApplicationDbContext db,
        LabSessionSummary lab,
        IMonitoringService? monitoring = null,
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        var nowUtc = ToUtc(utcNow ?? DateTime.UtcNow);
        var (startUtc, dayDates, dayLabels) = BuildSevenDayWindow(nowUtc);

        var sessions = await db.LabSessions.AsNoTracking()
            .Where(s => s.StartTime >= startUtc || s.EndTime == null || s.EndTime > startUtc)
            .Select(s => new { s.StartTime, s.EndTime, s.PauseTime, s.Status, s.IsActive })
            .ToListAsync(cancellationToken);

        var idleIntervals = await db.IdleIntervals.AsNoTracking()
            .Where(i => i.StartedAt >= startUtc || i.EndedAt == null || i.EndedAt > startUtc)
            .Select(i => new { i.StartedAt, i.EndedAt })
            .ToListAsync(cancellationToken);

        var sessionCountsByDay = BucketByLocalDay(
            sessions.Where(s => ToUtc(s.StartTime) >= startUtc).Select(s => s.StartTime),
            dayDates);

        var sevenDayMinutes = new List<DailySeriesPoint>(WindowDays);
        var totalActiveMinutes = 0;
        var totalIdleMinutes = 0;

        for (var i = 0; i < WindowDays; i++)
        {
            var localDayStart = dayDates[i];
            var dayStartUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localDayStart, DateTimeKind.Unspecified), TimeZoneInfo.Local);
            var dayEndUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localDayStart.AddDays(1), DateTimeKind.Unspecified), TimeZoneInfo.Local);
            if (dayEndUtc > nowUtc) dayEndUtc = nowUtc;

            var daySessionMinutes = 0d;
            if (dayEndUtc > dayStartUtc)
            {
                foreach (var s in sessions)
                {
                    var sStart = ToUtc(s.StartTime);
                    var sEnd = s.EndTime.HasValue
                        ? ToUtc(s.EndTime.Value)
                        : (s.Status == LabSessionStatus.Paused && s.PauseTime.HasValue ? ToUtc(s.PauseTime.Value) : nowUtc);
                    var overlap = OverlapMinutes(sStart, sEnd, dayStartUtc, dayEndUtc);
                    daySessionMinutes += overlap;
                }
            }

            var dayIdleMinutes = 0d;
            if (dayEndUtc > dayStartUtc && daySessionMinutes > 0)
            {
                foreach (var idle in idleIntervals)
                {
                    var iStart = ToUtc(idle.StartedAt);
                    var iEnd = idle.EndedAt.HasValue ? ToUtc(idle.EndedAt.Value) : nowUtc;
                    dayIdleMinutes += OverlapMinutes(iStart, iEnd, dayStartUtc, dayEndUtc);
                }
            }

            var roundedIdle = (int)Math.Round(Math.Min(daySessionMinutes, dayIdleMinutes));
            var roundedActive = Math.Max(0, (int)Math.Round(daySessionMinutes) - roundedIdle);

            totalActiveMinutes += roundedActive;
            totalIdleMinutes += roundedIdle;

            sevenDayMinutes.Add(new DailySeriesPoint(
                dayLabels[i],
                roundedActive,
                roundedIdle,
                sessionCountsByDay[i]));
        }

        // Live workstation state: combines registered lab workstations with connected client idle status
        var totalWorkstations = await db.Computers.AsNoTracking()
            .CountAsync(c => c.Status != WorkstationStatus.Archived, cancellationToken);

        var connected = monitoring?.ActiveStudents ?? Array.Empty<StudentConnectionMessage>();
        var idleSet = (monitoring?.IdleStatus ?? Array.Empty<IdleStatusMessage>())
            .Where(s => s.IsIdle)
            .Select(s => s.ConnectionId)
            .ToHashSet(StringComparer.Ordinal);

        int liveIdle = 0;
        int liveActive = 0;
        foreach (var client in connected)
        {
            if (idleSet.Contains(client.ConnectionId)) liveIdle++;
            else liveActive++;
        }

        var pausedCount = lab.PausedStudents;
        var runningDisplay = lab.IsPaused ? Math.Max(0, liveActive - pausedCount) : liveActive;
        var offlineCount = Math.Max(0, totalWorkstations - connected.Count);

        var liveWorkstationState = new List<ChartSlice>
        {
            new("Active", runningDisplay, "#2F7D4F", "/Teacher/Monitoring"),
            new("Paused", pausedCount, "#B45309", "/Teacher/Sessions"),
            new("Idle", liveIdle, "#D97706", "/Teacher/Monitoring"),
            new("Offline", offlineCount, "#94A3A0", "/Admin/Computers")
        };

        var alertRows = await db.MonitoringAlerts.AsNoTracking()
            .Select(a => new { a.GroupKey, a.IsAcknowledged, a.DismissedAt, a.LastSeenAt, a.MonitoringAlertId })
            .ToListAsync(cancellationToken);

        var groupedAlerts = alertRows
            .GroupBy(a => a.GroupKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.MonitoringAlertId).First())
            .ToList();

        var openAlerts = groupedAlerts.Count(a => !a.IsAcknowledged && a.DismissedAt == null);
        var ackAlerts = groupedAlerts.Count(a => a.IsAcknowledged && a.DismissedAt == null);
        var dismissedAlerts = groupedAlerts.Count(a => a.DismissedAt != null);

        var alertStatusBreakdown = new List<ChartSlice>
        {
            new("Open", openAlerts, "#B91C1C", "/Teacher/Alerts"),
            new("Acknowledged", ackAlerts, "#1D4ED8", "/Teacher/Alerts?includeAcknowledged=true"),
            new("Dismissed", dismissedAlerts, "#68776C", "/Teacher/Alerts?status=Dismissed")
        };

        var topWebsites = await GetTopWebsitesAsync(db, startUtc, cancellationToken);

        var commands7d = await db.RemoteCommandLogs.AsNoTracking()
            .Where(c => c.Timestamp >= startUtc)
            .Select(c => c.Command)
            .ToListAsync(cancellationToken);

        var commandBreakdown = commands7d
            .GroupBy(c => string.IsNullOrWhiteSpace(c) ? "Command" : c.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(g => new HorizontalBarItem(FormatCommandLabel(g.Key), g.Count(), g.Key, "#286744"))
            .ToList();

        var activeClassesCount = await db.Classes.AsNoTracking().CountAsync(c => !c.IsArchived, cancellationToken);
        var totalStudentsCount = await db.Students.AsNoTracking().CountAsync(s => s.Status != RecordStatus.Archived, cancellationToken);

        return new TeacherDashboardChartsViewModel(
            lab,
            sevenDayMinutes,
            liveWorkstationState,
            alertStatusBreakdown,
            topWebsites,
            commandBreakdown,
            openAlerts,
            sessions.Count(s => ToUtc(s.StartTime) >= startUtc),
            totalActiveMinutes,
            totalIdleMinutes,
            commands7d.Count,
            activeClassesCount,
            totalStudentsCount,
            totalWorkstations);
    }

    private static List<ChartSlice> BuildWorkstationStatusSlices(IEnumerable<string> statuses)
    {
        int available = 0, inUse = 0, assigned = 0, maintenance = 0, archived = 0;
        foreach (var raw in statuses)
        {
            if (string.Equals(raw, WorkstationStatus.InUse, StringComparison.OrdinalIgnoreCase)) inUse++;
            else if (string.Equals(raw, WorkstationStatus.Assigned, StringComparison.OrdinalIgnoreCase)) assigned++;
            else if (string.Equals(raw, WorkstationStatus.Maintenance, StringComparison.OrdinalIgnoreCase)) maintenance++;
            else if (string.Equals(raw, WorkstationStatus.Archived, StringComparison.OrdinalIgnoreCase)) archived++;
            else available++;
        }

        return new List<ChartSlice>
        {
            new("Available", available, "#2F7D4F", "/Admin/Computers"),
            new("In Use", inUse, "#1D4ED8", "/Admin/Computers"),
            new("Assigned", assigned, "#0F766E", "/Admin/Computers"),
            new("Maintenance", maintenance, "#B45309", "/Admin/Computers"),
            new("Archived", archived, "#94A3A0", "/Admin/Computers")
        };
    }

    private static AccountHealthRow BuildAccountHealthRow(string roleLabel, int active, int inactive, int locked, string href) =>
        new(roleLabel, active, inactive, locked, href);

    private static async Task<List<HorizontalBarItem>> GetTopWebsitesAsync(
        ApplicationDbContext db,
        DateTime startUtc,
        CancellationToken cancellationToken)
    {
        var logs = await db.WebsiteUsageLogs.AsNoTracking()
            .Where(w => w.Timestamp >= startUtc)
            .Select(w => new { w.Domain, w.Browser })
            .ToListAsync(cancellationToken);

        return logs
            .Where(w => !string.IsNullOrWhiteSpace(w.Domain))
            .GroupBy(w => w.Domain.Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(g =>
            {
                var topBrowser = g
                    .Where(x => !string.IsNullOrWhiteSpace(x.Browser))
                    .GroupBy(x => x.Browser.Trim().ToLowerInvariant())
                    .OrderByDescending(b => b.Count())
                    .Select(b => b.Key)
                    .FirstOrDefault();
                return new HorizontalBarItem(
                    g.Key,
                    g.Count(),
                    string.IsNullOrEmpty(topBrowser) ? "visits" : topBrowser,
                    "#286744");
            })
            .ToList();
    }

    private static (DateTime StartUtc, DateTime[] DayDates, string[] DayLabels) BuildSevenDayWindow(DateTime nowUtc)
    {
        var todayLocal = nowUtc.ToLocalTime().Date;
        var firstLocalDay = todayLocal.AddDays(-(WindowDays - 1));
        var startUtc = TimeZoneInfo.ConvertTimeToUtc(
            DateTime.SpecifyKind(firstLocalDay, DateTimeKind.Unspecified),
            TimeZoneInfo.Local);

        var dayDates = new DateTime[WindowDays];
        var dayLabels = new string[WindowDays];
        for (var i = 0; i < WindowDays; i++)
        {
            var d = firstLocalDay.AddDays(i);
            dayDates[i] = d;
            dayLabels[i] = d.ToString("ddd d");
        }

        return (startUtc, dayDates, dayLabels);
    }

    private static int[] BucketByLocalDay(IEnumerable<DateTime> timestamps, DateTime[] dayDates)
    {
        var counts = new int[dayDates.Length];
        foreach (var raw in timestamps)
        {
            var localDate = raw.ToDisplayLocal().Date;
            var index = (int)(localDate - dayDates[0]).TotalDays;
            if (index >= 0 && index < counts.Length)
                counts[index]++;
        }
        return counts;
    }

    private static double OverlapMinutes(DateTime startUtc, DateTime endUtc, DateTime windowStartUtc, DateTime windowEndUtc)
    {
        var clippedStart = startUtc < windowStartUtc ? windowStartUtc : startUtc;
        var clippedEnd = endUtc > windowEndUtc ? windowEndUtc : endUtc;
        return clippedEnd > clippedStart ? (clippedEnd - clippedStart).TotalMinutes : 0d;
    }

    private static bool IsActiveStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) || string.Equals(status, RecordStatus.Active, StringComparison.OrdinalIgnoreCase);

    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value
    };

    private static string FormatCommandLabel(string command) => command switch
    {
        "LockStudent" => "Lock PC",
        "UnlockStudent" => "Unlock PC",
        "ForceLogout" => "Force Log Out",
        "SendWarningPopup" => "Warning Popup",
        "RemoteControlStarted" => "Remote Support",
        "RemoteControlStopped" => "End Remote",
        "RestartStudent" => "Restart PC",
        "ShutdownStudent" => "Shutdown PC",
        _ => command
    };
}