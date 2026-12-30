namespace DuckbillLedger.Core;

/// <summary>Unavailable and not connected must never be represented as a zero balance.</summary>
public enum LedgerAvailability
{
    NotConnected,
    Loading,
    Ready,
    Gap,
    Unavailable,
}

/// <summary>Only independently copied managed values may cross this future storage boundary.</summary>
public readonly record struct LedgerSession(Guid Id, CharacterKey Character)
{
    public bool IsValid => Id != Guid.Empty && Character.IsValid;
}
