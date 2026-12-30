namespace DuckbillLedger.Core;

public enum AssetNamespace
{
    Item,
    EventItem,
    ContentResource,
}

/// <summary>A quantity grouping key, not a globally unique physical item identity.</summary>
public readonly record struct AssetKey
{
    public AssetNamespace Namespace { get; }
    public uint Id { get; }
    public bool IsHq { get; }
    public bool IsCollectable { get; }
    public uint? Collectability { get; }
    public uint ResourceScope { get; }
    public bool IsValid => Enum.IsDefined(Namespace) && Id != 0 &&
        (Namespace == AssetNamespace.ContentResource ? ResourceScope != 0 : ResourceScope == 0);

    [System.Text.Json.Serialization.JsonConstructor]
    public AssetKey(AssetNamespace @namespace, uint id, bool isHq = false,
        bool isCollectable = false, uint? collectability = null, uint resourceScope = 0)
    {
        if (!Enum.IsDefined(@namespace)) throw new ArgumentOutOfRangeException(nameof(@namespace));
        if (id == 0) throw new ArgumentOutOfRangeException(nameof(id));
        if (!isCollectable && collectability is not null)
            throw new ArgumentException("Collectability requires a collectable item.", nameof(collectability));
        if (@namespace == AssetNamespace.ContentResource ? resourceScope == 0 : resourceScope != 0)
            throw new ArgumentException("Content resources require their own nonzero ID scope; other namespaces use zero.", nameof(resourceScope));
        Namespace = @namespace;
        Id = id;
        IsHq = isHq;
        IsCollectable = isCollectable;
        Collectability = collectability;
        ResourceScope = resourceScope;
    }
}
