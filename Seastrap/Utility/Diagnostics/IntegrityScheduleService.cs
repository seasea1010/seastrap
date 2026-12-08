namespace Seastrap.Utility.Diagnostics
{
    /// <summary>
    /// Item 86: periodic integrity recheck schedule.
    ///
    /// Honest scope: Tide has no always-running background service
    /// and this does not create a Windows scheduled task, so a due
    /// check runs when the diagnostics page is opened (and hourly
    /// while it stays open), or immediately via "run now". The
    /// schedule, last run and verdict persist in
    /// <see cref="DiagnosticsState"/>; every run is also appended
    /// to the integrity audit log (item 88) so scheduled checks
    /// are visible alongside install-time verifications.
    /// </summary>
    public static class IntegrityScheduleService
    {
        private const string LOG_IDENT = "IntegrityScheduleService";

        public static readonly int[] AllowedIntervalDays = { 1, 7, 30 };

        public static bool IsDue(DiagnosticsState state, DateTimeOffset nowUtc)
        {
            if (!state.IntegrityScheduleEnabled)
                return false;

            if (state.LastIntegrityCheckUtc is null)
                return true;

            return nowUtc - state.LastIntegrityCheckUtc.Value
                   >= TimeSpan.FromDays(state.IntegrityIntervalDays);
        }

        public static DateTimeOffset? NextDueUtc(DiagnosticsState state)
        {
            if (!state.IntegrityScheduleEnabled)
                return null;

            if (state.LastIntegrityCheckUtc is null)
                return DateTimeOffset.UtcNow;

            return state.LastIntegrityCheckUtc.Value.AddDays(state.IntegrityIntervalDays);
        }

        /// <summary>
        /// Runs the installed-build re-verification now, records
        /// the outcome in <paramref name="state"/> (and saves it),
        /// and appends it to the audit log. Returns the report, or
        /// null when no Player build is installed (the schedule is
        /// then left due, so it retries once one exists).
        /// </summary>
        public static async Task<IntegrityReport?> RunNowAsync(DiagnosticsState state)
        {
            IntegrityReport? report = await ReverificationService.CheckInstalledAsync();

            if (report is null)
            {
                App.Logger.WriteLine(LOG_IDENT,
                    "Scheduled integrity recheck skipped: no installed Player build");
                return null;
            }

            state.LastIntegrityCheckUtc = DateTimeOffset.UtcNow;
            state.LastIntegrityPassed = report.Passed;
            state.LastIntegrityGuid = report.VersionGuid ?? String.Empty;
            state.LastIntegrityFindings = report.Findings?.Count ?? 0;
            state.Save();

            IntegrityAuditLog.Append(report, "diagnostics-scheduled-recheck");

            App.Logger.WriteLine(LOG_IDENT,
                $"Integrity recheck of {report.VersionGuid}: {(report.Passed ? "PASSED" : "FAILED")}");

            return report;
        }
    }
}
