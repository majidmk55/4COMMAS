namespace FourCommas.Domain.Trading;

public enum CapabilityStatus
{
    Verified,
    Unknown,
    Disabled
}

public sealed record VenueCapability(string Name, CapabilityStatus Status, string EvidenceReference, string? Reason)
{
    public bool CanUse => Status == CapabilityStatus.Verified;
}
