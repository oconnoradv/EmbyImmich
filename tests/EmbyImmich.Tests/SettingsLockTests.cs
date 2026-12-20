using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class SettingsLockTests
    {
        [Fact]
        public void LockPersistsAcrossInstancesAndProtectsMutations()
        {
            var directory = Path.Combine(Directory.GetCurrentDirectory(), ".settings-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "lock.json");
                using (var gate = new SemaphoreSlim(1, 1))
                {
                    var state = new SettingsLockStore(path, gate);
                    Assert.False(state.Read());
                    Assert.True(gate.Wait(0));
                    try { state.BeginOperation(true); }
                    finally { gate.Release(); }
                    var reopened = new SettingsLockStore(path, gate);
                    Assert.True(reopened.Read());
                    Assert.True(gate.Wait(0));
                    try
                    {
                        Assert.Throws<InvalidOperationException>(() => reopened.BeginOperation(true));
                        reopened.BeginOperation(false);
                    }
                    finally { gate.Release(); }
                    Assert.False(reopened.Set(false));
                    Assert.False(new SettingsLockStore(path, gate).Read());
                    Assert.True(reopened.Set(true));
                    Assert.True(new SettingsLockStore(path, gate).Read());
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void InvalidLockFileFailsClosed()
        {
            var directory = Path.Combine(Directory.GetCurrentDirectory(), ".settings-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var path = Path.Combine(directory, "lock.json");
                File.WriteAllText(path, "{}");
                using (var gate = new SemaphoreSlim(1, 1))
                {
                    var state = new SettingsLockStore(path, gate);
                    Assert.Throws<InvalidDataException>(() => state.Read());
                    Assert.Throws<InvalidDataException>(() => state.Set(false));
                    Assert.Equal(1, gate.CurrentCount);
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public async Task RefreshLocksBeforeWorkAndAllowsStatusAndCancellationWithoutUnlocking()
        {
            var directory = Path.Combine(Directory.GetCurrentDirectory(), ".settings-lock-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                using (var gate = new SemaphoreSlim(1, 1))
                using (var jobs = new RefreshJobs(gate, _ => { }))
                {
                    var state = new SettingsLockStore(Path.Combine(directory, "lock.json"), gate);
                    var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var status = jobs.Start("Export", () => { state.BeginOperation(false); return ""; }, async (_, token) =>
                    {
                        entered.SetResult(true);
                        await Task.Delay(Timeout.Infinite, token);
                    });
                    await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(state.Read());
                    Assert.Throws<InvalidOperationException>(() => state.Set(false));
                    Assert.Equal("Running", jobs.Read().State);
                    Assert.Equal("Cancelling", jobs.Cancel(status.Id).State);
                    await jobs.Work.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Equal("Cancelled", jobs.Read().State);
                    Assert.True(state.Read());
                    Assert.False(state.Set(false));
                }
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void LockEndpointsRequireAdministratorAndReturnOnlyLockState()
        {
            foreach (var type in new[] { typeof(GetImmichSettingsLock), typeof(SetImmichSettingsLock) })
            {
                Assert.Equal("Admin", type.GetCustomAttribute<AuthenticatedAttribute>().Roles);
                Assert.NotNull(type.GetCustomAttribute<RouteAttribute>());
            }
            Assert.Equal("GET", typeof(GetImmichSettingsLock).GetCustomAttribute<RouteAttribute>().Verbs);
            Assert.Equal("POST", typeof(SetImmichSettingsLock).GetCustomAttribute<RouteAttribute>().Verbs);
            Assert.Single(typeof(SettingsLockResponse).GetProperties());
            var service = new SettingsLockService();
            Assert.Throws<UnauthorizedAccessException>(() => service.Get(new GetImmichSettingsLock()));
            Assert.Throws<UnauthorizedAccessException>(() => service.Post(new SetImmichSettingsLock { Locked = false }));
        }
    }
}
