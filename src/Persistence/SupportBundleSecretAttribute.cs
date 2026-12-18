using System;

namespace Nexus.Service.Persistence;

/// <summary>
/// Marks a persisted setting property as a secret or PII that
/// <see cref="Nexus.Service.Diagnostics.SupportBundleBuilder.Redact(NexusSettings)"/>
/// must blank, zero, null, or alias before writing <c>settings.json</c> into a
/// support bundle. Verified by <c>SupportBundleRedactionTests</c>, which also
/// fails if a new secret-named property is added to the <see cref="NexusSettings"/>
/// graph without this attribute (or an explicit non-secret allowlist entry).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class SupportBundleSecretAttribute : Attribute
{
    /// <summary>
    /// True when the field is redacted only under a condition (for example,
    /// <see cref="WeatherSavedLocation.Label"/> is blanked when it contains digits
    /// such as a street address or postal code, while a plain city name is kept).
    /// </summary>
    public bool Conditional { get; init; }
}
