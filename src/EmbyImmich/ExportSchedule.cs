using System;
using System.Globalization;
using System.Linq;

namespace EmbyImmich
{
    internal static class ExportSchedule
    {
        private static readonly string[] Intervals = { "Disabled", "1", "2", "3", "6", "12", "Weekly", "Monthly" };

        internal static void Validate(ImmichConfiguration config)
        {
            if (!Intervals.Contains(config.ExportRefreshInterval))
                throw new ArgumentException("Choose a supported Export refresh schedule.");
            if (config.ExportRefreshInterval == "Disabled") return;
            if (string.IsNullOrWhiteSpace(config.AlbumIds) || string.IsNullOrWhiteSpace(config.OutputRoot) ||
                (!config.ExportPhotos && !config.ExportVideos))
                throw new ArgumentException("Save Export albums, an output directory, and media types before enabling a schedule.");
            TimeSpan time;
            if ((config.ExportRefreshInterval == "Weekly" || config.ExportRefreshInterval == "Monthly") &&
                !TimeSpan.TryParseExact(config.ExportRefreshTime, @"hh\:mm", CultureInfo.InvariantCulture, out time))
                throw new ArgumentException("Specify the schedule time as HH:mm.");
            if (config.ExportRefreshInterval == "Weekly" && (config.ExportRefreshDay < 0 || config.ExportRefreshDay > 6) ||
                config.ExportRefreshInterval == "Monthly" && (config.ExportRefreshDay < 1 || config.ExportRefreshDay > 31))
                throw new ArgumentException("Choose a valid weekly (0-6) or monthly (1-31) schedule day.");
        }

        internal static bool Same(ImmichConfiguration first, ImmichConfiguration second) =>
            first.ExportRefreshInterval == second.ExportRefreshInterval &&
            first.ExportRefreshTime == second.ExportRefreshTime && first.ExportRefreshDay == second.ExportRefreshDay &&
            first.ExportScheduleOwner == second.ExportScheduleOwner;

        internal static bool RunDue(ImmichConfiguration config, DateTimeOffset now, bool blocked,
            Action start, Action<DateTimeOffset?, string> update)
        {
            if (config.ExportRefreshInterval == "Disabled") return false;
            if (!config.ExportScheduleNextAt.HasValue)
            {
                update(Next(config, now, TimeZoneInfo.Local), "Schedule initialized.");
                return false;
            }
            if (config.ExportScheduleNextAt > now) return false;
            if (!ImageRisk.IsAcknowledged(config))
            {
                const string message = "Scheduled Export is waiting for an administrator to acknowledge cached-image exposure.";
                if (config.ExportScheduleMessage != message) update(config.ExportScheduleNextAt, message);
                return false;
            }
            if (blocked)
            {
                update(config.ExportScheduleNextAt, "Scheduled Export deferred: another operation is running.");
                return false;
            }
            start();
            return true;
        }

        internal static DateTimeOffset? Next(ImmichConfiguration config, DateTimeOffset now, TimeZoneInfo zone)
        {
            Validate(config);
            if (config.ExportRefreshInterval == "Disabled") return null;
            int hours;
            if (int.TryParse(config.ExportRefreshInterval, out hours)) return now.AddHours(hours);
            var local = TimeZoneInfo.ConvertTime(now, zone).DateTime;
            var time = TimeSpan.ParseExact(config.ExportRefreshTime, @"hh\:mm", CultureInfo.InvariantCulture);
            var date = local.Date;
            if (config.ExportRefreshInterval == "Weekly")
                date = date.AddDays((config.ExportRefreshDay - (int)date.DayOfWeek + 7) % 7);
            else
                date = new DateTime(date.Year, date.Month, Math.Min(config.ExportRefreshDay, DateTime.DaysInMonth(date.Year, date.Month)));
            var candidate = ToUtc(date.Add(time), zone);
            if (candidate <= now)
            {
                date = config.ExportRefreshInterval == "Weekly" ? date.AddDays(7) : new DateTime(date.Year, date.Month, 1).AddMonths(1);
                if (config.ExportRefreshInterval == "Monthly")
                    date = date.AddDays(Math.Min(config.ExportRefreshDay, DateTime.DaysInMonth(date.Year, date.Month)) - 1);
                candidate = ToUtc(date.Add(time), zone);
            }
            return candidate;
        }

        private static DateTimeOffset ToUtc(DateTime local, TimeZoneInfo zone)
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            // A skipped local clock time runs at the first valid minute after the DST gap.
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
            return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone), TimeSpan.Zero);
        }
    }
}
