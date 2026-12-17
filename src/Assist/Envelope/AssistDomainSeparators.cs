namespace Nexus.Service.Assist.Envelope;

/// <summary>
/// Canonical domain separators for Nexus Assist v3 signed envelopes (Spec Section 3.3).
/// </summary>
public static class AssistDomainSeparators
{
    public const string RepCredential = "nexus-assist-rep-cred-v3";
    public const string Lease = "nexus-assist-lease-v3";
    public const string HostTicket = "nexus-assist-host-ticket-v3";
    public const string Revoke = "nexus-assist-revoke-v3";
    public const string SessionExtend = "nexus-assist-extend-v3";
    public const string LocalAudit = "nexus-assist-audit-v3";
    public const string PcAttestation = "nexus-assist-pc-attest-v3";

    // Device signing preimage domains (Spec Sections 2.2, 5.1, 5.3, 6.2, 6.3).
    public const string OfferRegistration = "nexus-assist-offer-v3";
    public const string OfferCancel = "nexus-assist-offer-cancel-v3";
    public const string OfferBurn = "nexus-assist-offer-burn-v3";
    public const string SessionActivate = "nexus-assist-session-activate-v3";
    public const string DeviceEnd = "nexus-assist-device-end-v3";
    public const string RelayHostPop = "nexus-assist-relay-host-v3";
    public const string AuditEntry = "nexus-assist-audit-entry-v3";
}
