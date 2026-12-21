using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace EmbyImmich.Tests
{
    public sealed class ConversionApprovalTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ManualChoiceAppliesToAllAffectedVideos(bool approve)
        {
            var expected = approve ? ManagedExport.VideoImportDecision.QueueConversion : ManagedExport.VideoImportDecision.Skip;
            var prompts = 0;
            var policy = new ConversionApproval(false, _ =>
            {
                prompts++;
                return Task.FromResult(approve);
            });
            Assert.Equal(ManagedExport.VideoImportDecision.ImportOriginal, await policy.DecideAsync(false, CancellationToken.None));
            Assert.Equal(expected, await policy.DecideAsync(true, CancellationToken.None));
            Assert.Equal(expected, await policy.DecideAsync(true, CancellationToken.None));
            Assert.Equal(1, prompts);
            Assert.Equal(approve ? 0 : 2, policy.Skipped);
            Assert.Equal(!approve, policy.SkippedByAdministrator);
            Assert.True(policy.CanVerifyCatalog(0));
            Assert.False(policy.CanVerifyCatalog(1));
        }

        [Fact]
        public async Task ScheduledImportSkipsAllAffectedVideosWithoutPrompting()
        {
            var policy = new ConversionApproval(true, _ => throw new System.InvalidOperationException("No prompt is available."));
            Assert.Equal(ManagedExport.VideoImportDecision.ImportOriginal, await policy.DecideAsync(false, CancellationToken.None));
            Assert.Equal(ManagedExport.VideoImportDecision.Skip, await policy.DecideAsync(true, CancellationToken.None));
            Assert.Equal(ManagedExport.VideoImportDecision.Skip, await policy.DecideAsync(true, CancellationToken.None));
            Assert.Equal(2, policy.Skipped);
            Assert.False(policy.SkippedByAdministrator);
            Assert.False(policy.CanVerifyCatalog(0));
        }

        [Fact]
        public async Task CancellationDoesNotCountASkippedVideo()
        {
            var policy = new ConversionApproval(true, _ => Task.FromResult(true));
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<System.OperationCanceledException>(() =>
                    policy.DecideAsync(true, cancellation.Token));
                Assert.Equal(0, policy.Skipped);
            }
        }
    }
}
