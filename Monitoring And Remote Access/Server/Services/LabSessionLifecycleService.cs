using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Server.Data;
using Server.Hubs;
using Shared.Contracts;

namespace Server.Services;

public sealed class LabSessionLifecycleService
{
    private readonly ApplicationDbContext _db;
    private readonly IHubContext<RemoteMonitoringHub> _hub;
    private readonly IWorkstationRegistrationService _workstations;
    private readonly SessionManagerService? _lab;

    public LabSessionLifecycleService(
        ApplicationDbContext db,
        IHubContext<RemoteMonitoringHub> hub,
        IWorkstationRegistrationService? workstations = null,
        SessionManagerService? lab = null)
    { _db = db; _hub = hub; _lab = lab; _workstations = workstations ?? new WorkstationRegistrationService(db, lab); }

    /// <summary>
    /// The lab a teacher has open, for the Dashboard and Sessions pages: its
    /// state, who started it, under which rule, and how many students have
    /// signed in to it. The Dashboard used to count only the students'
    /// sessions, so a lab a teacher had just started read as "0 active" to an
    /// administrator until someone signed in.
    /// </summary>
    public async Task<Server.Models.LabSessionSummary> DescribeLabAsync(CancellationToken cancellationToken = default)
    {
        var state = _lab?.Snapshot() ?? new GlobalSessionMessage("None", 0, null);
        var open = state.Status is "Running" or "Paused";

        // The rule chosen at start, or the default rule when the teacher left it on the default.
        var ruleId = open ? _lab?.LabRuleId : null;
        var rule = !open ? null : ruleId.HasValue
            ? await _db.SessionRules.AsNoTracking().FirstOrDefaultAsync(r => r.SessionRuleId == ruleId.Value, cancellationToken)
            : await _db.SessionRules.AsNoTracking().FirstOrDefaultAsync(r => r.IsActive && r.IsDefault, cancellationToken);
        var teacherId = _lab?.LabTeacherId;
        var startedBy = teacherId.HasValue
            ? await _db.Teachers.AsNoTracking().Where(t => t.TeacherId == teacherId.Value)
                .Select(t => (t.FirstName + " " + t.LastName).Trim()).FirstOrDefaultAsync(cancellationToken)
            : null;

        var running = await _db.LabSessions.CountAsync(s => s.IsActive && s.Status == LabSessionStatus.Running, cancellationToken);
        var paused = await _db.LabSessions.CountAsync(s => s.IsActive && s.Status == LabSessionStatus.Paused, cancellationToken);
        return new Server.Models.LabSessionSummary(state.Status, state.ElapsedSeconds, state.StartedAt, rule, startedBy, running, paused);
    }

    public async Task<int> EndExpiredSessionsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var sessions = await _db.LabSessions.Include(s => s.SessionRule).Include(s => s.Computer)
            .Where(s => s.IsActive && s.Status == LabSessionStatus.Running)
            .ToListAsync(cancellationToken);
        var ended = 0;
        foreach (var session in sessions)
        {
            var duration = session.MaxDurationMinutes ?? session.SessionRule?.MaxDurationMinutes;
            if (!duration.HasValue || duration.Value <= 0 || GetElapsedSeconds(session, now) < duration.Value * 60) continue;
            End(session, now); ended++;
        }
        if (ended == 0)
        {
            if (_lab is { IsLabOpen: true } &&
                !await _db.LabSessions.AnyAsync(s => s.IsActive && s.Status != LabSessionStatus.Ended, cancellationToken))
            {
                var labRule = _lab.LabRuleId is int labRuleId
                    ? await _db.SessionRules.AsNoTracking().FirstOrDefaultAsync(r => r.SessionRuleId == labRuleId && r.IsActive, cancellationToken)
                    : await _db.SessionRules.AsNoTracking().FirstOrDefaultAsync(r => r.IsActive && r.IsDefault, cancellationToken);
                if (labRule is { MaxDurationMinutes: > 0 } && _lab.ElapsedSeconds >= labRule.MaxDurationMinutes * 60)
                    _lab.EndSession();
            }
            return 0;
        }
        var closedRemoteSessions = await CloseRemoteSessionsAsync(sessions.Where(s => !s.IsActive), cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await NotifyRemoteSessionsClosedAsync(closedRemoteSessions, cancellationToken);
        await _hub.Clients.Users(sessions.Where(s => !s.IsActive).Select(s => s.StudentId.ToString()).Distinct().ToList())
            .SendAsync(HubEventNames.SessionEnded, cancellationToken);
        if (_lab is { IsLabOpen: true } &&
            !await _db.LabSessions.AnyAsync(s => s.IsActive && s.Status != LabSessionStatus.Ended, cancellationToken))
        {
            _lab.EndSession();
        }
        return ended;
    }

    public async Task EndAsync(Server.Models.LabSession session, CancellationToken cancellationToken = default)
    {
        if (!session.IsActive && session.Status == LabSessionStatus.Ended) return;
        if (session.ComputerId.HasValue && session.Computer is null)
            await _db.Entry(session).Reference(s => s.Computer).LoadAsync(cancellationToken);
        End(session, DateTime.UtcNow);
        var closedRemoteSessions = await CloseRemoteSessionsAsync(new[] { session }, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await NotifyRemoteSessionsClosedAsync(closedRemoteSessions, cancellationToken);
        // Explicit teacher End requests a restart. Ordinary logout, account
        // deactivation and timeout notifications retain their separate behavior.
        await _hub.Clients.User(session.StudentId.ToString()).SendAsync(HubEventNames.RestartStudent, cancellationToken);
        await _hub.Clients.User(session.StudentId.ToString()).SendAsync(HubEventNames.SessionEnded, cancellationToken);
    }

    public Task NotifyStateAsync(Server.Models.LabSession session, CancellationToken cancellationToken = default) =>
        _hub.Clients.User(session.StudentId.ToString())
            .SendAsync(HubEventNames.GlobalSessionState, CreateState(session), cancellationToken);

    public async Task NotifyStatesAsync(IEnumerable<Server.Models.LabSession> sessions, CancellationToken cancellationToken = default)
    {
        foreach (var session in sessions)
            await NotifyStateAsync(session, cancellationToken);
    }

    public static GlobalSessionMessage CreateState(Server.Models.LabSession session)
    {
        var elapsed = GetElapsedSeconds(session, DateTime.UtcNow);
        return new GlobalSessionMessage(session.Status, elapsed, ToUtc(session.StartTime));
    }

    /// <summary>
    /// Session timestamps are always written as UTC, but SQLite returns them with
    /// <see cref="DateTimeKind.Unspecified"/>. Calling ToUniversalTime() on those
    /// would treat them as local and shift them by the machine's offset, so a
    /// brand new session reads as hours old and expires immediately.
    /// </summary>
    private static DateTime ToUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Local => value.ToUniversalTime(),
        DateTimeKind.Unspecified => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        _ => value
    };

    public static int GetElapsedSeconds(Server.Models.LabSession session, DateTime now)
    {
        var effectiveNow = session.Status switch
        {
            LabSessionStatus.Paused when session.PauseTime.HasValue => ToUtc(session.PauseTime.Value),
            LabSessionStatus.Ended when session.EndTime.HasValue => ToUtc(session.EndTime.Value),
            _ => ToUtc(now)
        };
        return Math.Max(0, (int)(effectiveNow - ToUtc(session.StartTime)).TotalSeconds - session.AccumulatedPauseSeconds);
    }

    public async Task<Server.Models.LabSession> EnsureStudentSessionAsync(
        int studentId,
        string pcName,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        return await _workstations.EnsureStudentSessionAsync(studentId, pcName, ipAddress, cancellationToken);
    }

    public async Task<int> EndStudentSessionsAsync(
        int studentId,
        string? pcName = null,
        CancellationToken cancellationToken = default)
    {
        var query = _db.LabSessions.Include(s => s.Computer)
            .Where(s => s.StudentId == studentId && s.IsActive && s.Status != LabSessionStatus.Ended);
        if (!string.IsNullOrWhiteSpace(pcName))
            query = query.Where(s => s.PCName == pcName);
        var sessions = await query.ToListAsync(cancellationToken);
        foreach (var session in sessions) End(session, DateTime.UtcNow);
        if (sessions.Count > 0)
        {
            var closedRemoteSessions = await CloseRemoteSessionsAsync(sessions, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyRemoteSessionsClosedAsync(closedRemoteSessions, cancellationToken);
        }
        return sessions.Count;
    }

    public async Task<int> EndStudentSessionsAndNotifyAsync(
        int studentId,
        string? pcName = null,
        CancellationToken cancellationToken = default)
    {
        var ended = await EndStudentSessionsAsync(studentId, pcName, cancellationToken);
        if (ended > 0)
            await _hub.Clients.User(studentId.ToString()).SendAsync(HubEventNames.SessionEnded, cancellationToken);
        return ended;
    }

    public async Task<int> EndTeacherSessionsAsync(int teacherId, CancellationToken cancellationToken = default)
    {
        var sessions = await _db.LabSessions.Include(s => s.Computer)
            .Where(s => s.TeacherId == teacherId && s.IsActive && s.Status != LabSessionStatus.Ended)
            .ToListAsync(cancellationToken);
        foreach (var session in sessions) End(session, DateTime.UtcNow);
        if (sessions.Count > 0)
        {
            var closedRemoteSessions = await CloseRemoteSessionsAsync(sessions, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyRemoteSessionsClosedAsync(closedRemoteSessions, cancellationToken);
            await _hub.Clients.Users(sessions.Select(s => s.StudentId.ToString()).Distinct().ToList())
                .SendAsync(HubEventNames.SessionEnded, cancellationToken);
        }
        return sessions.Count;
    }

    /// <summary>
    /// Starts the lab for every student on every computer. Each student already
    /// signed in begins a fresh session now under <paramref name="rule"/>: the
    /// timer goes back to zero and a paused screen is released. Students who sign
    /// in later get their session at sign-in, as always, and join under the same
    /// rule, which is recorded here first so a sign-in during the restart is not
    /// missed.
    /// </summary>
    /// <remarks>
    /// The sessions are restarted in place rather than ended and replaced. Ending
    /// one tells the student client the session is over, which closes it, so the
    /// whole room would be signed out by the very action meant to start them.
    /// </remarks>
    public async Task<int> StartAllSessionsAsync(
        Server.Models.SessionRule? rule,
        int? teacherId = null,
        CancellationToken cancellationToken = default)
    {
        _lab?.StartLab(rule?.SessionRuleId, teacherId);
        var sessions = await _db.LabSessions
            .Where(s => s.IsActive && s.Status != LabSessionStatus.Ended)
            .ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var session in sessions)
        {
            session.StartTime = now;
            session.PauseTime = null;
            session.AccumulatedPauseSeconds = 0;
            session.Status = LabSessionStatus.Running;
            session.SessionRuleId = rule?.SessionRuleId;
            session.MaxDurationMinutes = rule?.MaxDurationMinutes;
            // A student with no class or adviser had a session tied to no teacher;
            // it now belongs to the teacher running the lab, in the records too.
            session.TeacherId ??= teacherId;
        }
        if (sessions.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyStatesAsync(sessions, cancellationToken);
        }
        // The teacher running the lab now decides which of their rules apply to
        // everyone, so every connected student fetches its rules again.
        await _hub.Clients.Group(HubEventNames.StudentsGroup)
            .SendAsync(HubEventNames.PolicyRefreshRequired, cancellationToken);
        return sessions.Count;
    }

    public async Task<int> PauseAllSessionsAsync(CancellationToken cancellationToken = default)
    {
        // The lab-wide teacher pause freezes every active session. Per-session
        // AllowPause rules still govern the individual pause action.
        _lab?.PauseSession();
        var sessions = await _db.LabSessions
            .Where(s => s.IsActive && s.Status == LabSessionStatus.Running)
            .ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var session in sessions)
        {
            session.Status = LabSessionStatus.Paused;
            session.PauseTime = now;
        }
        if (sessions.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyStatesAsync(sessions, cancellationToken);
        }
        return sessions.Count;
    }

    public async Task<int> ResumeAllSessionsAsync(CancellationToken cancellationToken = default)
    {
        _lab?.ResumeLab();
        var sessions = await _db.LabSessions
            .Where(s => s.IsActive && s.Status == LabSessionStatus.Paused)
            .ToListAsync(cancellationToken);
        var now = DateTime.UtcNow;
        foreach (var session in sessions)
        {
            if (session.PauseTime.HasValue)
                session.AccumulatedPauseSeconds += Math.Max(0, (int)(now - session.PauseTime.Value).TotalSeconds);
            session.PauseTime = null;
            session.Status = LabSessionStatus.Running;
        }
        if (sessions.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyStatesAsync(sessions, cancellationToken);
        }
        return sessions.Count;
    }

    public async Task<int> EndAllSessionsAsync(CancellationToken cancellationToken = default)
    {
        // The lab is over, whoever ended it; the next sign-in goes back to the
        // default rule.
        _lab?.EndSession();
        var sessions = await _db.LabSessions.Include(s => s.Computer)
            .Where(s => s.IsActive && s.Status != LabSessionStatus.Ended)
            .ToListAsync(cancellationToken);
        foreach (var session in sessions) End(session, DateTime.UtcNow);
        if (sessions.Count > 0)
        {
            var closedRemoteSessions = await CloseRemoteSessionsAsync(sessions, cancellationToken);
            await _db.SaveChangesAsync(cancellationToken);
            await NotifyRemoteSessionsClosedAsync(closedRemoteSessions, cancellationToken);

            // Only the students whose sessions actually ended, and only when there
            // were any. RestartStudent reboots with /r /f and takes unsaved work
            // with it, so the audience has to be exactly right: broadcasting to the
            // whole student group would also reboot a student who had just signed
            // in with no session, and sending outside this guard would reboot the
            // room when "End all" was pressed with nothing running. Addressing the
            // users rather than the group already excludes teacher and admin PCs.
            // Restart goes first so the client can suppress the generic logout
            // dialog that follows.
            var endedStudents = sessions.Select(s => s.StudentId.ToString()).Distinct().ToList();
            await _hub.Clients.Users(endedStudents).SendAsync(HubEventNames.RestartStudent, cancellationToken);
            await _hub.Clients.Users(endedStudents).SendAsync(HubEventNames.SessionEnded, cancellationToken);
        }
        return sessions.Count;
    }

    public async Task<int> CloseRemoteSessionsForRuleAsync(int sessionRuleId, CancellationToken cancellationToken = default)
    {
        var sessions = await _db.LabSessions.AsNoTracking()
            .Where(session => session.IsActive && session.SessionRuleId == sessionRuleId)
            .ToListAsync(cancellationToken);
        var remoteSessions = await CloseRemoteSessionsAsync(sessions, cancellationToken);
        if (remoteSessions.Count == 0) return 0;

        await _db.SaveChangesAsync(cancellationToken);
        await NotifyRemoteSessionsClosedAsync(remoteSessions, cancellationToken);
        return remoteSessions.Count;
    }

    private async Task<List<Server.Models.RemoteControlSession>> CloseRemoteSessionsAsync(
        IEnumerable<Server.Models.LabSession> sessions,
        CancellationToken cancellationToken)
    {
        var sessionList = sessions.ToList();
        var studentIds = sessionList.Select(session => session.StudentId).Distinct().ToList();
        var studentNumbers = await _db.Students.AsNoTracking()
            .Where(student => studentIds.Contains(student.Id))
            .Select(student => student.StudentNumber)
            .ToListAsync(cancellationToken);
        var pcNames = sessionList.Select(s => s.PCName).Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToList();
        if (studentNumbers.Count == 0 && pcNames.Count == 0) return new List<Server.Models.RemoteControlSession>();
        var remoteSessions = await _db.RemoteControlSessions
            .Where(remote => remote.IsActive &&
                (studentNumbers.Contains(remote.StudentId) || pcNames.Contains(remote.PcName)))
            .ToListAsync(cancellationToken);
        foreach (var remote in remoteSessions)
        {
            remote.IsActive = false;
            remote.EndedAt = DateTime.UtcNow;
        }
        return remoteSessions;
    }

    private async Task NotifyRemoteSessionsClosedAsync(
        IEnumerable<Server.Models.RemoteControlSession> sessions,
        CancellationToken cancellationToken)
    {
        foreach (var remote in sessions.DistinctBy(session => session.ConnectionId))
            await _hub.Clients.Client(remote.ConnectionId).SendAsync(HubEventNames.RemoteControlState,
                new RemoteControlStateMessage(remote.StudentId, false, DateTime.UtcNow), cancellationToken);
    }

    private static void End(Server.Models.LabSession session, DateTime endedAt)
    {
        if (session.Status == LabSessionStatus.Paused && session.PauseTime.HasValue)
            session.AccumulatedPauseSeconds += Math.Max(0, (int)(ToUtc(endedAt) - ToUtc(session.PauseTime.Value)).TotalSeconds);
        session.PauseTime = null;
        session.IsActive = false; session.Status = LabSessionStatus.Ended; session.EndTime ??= endedAt;
        if (session.Computer is not null)
            session.Computer.Status = string.IsNullOrWhiteSpace(session.Computer.AssignedTo) ? "Available" : "Assigned";
    }
}
