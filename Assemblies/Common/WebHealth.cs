using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Common;

public static class WebHealth
{
    public const string HealthyBody = "Healthy";
    public const string UnhealthyBody = "Unhealthy";
    public const string MachineIdHeader = "Roblox-Machine-Id";

    public static string GetMachineId(IConfiguration configuration)
    {
        var configured = configuration["Roblox:MachineId"];
        if (!string.IsNullOrWhiteSpace(configured))
            return configured.Trim();

        if (!_machineIdCache.TryGetValue(Environment.MachineName, out var machineId))
        {
            var hash = MD5.Create().ComputeHash(Encoding.UTF8.GetBytes(Environment.MachineName));
            int slot = (int)(BitConverter.ToUInt32(hash, 0) % 9000u) + 100;
            machineId = "WEB" + slot;
            _machineIdCache[Environment.MachineName] = machineId;
        }

        return machineId;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _machineIdCache =
        new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

    public static async Task<(bool DatabaseHealthy, string? Error, DateTime? DatabaseTime)> CheckDatabaseAsync(
        string? connectionString,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (true, null, null);

        try
        {
            var conn = new NpgsqlConnection(connectionString);
            try
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var cmd = new NpgsqlCommand("SELECT now()", conn);
                using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                DateTime? databaseTime = null;
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0))
                    databaseTime = reader.GetDateTime(0);

                return (true, null, databaseTime);
            }
            finally
            {
                conn.Dispose();
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    public static async Task<(bool Enabled, string? Reason)> GetLockdownAsync(
        string? connectionString,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (false, null);

        try
        {
            var conn = new NpgsqlConnection(connectionString);
            try
            {
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
                using var cmd = new NpgsqlCommand(
                    "SELECT lockdown_mode_enabled, lockdown_mode_reason FROM website_settings LIMIT 1", conn);
                using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    bool enabled = !reader.IsDBNull(0) && reader.GetBoolean(0);
                    string? reason = reader.IsDBNull(1) ? null : reader.GetString(1);
                    return (enabled, string.IsNullOrWhiteSpace(reason) ? null : reason);
                }

                return (false, null);
            }
            finally
            {
                conn.Dispose();
            }
        }
        catch
        {
            return (false, null);
        }
    }
}
