using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nexus.Service.Lighting.Scene;
using Nexus.Service.Models.Cloud;
using Nexus.Service.Models.Profiles;
using Nexus.Service.Persistence;
using Nexus.Service.Profiles;
using Nexus.Service.Widgets;
using Nexus.Service.Serialization;

namespace Nexus.Service.Cloud;

/// <summary>
/// The cross-machine side of cloud profiles. Sync itself is a per-machine
/// backup (see <see cref="CloudProfileSyncService"/>): a machine never pulls
/// another machine's profile on its own. This service is the explicit,
/// user-driven path instead - list what every machine on the account has,
/// show what one of those profiles holds, and overwrite chosen categories of
/// a local profile from it.
///
/// Machines are named by the hostname they report to /account/devices, not by
/// their installId, which is an opaque GUID.
/// </summary>
public sealed class CloudProfileLibraryService
{
    private readonly ICloudApiClient _api;
    private readonly CloudAccountService _accounts;
    private readonly ProfileManager _profiles;
    private readonly IConfigStore _store;
    private readonly AppDataStore _appData;
    private readonly PcSetupStore? _pcSetup;
    private readonly Nexus.Service.Cooling.CoolingLayoutStore? _cooling;
    private readonly Nexus.Service.Cooling.IFanControlProvider? _fans;

    public CloudProfileLibraryService(ICloudApiClient api, CloudAccountService accounts, ProfileManager profiles, IConfigStore store, AppDataStore appData, PcSetupStore? pcSetup = null, Nexus.Service.Cooling.CoolingLayoutStore? cooling = null, Nexus.Service.Cooling.IFanControlProvider? fans = null)
    {
        _pcSetup = pcSetup;
        _cooling = cooling;
        _fans = fans;
        _api = api;
        _accounts = accounts;
        _profiles = profiles;
        _store = store;
        _appData = appData;
    }

    /// <summary>Every machine on the account with the profiles it has backed up. A machine with no profiles is still listed, so a user can see it was seen.</summary>
    public async Task<CloudActionResult<CloudLibraryResponse>> GetLibraryAsync(CancellationToken ct)
    {
        if (_accounts.ActiveAccountId is not { } accountId)
        {
            return CloudActionResult<CloudLibraryResponse>.Fail("not_signed_in", "Sign in to use cloud profiles.", 401);
        }

        var devicesResult = await _accounts.WithAuthAsync(accountId, token => _api.ListDevicesAsync(token, ct), ct).ConfigureAwait(false);
        if (!devicesResult.Success)
        {
            return CloudActionResult<CloudLibraryResponse>.FromError(devicesResult);
        }
        var profilesResult = await _accounts.WithAuthAsync(accountId, token => _api.ListProfilesAsync(token, ct), ct).ConfigureAwait(false);
        if (!profilesResult.Success)
        {
            return CloudActionResult<CloudLibraryResponse>.FromError(profilesResult);
        }

        var own = _accounts.ResolveStableInstallId();
        var devices = devicesResult.Value ?? new List<CloudDeviceDto>();
        var rows = profilesResult.Value ?? new List<CloudProfileSummaryDto>();

        var machines = new List<CloudLibraryMachineDto>();
        foreach (var device in devices)
        {
            machines.Add(new CloudLibraryMachineDto
            {
                InstallId = device.InstallId,
                Hostname = string.IsNullOrWhiteSpace(device.Hostname) ? device.InstallId : device.Hostname,
                IsThisMachine = string.Equals(device.InstallId, own, StringComparison.Ordinal),
                LastSeenAt = device.LastSeenAt,
                Profiles = ProfilesFor(rows, device.InstallId),
            });
        }

        // A profile row whose machine never registered a device (or whose row
        // predates per-machine keys and carries the 'legacy' sentinel) would
        // otherwise be invisible and unimportable.
        foreach (var orphan in rows.Select(r => r.InstallId).Distinct(StringComparer.Ordinal))
        {
            if (machines.Any(m => string.Equals(m.InstallId, orphan, StringComparison.Ordinal)))
            {
                continue;
            }
            machines.Add(new CloudLibraryMachineDto
            {
                InstallId = orphan,
                Hostname = "",
                IsThisMachine = string.Equals(orphan, own, StringComparison.Ordinal),
                LastSeenAt = "",
                Profiles = ProfilesFor(rows, orphan),
            });
        }

        return CloudActionResult<CloudLibraryResponse>.Ok(new CloudLibraryResponse { Machines = machines });
    }

    private static List<CloudLibraryProfileDto> ProfilesFor(List<CloudProfileSummaryDto> rows, string installId) =>
        rows.Where(r => string.Equals(r.InstallId, installId, StringComparison.Ordinal))
            .Select(r => new CloudLibraryProfileDto
            {
                ProfileId = r.ProfileId,
                Name = r.Name,
                Revision = r.Revision,
                SizeBytes = r.SizeBytes,
                UpdatedAt = r.UpdatedAt,
                AppIds = (r.AppIds ?? new List<string>()).Where(id => id != PcSetupBackup.AppId && id != CoolingLayoutBackup.AppId).ToList(),
            })
            .ToList();

    /// <summary>
    /// Copies another computer's profile into a NEW local profile. Nothing
    /// existing is overwritten, so there is nothing for the user to choose and
    /// nothing to confirm; the copy is named after the profile and the machine
    /// it came from. Only the shareable categories are in the payload to begin
    /// with, so that is all the new profile carries.
    /// </summary>
    /// <summary>True when the last import overwrote the profile that is currently active, so the caller must rebroadcast for connected UIs.</summary>
    public bool LastImportReplacedActive { get; private set; }

    /// <summary>The LOCAL profile name the last import clashed with. Not the source row's name: an import from another machine is renamed "&lt;name&gt; (&lt;hostname&gt;)", and that derived name is what the user has to be asked about.</summary>
    public string LastConflictName { get; private set; } = "";

    public async Task<CloudActionResult> ImportAsync(CloudImportRequest request, CancellationToken ct)
    {
        if (_accounts.ActiveAccountId is { } active && CloudLibraryOwnership.IsForeign(_store, active))
        {
            return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
        }
        var fetched = await FetchAsync(request.InstallId, request.ProfileId, ct).ConfigureAwait(false);
        if (!fetched.Success)
        {
            return CloudActionResult.FromError(fetched);
        }
        if (fetched.Value?.Payload?.Settings is not { } settings)
        {
            return CloudActionResult.Fail("not_found", "That profile has no payload.", 404);
        }
        // The fetch awaited the network; an account switch can have landed meanwhile.
        if (_accounts.ActiveAccountId is { } now && CloudLibraryOwnership.IsForeign(_store, now))
        {
            return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
        }

        var sourceName = string.IsNullOrWhiteSpace(fetched.Value.Name) ? "Imported" : fetched.Value.Name;
        var appData = request.IncludeAppData ? ProfileBundle.Sanitize(fetched.Value.AppData) : null;
        // The PC setup rides in the app-data bundle, under the same toggle; it is machine scope, so it is applied once the profile has landed.
        appData = PcSetupBackup.Detach(appData, out var restoredSetup);
        appData = CoolingLayoutBackup.Detach(appData, out var restoredCooling);
        LastImportReplacedActive = false;
        var sources = Nexus.Service.Cooling.ImportedCurveInputs.ReadSources(_fans);
        Action<NexusSettings> rebind = data => Nexus.Service.Cooling.ImportedCurveInputs.RebindProfile(data, sources);

        // Restoring this machine's own backup keeps the original profileId and
        // name, so the row re-links to its local profile instead of orphaning
        // the backup and starting a second one beside it.
        if (string.Equals(request.InstallId, _accounts.ResolveStableInstallId(), StringComparison.Ordinal))
        {
            try
            {
                var restored = _profiles.ImportProfileWithId(request.ProfileId, sourceName, settings, absorbPanelLooks: true, beforeWrite: rebind);
                _appData.ReplaceApps(restored.Id, appData);
                var setupOutcome = RestoreSetup(restoredSetup, ownMachine: true);
                if (restoredCooling is not null)
                {
                    _cooling?.Replace(restoredCooling);
                }
                LastImportReplacedActive = restored.Id == _profiles.ActiveProfileId;
                return CloudActionResult.Ok(setupOutcome);
            }
            catch (LibraryDecisionPendingException)
            {
                return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
            }
            catch (AppDataUnreadableException)
            {
                return CloudActionResult.Fail("app_data_unreadable", "Some app data could not be read. Try again.", 503);
            }
            catch (InvalidOperationException)
            {
                return CloudActionResult.Fail("profile_limit_reached", "This computer already has the maximum number of profiles.", 400);
            }
        }

        var hostname = await HostnameForAsync(request.InstallId, ct).ConfigureAwait(false);
        var name = string.IsNullOrWhiteSpace(hostname) ? sourceName : $"{sourceName} ({hostname})";

        try
        {
            var entry = _profiles.ImportProfile(name, settings, request.ReplaceExisting, rebind);
            _appData.ReplaceApps(entry.Id, appData);
            var setupOutcome = RestoreSetup(restoredSetup, ownMachine: false);
            LastImportReplacedActive = entry.Id == _profiles.ActiveProfileId;
            return CloudActionResult.Ok(setupOutcome);
        }
        catch (ProfileNameConflictException)
        {
            LastConflictName = name;
            // The caller asks the user whether to replace, then retries with
            // ReplaceExisting. Importing the same profile twice lands here.
            return CloudActionResult.Fail("profile_name_taken", name, 409);
        }
        catch (LibraryDecisionPendingException)
        {
            return CloudActionResult.Fail("library_decision_pending", "Decide what to do with the profiles on this PC first.", 409);
        }
        catch (AppDataUnreadableException)
        {
            return CloudActionResult.Fail("app_data_unreadable", "Some app data could not be read. Try again.", 503);
        }
        catch (InvalidOperationException)
        {
            return CloudActionResult.Fail("profile_limit_reached", "This computer already has the maximum number of profiles.", 400);
        }
    }

    /// <summary>What the import did with a PC setup in the backup: "applied", "skipped_other_machine", or null when it carried none.</summary>
    private string? RestoreSetup(PcSetup? setup, bool ownMachine)
    {
        if (setup is null)
        {
            return null;
        }
        // Machine scope: only a backup this machine made may replace this machine's setup.
        if (!ownMachine)
        {
            return "skipped_other_machine";
        }
        _pcSetup?.Replace(setup);
        return "applied";
    }

    /// <summary>Removes a profile from the account's backup. The local profile, if any, is untouched.</summary>
    public async Task<CloudActionResult> DeleteAsync(string installId, string profileId, CancellationToken ct)
    {
        if (_accounts.ActiveAccountId is not { } accountId)
        {
            return CloudActionResult.Fail("not_signed_in", "Sign in to use cloud profiles.", 401);
        }
        var result = await _accounts.WithAuthAsync(accountId, token => _api.DeleteProfileAsync(token, installId, profileId, ct), ct).ConfigureAwait(false);
        if (!result.Success)
        {
            return CloudActionResult.FromError(result);
        }
        // Drop the sync record too, or a later backup of a still-present local
        // profile would look like an update to a row that no longer exists.
        _store.Update(s =>
        {
            var rec = s.Auth?.CloudAccounts.FirstOrDefault(a => a.AccountId == accountId);
            rec?.ProfileSync.Remove(profileId);
        });
        return CloudActionResult.Ok();
    }

    private async Task<CloudApiResult<CloudProfileDto>> FetchAsync(string installId, string profileId, CancellationToken ct)
    {
        if (_accounts.ActiveAccountId is not { } accountId)
        {
            return CloudApiResult<CloudProfileDto>.Fail(401, "not_signed_in", "Sign in to use cloud profiles.");
        }
        return await _accounts.WithAuthAsync(accountId, token => _api.GetProfileAsync(token, installId, profileId, ct), ct).ConfigureAwait(false);
    }

    private async Task<string> HostnameForAsync(string installId, CancellationToken ct)
    {
        if (_accounts.ActiveAccountId is not { } accountId)
        {
            return "";
        }
        var result = await _accounts.WithAuthAsync(accountId, token => _api.ListDevicesAsync(token, ct), ct).ConfigureAwait(false);
        if (!result.Success || result.Value is null)
        {
            return "";
        }
        return result.Value.FirstOrDefault(d => string.Equals(d.InstallId, installId, StringComparison.Ordinal))?.Hostname ?? "";
    }
}
