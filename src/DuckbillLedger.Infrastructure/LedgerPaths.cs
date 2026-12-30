using System.Globalization;
using DuckbillLedger.Core;

namespace DuckbillLedger.Infrastructure;

/// <summary>Path construction only. Does not create directories, open databases or perform I/O.</summary>
public sealed class LedgerPaths
{
    public string RootDirectory { get; }

    public LedgerPaths(string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        if (!Path.IsPathFullyQualified(configDirectory))
            throw new ArgumentException("An absolute configuration directory is required.", nameof(configDirectory));
        RootDirectory = Path.Combine(Path.GetFullPath(configDirectory), "ledger");
    }

    public string DatabaseFor(CharacterKey character)
    {
        if (!character.IsValid) throw new ArgumentException("A valid character is required.", nameof(character));
        // A fixed hex representation preserves all 64 unsigned bits and contains no player-supplied path text.
        var identity = character.ContentId.ToString("x16", CultureInfo.InvariantCulture);
        return Path.Combine(RootDirectory, "kr", identity, "ledger.db");
    }
}
