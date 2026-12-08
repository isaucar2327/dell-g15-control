namespace G15Control.Core.Constants;

public static class PowerPlanGuids
{
    public static readonly Guid SchemeBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    public static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");

    // Processor performance boost mode (0=Disabled, 1=Enabled, 2=Aggressive, 3=Eff.Enabled, 4=Eff.Aggressive, 5..6)
    public static readonly Guid PerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

    // Intel Speed Shift EPP - Class 0 (P-Cores) & Class 1 (E-Cores)
    public static readonly Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
    public static readonly Guid PerfEpp1 = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6864");

    // Maximum processor frequency (MHz; 0 = unlimited)
    public static readonly Guid ProcFreqMax = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    public static readonly Guid ProcFreqMax1 = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
}
