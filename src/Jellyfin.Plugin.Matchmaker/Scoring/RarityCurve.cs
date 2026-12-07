namespace Jellyfin.Plugin.Matchmaker.Scoring;

/// <summary>How a shared value loses points as more titles have it.</summary>
public enum RarityCurve
{
    /// <summary>The shared discount: a gentle log curve, down to 1 - strength for a value every title has.</summary>
    Shared,

    /// <summary>Full points for a value two titles have, halving for every half-life more titles.</summary>
    HalfLife,

    /// <summary>No discount: every shared value earns full points.</summary>
    None
}
