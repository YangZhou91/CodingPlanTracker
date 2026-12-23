using System;
using PlanMeter.Core.Win32;
using Xunit;
using static PlanMeter.Core.Win32.FullscreenGeometry;

namespace PlanMeter.Core.Tests;

public sealed class TopmostRecoveryTests
{
    private static TopmostObservation Occluded => new(
        true, true, false, false,
        new RECT(1000, 100, 1250, 500), new RECT(0, 0, 1100, 900), true);

    [Fact] public void PartialForegroundOverlapRecovers() => Assert.True(TopmostRecovery.NeedsRecovery(Occluded));
    [Fact] public void HiddenWidgetDoesNotRecover() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { WidgetVisible = false }));
    [Fact] public void HiddenForegroundDoesNotRecover() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { ForegroundVisible = false }));
    [Fact] public void OwnSettingsWindowIsNotRaisedOver() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { SameProcess = true }));
    [Fact] public void FullscreenRemainsHidden() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { Fullscreen = true }));
    [Fact] public void AlreadyAboveDoesNotRaise() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { ForegroundAbove = false }));
    [Fact] public void NonOverlappingWindowDoesNotRaise() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { Foreground = new RECT(0,0,999,900) }));
    [Fact] public void EdgeTouchDoesNotRaise() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { Foreground = new RECT(0,0,1000,900) }));
    [Fact] public void EmptyRectDoesNotRaise() => Assert.False(TopmostRecovery.NeedsRecovery(Occluded with { Foreground = new RECT(1050,0,1050,900) }));
    [Fact] public void NegativeMonitorCoordinatesWork() => Assert.True(TopmostRecovery.NeedsRecovery(Occluded with {
        Widget = new RECT(-500,100,-250,500), Foreground = new RECT(-1000,0,-400,900) }));
    [Fact] public void FailedAttemptsAlsoThrottle()
    {
        var recovery = new TopmostRecovery();
        Assert.True(recovery.ShouldAttempt(Occluded, 100));
        Assert.False(recovery.ShouldAttempt(Occluded, 5099));
        Assert.True(recovery.ShouldAttempt(Occluded, 5100));
    }
    [Fact] public void UnoccludedChecksDoNotConsumeRetry()
    {
        var recovery = new TopmostRecovery();
        Assert.False(recovery.ShouldAttempt(Occluded with { ForegroundAbove = false }, 0));
        Assert.True(recovery.ShouldAttempt(Occluded, 1));
    }
    [Fact] public void TraversalFindsForegroundAboveWidget() =>
        Assert.True(TopmostRecovery.IsAbove((IntPtr)3, (IntPtr)1, h => (IntPtr)(h.ToInt64() + 1)));
    [Fact] public void TraversalCycleCannotLoop() =>
        Assert.False(TopmostRecovery.IsAbove((IntPtr)3, (IntPtr)1, h => h == (IntPtr)1 ? (IntPtr)2 : (IntPtr)1));
}
