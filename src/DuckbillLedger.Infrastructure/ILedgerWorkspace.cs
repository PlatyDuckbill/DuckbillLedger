using DuckbillLedger.Core;

namespace DuckbillLedger.Infrastructure;

/// <summary>
/// Lifecycle seam for the database adapter. Implementations must release their owned
/// worker/connection before disposal completes; UI and game callbacks must not synchronously wait on it.
/// Capture admission and queries use immutable Core DTOs; no game object belongs to this layer.
/// </summary>
public interface ILedgerWorkspace : IAsyncDisposable
{
    LedgerSession Session { get; }
    LedgerAvailability Availability { get; }
}
