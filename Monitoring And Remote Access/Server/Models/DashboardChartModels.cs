namespace Server.Models;

public sealed record ChartSlice(string Label, int Value, string Color, string? Href = null);

public sealed record DailySeriesPoint(string Label, int Primary, int Secondary, int Tertiary = 0);

public sealed record HorizontalBarItem(string Label, int Value, string? Note = null, string? Color = null);

public sealed record AccountHealthRow(string RoleLabel, int Active, int Inactive, int Locked, string Href);

public sealed record AdminDashboardChartsViewModel(
    IReadOnlyList<DailySeriesPoint> SevenDayActivity,
    IReadOnlyList<ChartSlice> WorkstationStatus,
    IReadOnlyList<AccountHealthRow> AccountHealth,
    IReadOnlyList<HorizontalBarItem> PolicyDistribution,
    IReadOnlyList<HorizontalBarItem> TopWebsites,
    int ActiveClassesCount,
    int OpenAlertGroupsCount,
    int TotalSessions7Days,
    int TotalAlerts7Days);

public sealed record TeacherDashboardChartsViewModel(
    LabSessionSummary Lab,
    IReadOnlyList<DailySeriesPoint> SevenDayLabMinutes,
    IReadOnlyList<ChartSlice> LiveWorkstationState,
    IReadOnlyList<ChartSlice> AlertStatusBreakdown,
    IReadOnlyList<HorizontalBarItem> TopWebsites,
    IReadOnlyList<HorizontalBarItem> CommandBreakdown,
    int OpenAlertGroupsCount,
    int TotalSessions7Days,
    int TotalActiveMinutes7Days,
    int TotalIdleMinutes7Days,
    int TotalCommands7Days,
    int ActiveClassesCount,
    int TotalStudentsCount,
    int TotalWorkstationsCount);