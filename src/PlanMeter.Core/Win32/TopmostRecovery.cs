using System;
using System.Collections.Generic;
using static PlanMeter.Core.Win32.FullscreenGeometry;

namespace PlanMeter.Core.Win32;

/// <summary>Snapshot in one coordinate space; safe to test without native windows.</summary>
public readonly record struct TopmostObservation(
    bool WidgetVisible, bool ForegroundVisible, bool SameProcess, bool Fullscreen,
    RECT Widget, RECT Foreground, bool ForegroundAbove);

public sealed class TopmostRecovery
{
    private const long RetryMilliseconds = 5_000;
    private long? _lastAttempt;

    public static bool NeedsRecovery(TopmostObservation o) =>
        o.WidgetVisible && o.ForegroundVisible && !o.SameProcess && !o.Fullscreen &&
        o.ForegroundAbove && o.Widget.Left < o.Widget.Right && o.Widget.Top < o.Widget.Bottom &&
        o.Foreground.Left < o.Foreground.Right && o.Foreground.Top < o.Foreground.Bottom &&
        o.Widget.Left < o.Foreground.Right && o.Widget.Right > o.Foreground.Left &&
        o.Widget.Top < o.Foreground.Bottom && o.Widget.Bottom > o.Foreground.Top;

    // Reserve an attempt even if the native call fails, to prevent an endless raise loop.
    public bool ShouldAttempt(TopmostObservation observation, long nowMilliseconds)
    {
        if (!NeedsRecovery(observation) ||
            (_lastAttempt is long last && nowMilliseconds - last < RetryMilliseconds))
            return false;
        _lastAttempt = nowMilliseconds;
        return true;
    }

    // Walk toward the top of the native z-order. Bound and detect cycles in a changing list.
    public static bool IsAbove(IntPtr candidate, IntPtr widget, Func<IntPtr, IntPtr> previous)
    {
        if (candidate == IntPtr.Zero || widget == IntPtr.Zero || candidate == widget)
            return false;
        var seen = new HashSet<IntPtr> { widget };
        var current = widget;
        for (int i = 0; i < 1024; i++)
        {
            current = previous(current);
            if (current == IntPtr.Zero || !seen.Add(current)) return false;
            if (current == candidate) return true;
        }
        return false;
    }
}
