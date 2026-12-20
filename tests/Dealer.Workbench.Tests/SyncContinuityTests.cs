using Dealer;
using Xunit;

namespace Dealer.Workbench.Tests;

public sealed class SyncContinuityTests
{
    [Fact]
    public void Completed_sync_can_be_reused_only_for_same_route_within_two_minutes()
    {
        SyncContinuity.ResetForTests();
        try
        {
            var completed = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            Assert.False(SyncContinuity.TryReuse("吉他", "艾玛", completed, out _));
            SyncContinuity.Record("吉他", "艾玛", completed);

            Assert.True(SyncContinuity.TryReuse("吉他", "艾玛", completed, out var reused));
            Assert.Equal(completed, reused);
            Assert.True(SyncContinuity.TryReuse("吉他", "艾玛", completed.AddSeconds(119.9), out _));
            Assert.False(SyncContinuity.TryReuse("吉他", "艾玛", completed.AddMinutes(2), out _));
            Assert.False(SyncContinuity.TryReuse("吉他", "艾玛", completed.AddSeconds(-1), out _));
            Assert.False(SyncContinuity.TryReuse("艾玛", "吉他", completed.AddSeconds(10), out _));
            Assert.False(SyncContinuity.TryReuse("吉他", "多迪谢", completed.AddSeconds(10), out _));
        }
        finally { SyncContinuity.ResetForTests(); }
    }

    [Fact]
    public void Newer_completion_replaces_route_and_reset_clears_handoff()
    {
        SyncContinuity.ResetForTests();
        try
        {
            var first = new DateTimeOffset(2026, 12, 21, 4, 0, 0, TimeSpan.Zero);
            SyncContinuity.Record("吉他", "艾玛", first);
            SyncContinuity.Record("多迪谢", "伦斯", first.AddSeconds(20));
            Assert.False(SyncContinuity.TryReuse("吉他", "艾玛", first.AddSeconds(21), out _));
            Assert.True(SyncContinuity.TryReuse("多迪谢", "伦斯", first.AddSeconds(21), out var reused));
            Assert.Equal(first.AddSeconds(20), reused);

            SyncContinuity.ResetForTests();
            Assert.False(SyncContinuity.TryReuse("多迪谢", "伦斯", first.AddSeconds(21), out _));
        }
        finally { SyncContinuity.ResetForTests(); }
    }
}
