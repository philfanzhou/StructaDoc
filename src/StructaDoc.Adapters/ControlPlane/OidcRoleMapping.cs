using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ServiceMantle.Audit;
using StructaDoc.Adapters.ControlPlane.Entities;
using StructaDoc.Application.Settings;

namespace StructaDoc.Adapters.ControlPlane;

/// <summary>Adopt the previously effective pair once, before accepting requests.</summary>
public static class OidcRoleMapping
{
    // A pre-upgrade administrator may already have saved a value hidden by an environment
    // override. A marker distinguishes that case from a newer edit made after adoption.
    internal const string Marker = "Internal:OidcRoleMappingAdopted";
    internal static readonly string[] Keys = [SettingCatalog.OidcRoleClaim, SettingCatalog.OidcAdministratorRole];

    internal static bool Includes(string key) => key is SettingCatalog.OidcRoleClaim or SettingCatalog.OidcAdministratorRole;

    public static async Task AdoptAsync(IServiceProvider services, SettingsConfiguration configuration,
        CancellationToken cancellationToken = default)
    {
        if (!configuration.NeedsRoleImport)
        {
            return;
        }

        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var rows = await db.Settings.Where(s => Keys.Contains(s.Key) || s.Key == Marker)
            .ToDictionaryAsync(s => s.Key, cancellationToken);
        if (rows.ContainsKey(Marker))
        {
            // A competing startup committed between loading configuration and opening this scope.
            foreach (var key in Keys)
            {
                if (rows.GetValueOrDefault(key)?.Value != Value(key))
                {
                    throw new InvalidOperationException("OIDC role mapping changed during startup. Restart to reload it.");
                }
            }

            return;
        }

        var now = DateTime.UtcNow;
        foreach (var key in Keys)
        {
            var value = Value(key);
            if (!rows.TryGetValue(key, out var row))
            {
                db.Settings.Add(NewRow(key, value));
            }
            else if (row.Value != value)
            {
                row.Value = value;
                row.UpdatedAtUtc = now;
                row.UpdatedBy = "oidc-role-import";
            }
        }

        db.Settings.Add(NewRow(Marker, "1"));
        await scope.ServiceProvider.GetRequiredService<ManagementAuditRecorder>().StageAsync(
            ManagementAuditEvent.Create(
                ManagementAuditOperator.Create(WellKnownManagementAuditOperatorSources.System, "oidc-role-import"),
                WellKnownManagementAuditActions.ConfigurationChanged,
                ManagementAuditTarget.Create(WellKnownManagementAuditTargetTypes.Configuration, SettingCatalog.OidcSection),
                ManagementAuditOutcome.Success,
                occurredAtUtc: new DateTimeOffset(now),
                securityDescription: "Adopted the existing OIDC role mapping into control-plane settings."),
            cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        SettingEntity NewRow(string key, string value) => new()
        {
            Key = key,
            Value = value,
            UpdatedAtUtc = now,
            UpdatedBy = "oidc-role-import",
        };

        string Value(string key)
        {
            var definition = SettingCatalog.Find(key)!;
            var value = configuration.Effective[key] ?? definition.Default;
            if (SettingCatalog.Normalize(definition, value) != value)
            {
                throw new InvalidOperationException($"Invalid OIDC role mapping for {key}.");
            }

            return value;
        }
    }
}
