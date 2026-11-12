namespace CrowdControl.Gates;

/// <summary>
/// Skip counters per gate, for live verification (SPEC §15.2). Read with McpLink:
/// <c>reflect_get type:"CrowdControl.Gates.GateStats, CrowdControl" path:"IK"</c>. Main thread only.
/// </summary>
public static class GateStats
{
    public static long Cameras;
    public static long ReflectionProbes;
    public static long IK;
    public static long DynamicBones;
    public static long FluxDrives;
    public static long AvatarDrivers;
    public static long AvatarSfx;
    public static long FluxUpdates;
    public static long FluxEvents;
    public static long PhotoPeeks;
}
