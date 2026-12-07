namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>How a shared value loses points as more titles have it.</summary>
public enum RarityCurve
{
    /// <summary>
    /// Log (inverse document frequency): full points for a value two titles have, sloping gently
    /// down to 1 - strength for a value every title has.
    /// </summary>
    Log,

    /// <summary>Exponential decay: full points for a value two titles have, halving for every half-life more titles.</summary>
    Exponential,

    /// <summary>Power law: full points for a value two titles have, then (2 / titles) to the power of the exponent.</summary>
    PowerLaw,

    /// <summary>No discount: every shared value earns full points.</summary>
    None
}
