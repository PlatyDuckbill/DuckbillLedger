namespace DuckbillLedger.Infrastructure.Storage;

internal sealed class LedgerLeaseUnavailableException(IOException inner)
    : IOException("Another writer still owns this ledger. Wait for it to close before starting recording.", inner);
