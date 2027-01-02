namespace InovanceAutoshop.Worker.LadderStructure;

/// <summary>
/// Native ladder element type codes shared by the pure-managed mapping layer. The values must stay
/// in sync with <c>AutoshopEngine.LadderInplace.cs</c> (LadderInplace is unsafe and cannot be linked
/// into the platform-neutral unit test project).
/// </summary>
internal static class LadderNativeConstants
{
    /// <summary>EXECUTE / STB block element type (LadderInplace LadderStbElementType).</summary>
    public const int StbElementType = 17;

    /// <summary>Plain contact / coil / block instance element type (LadderInplace LadderInstElementType).</summary>
    public const int InstanceElementType = 5;

    /// <summary>Comparator contact element type (LadderInplace LadderCompareContactElementType).</summary>
    public const int CompareContactElementType = 10;
}
