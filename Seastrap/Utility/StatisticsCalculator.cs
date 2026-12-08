namespace Seastrap.Utility
{
    public enum StatisticsRange
    {
        Day,
        Week,
        Month
    }

    /// <summary>One bar of the play-time graph.</summary>
    public class PlayTimeBucket
    {
        public DateTime Start { get; set; }

        public TimeSpan Duration { get; set; } = TimeSpan.Zero;
    }

    /// <summary>Play time aggregated for one game (ranking, item 52).</summary>
    public class GamePlayTime
    {
        public long UniverseId { get; set; }

        public long PlaceId { get; set; }

        public TimeSpan Duration { get; set; } = TimeSpan.Zero;

        public int Sessions { get; set; }

        public DateTime LastPlayed { get; set; }
    }

    /// <summary>Server join statistics (item 57).</summary>
    public class ServerJoinStatistics
    {
        public int TotalJoins { get; set; }

        public int DistinctServers { get; set; }

        public int DistinctPlaces { get; set; }

        /// <summary>Joins per server type, most common first.</summary>
        public List<(ServerType Type, int Joins)> ByType { get; set; } = new();

        /// <summary>The single server joined most often, if any repeats.</summary>
        public (string JobId, long PlaceId, long UniverseId, int Joins)? MostJoinedServer { get; set; }

        /// <summary>Share of joins that were to an already-visited server.</summary>
        public double RepeatJoinRate { get; set; }
    }

    /// <summary>Yearly summary (item 55, "Wrapped").</summary>
    public class YearlySummary
    {
        public int Year { get; set; }

        public TimeSpan TotalPlayTime { get; set; } = TimeSpan.Zero;

        public int Sessions { get; set; }

        public GamePlayTime? TopGame { get; set; }

        /// <summary>1-12, or 0 when there was no play that year.</summary>
        public int MostActiveMonth { get; set; }

        public TimeSpan MostActiveMonthTime { get; set; } = TimeSpan.Zero;

        public TimeSpan LongestSession { get; set; } = TimeSpan.Zero;

        public int DistinctGames { get; set; }

        public int DistinctServers { get; set; }

        public DateTime? BusiestDay { get; set; }

        public TimeSpan BusiestDayTime { get; set; } = TimeSpan.Zero;
    }

    /// <summary>
    /// Pure aggregation over recorded sessions for the statistics page.
    /// Sessions are split at bucket boundaries, so a session crossing
    /// midnight contributes to both days instead of only its start day.
    /// </summary>
    public static class StatisticsCalculator
    {
        /// <summary>
        /// Graph buckets ending today: 14 days, 12 weeks (starting Monday)
        /// or 12 months, oldest first, zero-filled.
        /// </summary>
        public static List<PlayTimeBucket> Buckets(IReadOnlyList<ActivityHistoryEntry> entries, StatisticsRange range, DateTime now)
        {
            var starts = new List<DateTime>();

            switch (range)
            {
                case StatisticsRange.Day:
                    for (int i = 13; i >= 0; i--)
                        starts.Add(now.Date.AddDays(-i));
                    break;

                case StatisticsRange.Week:
                    // Monday of the current week, then back 11 more weeks
                    int sinceMonday = ((int)now.DayOfWeek + 6) % 7;
                    var monday = now.Date.AddDays(-sinceMonday);
                    for (int i = 11; i >= 0; i--)
                        starts.Add(monday.AddDays(-7 * i));
                    break;

                case StatisticsRange.Month:
                    var month = new DateTime(now.Year, now.Month, 1);
                    for (int i = 11; i >= 0; i--)
                        starts.Add(month.AddMonths(-i));
                    break;
            }

            var buckets = starts.Select(x => new PlayTimeBucket { Start = x }).ToList();

            DateTime BucketEnd(int index)
            {
                if (index + 1 < buckets.Count)
                    return buckets[index + 1].Start;

                return range switch
                {
                    StatisticsRange.Day => buckets[index].Start.AddDays(1),
                    StatisticsRange.Week => buckets[index].Start.AddDays(7),
                    _ => buckets[index].Start.AddMonths(1)
                };
            }

            foreach (var entry in entries)
            {
                if (entry.TimeLeft <= entry.TimeJoined)
                    continue;

                for (int i = 0; i < buckets.Count; i++)
                {
                    var overlapStart = entry.TimeJoined > buckets[i].Start ? entry.TimeJoined : buckets[i].Start;
                    var end = BucketEnd(i);
                    var overlapEnd = entry.TimeLeft < end ? entry.TimeLeft : end;

                    if (overlapEnd > overlapStart)
                        buckets[i].Duration += overlapEnd - overlapStart;
                }
            }

            return buckets;
        }

        /// <summary>Every game played, most play time first.</summary>
        public static List<GamePlayTime> Ranking(IReadOnlyList<ActivityHistoryEntry> entries)
            => entries
                .GroupBy(x => x.UniverseId != 0 ? x.UniverseId : -x.PlaceId)
                .Select(g => new GamePlayTime
                {
                    UniverseId = g.First().UniverseId,
                    PlaceId = g.OrderByDescending(x => x.TimeJoined).First().PlaceId,
                    Duration = g.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration),
                    Sessions = g.Count(),
                    LastPlayed = g.Max(x => x.TimeJoined)
                })
                .OrderByDescending(x => x.Duration)
                .ThenByDescending(x => x.Sessions)
                .ToList();

        public static ServerJoinStatistics ServerJoins(IReadOnlyList<ActivityHistoryEntry> entries)
        {
            var stats = new ServerJoinStatistics
            {
                TotalJoins = entries.Count,
                DistinctPlaces = entries.Select(x => x.PlaceId).Distinct().Count(),
                ByType = entries
                    .GroupBy(x => x.ServerType)
                    .Select(g => (g.Key, g.Count()))
                    .OrderByDescending(x => x.Item2)
                    .ToList()
            };

            var withJob = entries.Where(x => !String.IsNullOrEmpty(x.JobId)).ToList();
            var byServer = withJob
                .GroupBy(x => x.JobId)
                .Select(g => new
                {
                    JobId = g.Key,
                    PlaceId = g.First().PlaceId,
                    UniverseId = g.First().UniverseId,
                    Joins = g.Count()
                })
                .OrderByDescending(x => x.Joins)
                .ToList();

            stats.DistinctServers = byServer.Count;

            if (byServer.Count > 0 && byServer[0].Joins > 1)
                stats.MostJoinedServer = (byServer[0].JobId, byServer[0].PlaceId, byServer[0].UniverseId, byServer[0].Joins);

            // joins beyond the first visit to each known server
            int repeatJoins = byServer.Sum(x => x.Joins - 1);
            stats.RepeatJoinRate = withJob.Count > 0 ? (double)repeatJoins / withJob.Count : 0;

            return stats;
        }

        /// <summary>Years with any recorded session, newest first.</summary>
        public static List<int> Years(IReadOnlyList<ActivityHistoryEntry> entries)
            => entries.Select(x => x.TimeJoined.Year).Distinct().OrderByDescending(x => x).ToList();

        public static YearlySummary Wrapped(IReadOnlyList<ActivityHistoryEntry> entries, int year)
        {
            var inYear = entries.Where(x => x.TimeJoined.Year == year).ToList();

            var summary = new YearlySummary
            {
                Year = year,
                Sessions = inYear.Count,
                TotalPlayTime = inYear.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration),
                LongestSession = inYear.Count > 0 ? inYear.Max(x => x.Duration) : TimeSpan.Zero,
                DistinctGames = inYear.Select(x => x.UniverseId != 0 ? x.UniverseId : -x.PlaceId).Distinct().Count(),
                DistinctServers = inYear.Where(x => !String.IsNullOrEmpty(x.JobId)).Select(x => x.JobId).Distinct().Count(),
                TopGame = Ranking(inYear).FirstOrDefault()
            };

            if (inYear.Count > 0)
            {
                var byMonth = inYear
                    .GroupBy(x => x.TimeJoined.Month)
                    .Select(g => new { Month = g.Key, Duration = g.Aggregate(TimeSpan.Zero, (sum, x) => sum + x.Duration) })
                    .OrderByDescending(x => x.Duration)
                    .First();

                summary.MostActiveMonth = byMonth.Month;
                summary.MostActiveMonthTime = byMonth.Duration;

                // busiest single day, with sessions split at midnight
                var byDay = new Dictionary<DateTime, TimeSpan>();

                foreach (var entry in inYear)
                {
                    var cursor = entry.TimeJoined;

                    while (cursor < entry.TimeLeft)
                    {
                        var dayEnd = cursor.Date.AddDays(1);
                        var segmentEnd = entry.TimeLeft < dayEnd ? entry.TimeLeft : dayEnd;
                        byDay[cursor.Date] = byDay.GetValueOrDefault(cursor.Date) + (segmentEnd - cursor);
                        cursor = segmentEnd;
                    }
                }

                if (byDay.Count > 0)
                {
                    var busiest = byDay.OrderByDescending(x => x.Value).First();
                    summary.BusiestDay = busiest.Key;
                    summary.BusiestDayTime = busiest.Value;
                }
            }

            return summary;
        }

        /// <summary>
        /// Session history as CSV (item 54). Access codes are deliberately
        /// left out: a CSV is for spreadsheets and sharing, and private
        /// server codes are credentials. Names are resolved by the caller.
        /// </summary>
        public static string SessionsToCsv(IReadOnlyList<ActivityHistoryEntry> entries, Func<ActivityHistoryEntry, string> gameName)
        {
            static string Escape(string value)
                => "\"" + value.Replace("\"", "\"\"") + "\"";

            var builder = new StringBuilder();
            builder.AppendLine("joined,left,duration_minutes,game,place_id,universe_id,server_type,job_id");

            foreach (var entry in entries.OrderBy(x => x.TimeJoined))
            {
                builder.AppendLine(String.Join(',',
                    Escape(entry.TimeJoined.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                    Escape(entry.TimeLeft.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                    entry.Duration.TotalMinutes.ToString("0.0", CultureInfo.InvariantCulture),
                    Escape(gameName(entry)),
                    entry.PlaceId.ToString(CultureInfo.InvariantCulture),
                    entry.UniverseId.ToString(CultureInfo.InvariantCulture),
                    Escape(entry.ServerType.ToString()),
                    Escape(entry.JobId)));
            }

            return builder.ToString();
        }
    }
}
