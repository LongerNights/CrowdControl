namespace CrowdControl;

/// <summary>Pure decision helpers (no engine types) so they can be unit tested offline (SPEC §15.1).</summary>
public static class CullDecision
{
    /// <summary>
    /// Distance hysteresis: cull when beyond <paramref name="cullDistance"/>, show when closer than
    /// <c>cullDistance - margin</c>, otherwise keep the current state.
    /// </summary>
    public static bool IsFar(bool currentlyFar, float distance, float cullDistance, float margin)
    {
        if (currentlyFar)
            return distance >= cullDistance - margin;
        return distance > cullDistance;
    }

    /// <summary>
    /// Dwell: a desired state must hold for <paramref name="dwell"/> seconds before it becomes effective.
    /// </summary>
    public static bool ShouldTransition(bool desired, bool effectiveCulled, double desiredSince, double now, float dwell)
    {
        if (desired == effectiveCulled) return false;
        return now - desiredSince >= dwell;
    }
}
