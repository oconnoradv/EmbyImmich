using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ExportScheduleTests
    {
        private static ImmichConfiguration Config(string interval = "1") => new ImmichConfiguration
        {
            ServerUrl = "https://immich.example", ApiKey = "private-key", AlbumIds = "a1111111-1111-4111-8111-111111111111",
            OutputRoot = "output", ExportRefreshInterval = interval, ExportRefreshTime = "09:00", ExportScheduleOwner = 12
        };

        [Theory]
        [InlineData("1", 1)]
        [InlineData("2", 2)]
        [InlineData("3", 3)]
        [InlineData("6", 6)]
        [InlineData("12", 12)]
        public void HourlySchedulesUseExactIntervals(string interval, int hours)
        {
            var now = DateTimeOffset.Parse("2026-12-19T01:00:00Z");
            Assert.Equal(now.AddHours(hours), ExportSchedule.Next(Config(interval), now, TimeZoneInfo.Utc));
        }

        [Fact]
        public void CalendarSchedulesUseFutureDatesAndClampWithoutLosingMonthlyDay()
        {
            var config = Config("Monthly");
            config.ExportRefreshDay = 31;
            Assert.Equal(DateTimeOffset.Parse("2027-02-28T09:00:00Z"),
                ExportSchedule.Next(config, DateTimeOffset.Parse("2027-02-01T10:00:00Z"), TimeZoneInfo.Utc));
            Assert.Equal(DateTimeOffset.Parse("2027-03-31T09:00:00Z"),
                ExportSchedule.Next(config, DateTimeOffset.Parse("2027-02-28T09:00:00Z"), TimeZoneInfo.Utc));
            config.ExportRefreshInterval = "Weekly";
            config.ExportRefreshDay = 1;
            Assert.Equal(DateTimeOffset.Parse("2026-12-28T09:00:00Z"),
                ExportSchedule.Next(config, DateTimeOffset.Parse("2026-12-21T09:00:00Z"), TimeZoneInfo.Utc));
        }

        [Fact]
        public void InvalidOrUnconfiguredSchedulesAreRejected()
        {
            Assert.Null(ExportSchedule.Next(Config("Disabled"), DateTimeOffset.UtcNow, TimeZoneInfo.Utc));
            Assert.Throws<ArgumentException>(() => ExportSchedule.Validate(Config("4")));
            var config = Config("Monthly");
            config.ExportRefreshDay = 0;
            Assert.Throws<ArgumentException>(() => ExportSchedule.Validate(config));
            config.ExportRefreshDay = 1;
            config.ExportRefreshTime = "25:00";
            Assert.Throws<ArgumentException>(() => ExportSchedule.Validate(config));
            config = Config();
            config.AlbumIds = null;
            Assert.Throws<ArgumentException>(() => ExportSchedule.Validate(config));
        }
        [Fact]
        public void WeeklyScheduleHonorsServerTimezoneAcrossASkippedDstTime()
        {
            var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new DateTime(2026, 1, 1), new DateTime(2026, 12, 31),
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday));
            var zone = TimeZoneInfo.CreateCustomTimeZone("test-zone", TimeSpan.FromHours(-5), "test-zone", "standard", "daylight", new[] { rule });
            var config = Config("Weekly");
            config.ExportRefreshDay = 0;
            config.ExportRefreshTime = "02:30";
            Assert.Equal(DateTimeOffset.Parse("2026-03-08T07:00:00Z"),
                ExportSchedule.Next(config, DateTimeOffset.Parse("2026-03-08T05:00:00Z"), zone));
        }

        [Fact]
        public void DueScheduleDefersWithoutLosingItsRunAndOnlyStartsOneCatchUp()
        {
            var config = Config();
            config.ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion;
            var now = DateTimeOffset.UtcNow;
            config.ExportScheduleNextAt = now.AddDays(-7);
            var starts = 0;
            string message = null;
            Action<DateTimeOffset?, string> update = (next, text) => { config.ExportScheduleNextAt = next; message = text; };
            Assert.False(ExportSchedule.RunDue(config, now, true, () => starts++, update));
            Assert.Contains("deferred", message);
            Assert.Equal(now.AddDays(-7), config.ExportScheduleNextAt);
            Assert.True(ExportSchedule.RunDue(config, now, false, () =>
            {
                starts++;
                update(ExportSchedule.Next(config, now, TimeZoneInfo.Utc), "accepted");
            }, update));
            Assert.False(ExportSchedule.RunDue(config, now, false, () => starts++, update));
            Assert.Equal(1, starts);
        }

        [Fact]
        public void DueScheduleWaitsForRiskAcknowledgementAndResumesWithoutLosingItsRun()
        {
            var config = Config();
            var now = DateTimeOffset.UtcNow;
            config.ExportScheduleNextAt = now.AddDays(-1);
            var starts = 0;
            var updates = 0;
            Action<DateTimeOffset?, string> update = (next, message) =>
            {
                updates++;
                config.ExportScheduleNextAt = next;
                config.ExportScheduleMessage = message;
            };
            Assert.False(ExportSchedule.RunDue(config, now, false, () => starts++, update));
            Assert.Contains("acknowledge", config.ExportScheduleMessage);
            Assert.False(ExportSchedule.RunDue(config, now, false, () => starts++, update));
            Assert.Equal(1, updates);
            Assert.Equal(now.AddDays(-1), config.ExportScheduleNextAt);
            config.ImageRiskAcknowledgementVersion = ImageRisk.CurrentVersion;
            Assert.True(ExportSchedule.RunDue(config, now, false, () => starts++, update));
            Assert.Equal(1, starts);
        }

        [Fact]
        public void SchedulePersistsAndAStaleUpdateCannotOverwriteNewSettings()
        {
            var directory = Path.Combine(Path.GetTempPath(), "immich-schedule-" + Guid.NewGuid().ToString("N"));
            try
            {
                var path = Path.Combine(directory, "settings.json");
                var store = new SettingsStore(path);
                var config = Config();
                store.Save(config);
                var due = store.Read().ExportScheduleNextAt;
                Assert.NotNull(due);
                config.ShowSetupTools = true;
                store.Save(config);
                Assert.Equal(due, new SettingsStore(path).Read().ExportScheduleNextAt);
                var old = store.Read();
                config.ExportRefreshInterval = "Disabled";
                store.Save(config);
                store.UpdateSchedule(old, DateTimeOffset.UtcNow, "stale");
                Assert.Null(store.Read().ExportScheduleNextAt);
                Assert.Null(store.Read().ExportScheduleMessage);
            }
            finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        }

        [Fact]
        public async Task ScheduledJobsRetainOriginAndCannotOverlapManualWork()
        {
            using (var gate = new SemaphoreSlim(1, 1))
            using (var jobs = new RefreshJobs(gate, _ => Assert.Fail("Unexpected failure")))
            {
                var finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                jobs.Start("Export", () => "", (_, __) => finish.Task, "Scheduled");
                Assert.Equal("Scheduled", jobs.Read().ExportStatus.Origin);
                Assert.Throws<InvalidOperationException>(() => jobs.Start("Direct", () => "", (_, __) => Task.CompletedTask));
                finish.SetResult(true);
                await jobs.Work;
                Assert.Equal("Scheduled", jobs.Read().ExportStatus.Origin);
            }
        }
    }
}
