using System;
using Nexus.Service.Assist.Session;
using Nexus.Service.Sensors;

namespace Nexus.Service.Assist.Enrollment;

public readonly record struct PcProofCheckResult(
    bool IsMatched,
    int ProofLevel,
    bool IsSelfReported,
    string DisclosureLabel,
    string? ReportedManufacturer,
    string? ReportedModel,
    string? FailureReason);

public interface ISmbiosProofChecker
{
    PcProofCheckResult Check(AssistBrand brand);
}

/// <summary>
/// Launch PC proof Method 1 (SMBIOS manufacturer string check, Spec Section 6.3).
/// Reuses <see cref="OemInfo"/> and always reports the match as self-reported.
/// </summary>
public sealed class SmbiosProofChecker : ISmbiosProofChecker
{
    public const int Method1ProofLevel = 1;
    public const string SelfReportedDisclosure = "PC proof: manufacturer string (self-reported)";

    private readonly Func<(string? Manufacturer, string? Model)> _readSmbios;

    public SmbiosProofChecker(OemInfo oemInfo)
    {
        ArgumentNullException.ThrowIfNull(oemInfo);
        _readSmbios = () => (oemInfo.Manufacturer, oemInfo.Model);
    }

    internal SmbiosProofChecker(Func<(string? Manufacturer, string? Model)> readSmbios)
    {
        ArgumentNullException.ThrowIfNull(readSmbios);
        _readSmbios = readSmbios;
    }

    public PcProofCheckResult Check(AssistBrand brand)
    {
        ArgumentNullException.ThrowIfNull(brand);

        var (manufacturer, model) = _readSmbios();
        var trimmedMfg = string.IsNullOrWhiteSpace(manufacturer) ? null : manufacturer.Trim();
        var trimmedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();

        if (!OemInfo.Matches(trimmedMfg, brand.SmbiosManufacturers))
        {
            return new PcProofCheckResult(
                IsMatched: false,
                ProofLevel: 0,
                IsSelfReported: true,
                DisclosureLabel: SelfReportedDisclosure,
                ReportedManufacturer: trimmedMfg,
                ReportedModel: trimmedModel,
                FailureReason: $"SMBIOS manufacturer '{trimmedMfg ?? "<none>"}' does not match brand '{brand.BrandId}'.");
        }

        return new PcProofCheckResult(
            IsMatched: true,
            ProofLevel: Method1ProofLevel,
            IsSelfReported: true,
            DisclosureLabel: SelfReportedDisclosure,
            ReportedManufacturer: trimmedMfg,
            ReportedModel: trimmedModel,
            FailureReason: null);
    }
}
