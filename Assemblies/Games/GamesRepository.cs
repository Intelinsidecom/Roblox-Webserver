using Npgsql;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Assets;
using Common;

namespace Games;

public static class GamesRepository
{
    public static async Task<string?> GetPlaceAssetHashAsync(string connectionString, long placeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT content_hash 
                               FROM assets 
                               WHERE asset_id = @placeId AND is_place = true";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("placeId", placeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    public static async Task<string?> GetPlaceGeneratedIconUrlAsync(string connectionString, long placeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT place_generated_icon_url
                               FROM assets
                               WHERE asset_id = @placeId AND is_place = true";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("placeId", placeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    public static async Task<long?> GetUniverseIdFromPlaceIdAsync(string connectionString, long placeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT universe_id 
                               FROM universes 
                               WHERE @placeId = ANY(place_ids) 
                               OR root_place_id = @placeId";


        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("placeId", placeId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        
        if (result == null || result == DBNull.Value)
            return null;
            
        return Convert.ToInt64(result);
    }

    public static async Task<long?> GetRootPlaceIdAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connection string is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT root_place_id 
                               FROM universes 
                               WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        if (result == null || result == DBNull.Value)
            return null;

        return Convert.ToInt64(result);
    }

    public static async Task<bool> AddDeveloperProductToUniverseAsync(string connectionString, long universeId, JsonElement developerProduct, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"UPDATE universes 
                               SET developer_products = developer_products || @developerProduct::jsonb
                               WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("developerProduct", developerProduct.GetRawText());

        var rowsAffected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rowsAffected > 0;
    }

    public static async Task<bool> UpdateDeveloperProductInUniverseAsync(string connectionString, long universeId, long developerProductId, JsonElement developerProduct, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"UPDATE universes 
                               SET developer_products = 
                                   jsonb_set(
                                       developer_products, 
                                       (elem - 1)::text[], 
                                       @developerProduct::jsonb
                                   )
                               FROM jsonb_array_elements(developer_products) WITH ORDINALITY arr(elem, index)
                               WHERE universe_id = @universeId 
                                 AND elem->>'developerProductId' = @developerProductId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("developerProductId", developerProductId);
        cmd.Parameters.AddWithValue("developerProduct", developerProduct.GetRawText());

        var rowsAffected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rowsAffected > 0;
    }

    public static async Task<bool> RemoveDeveloperProductFromUniverseAsync(string connectionString, long universeId, long developerProductId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"UPDATE universes 
                               SET developer_products = (
                                   SELECT jsonb_agg(elem)
                                   FROM jsonb_array_elements(developer_products) elem
                                   WHERE elem->>'developerProductId' != @developerProductId
                               )
                               WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("developerProductId", developerProductId);

        var rowsAffected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rowsAffected > 0;
    }

    public static async Task<List<JsonElement>?> GetUniverseDeveloperProductsAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT developer_products 
                               FROM universes 
                               WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        
        if (result == null || result == DBNull.Value)
            return null;

        var developerProductsJson = result.ToString();
        if (string.IsNullOrWhiteSpace(developerProductsJson) || developerProductsJson == "[]")
            return new List<JsonElement>();

        var developerProducts = JsonSerializer.Deserialize<List<JsonElement>>(developerProductsJson);
        return developerProducts;
    }

    public static async Task<long> GenerateUniverseDeveloperProductIdAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT COALESCE(MAX((elem->>'developerProductId')::bigint), 0) + 1
                               FROM universes, jsonb_array_elements(developer_products) elem";

        using var cmd = new NpgsqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        
        return Convert.ToInt64(result);
    }

    public static async Task<string?> GetUniverseGameYearAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT game_year FROM universes WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);

        if (result == null || result ==DBNull.Value)
            return null;

        return result.ToString();
    }

    public static async Task<bool> SetUniverseGameYearAsync(string connectionString, long universeId, string? gameYear, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"UPDATE universes SET game_year = @gameYear WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("gameYear", (object?)gameYear ??DBNull.Value);

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0;
    }

    public static async Task<long?> GetUniverseOwnerAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT creator_user_id 
                               FROM universes 
                               WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        
        if (result == null || result == DBNull.Value)
            return null;
            
        return Convert.ToInt64(result);
    }

    public static async Task<UniverseInfo?> GetUniverseAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT u.universe_id, u.name, u.creator_user_id, u.place_ids, u.privacy_level, u.Studio_Access_To_APIs, u.root_place_id, 
                                    COALESCE(u.visit_count, 0) as visit_count,
                                    u.team_create_enabled,
                                    u.created_at
                               FROM universes u
                               WHERE u.universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var placeIds = reader.GetFieldValue<long[]>(3);
            var rootPlaceId = !reader.IsDBNull(6) ? reader.GetInt64(6) : (placeIds.Length > 0 ? placeIds[0] : 0);
            
            return new UniverseInfo
            {
                UniverseId = reader.GetInt64(0),
                Name = reader.GetString(1),
                CreatorUserId = reader.GetInt64(2),
                RootPlaceId = rootPlaceId,
                PrivacyLevel = reader.IsDBNull(4) ? 1 : reader.GetInt16(4),
                Studio_Access_To_APIs = reader.IsDBNull(5) ? false : reader.GetBoolean(5),
                VisitCount = reader.GetInt32(7),
                PlayingCount = 0,
                Description = null,
                TeamCreateEnabled = reader.IsDBNull(8) ? false : reader.GetBoolean(8),
                CreatedAt = reader.IsDBNull(9) ? null : reader.GetDateTime(9)
            };
        }
        
        return null;
    }

    public static async Task<bool> SetTeamCreateEnabledAsync(string connectionString, long universeId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"UPDATE universes SET team_create_enabled = @enabled WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("enabled", enabled);

        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return rows > 0;
    }

    public static async Task<UniverseInfo?> GetUniverseStatsAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT u.visit_count, a.last_updated, a.created_at, COALESCE(a.upvotes, 0), COALESCE(a.downvotes, 0)
                             FROM universes u
                             INNER JOIN assets a ON u.root_place_id = a.asset_id
                             WHERE u.universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new UniverseInfo
            {
                UniverseId = universeId,
                VisitCount = reader.IsDBNull(0) ? 0 : reader.GetInt32(0),
                LastUpdated = reader.IsDBNull(1) ? null : reader.GetDateTime(1),
                CreatedAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2),
                Upvotes = reader.GetInt32(3),
                Downvotes = reader.GetInt32(4)
            };
        }

        return null;
    }

    public static async Task<string?> GetPlaceDescriptionAsync(string connectionString, long placeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT description 
                                FROM assets 
                                WHERE asset_id = @placeId AND is_place = true";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("placeId", placeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    /// <summary>
    /// Gets the owner user ID for an asset. Returns null if the asset doesn't exist.
    /// </summary>
    public static async Task<long?> GetAssetOwnerAsync(string connectionString, long assetId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (assetId <= 0)
            throw new ArgumentOutOfRangeException(nameof(assetId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT owner_user_id FROM assets WHERE asset_id = @assetId";

        using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 30 };
        cmd.Parameters.AddWithValue("assetId", assetId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result == null || result == DBNull.Value)
            return null;

        return Convert.ToInt64(result);
    }

    /// <summary>
    /// Replaces a place asset with new file content. Computes the hash, saves the file,
    /// archives the old hash in version history, and updates the database.
    /// Returns (true, null) on success, or (false, errorMessage) on failure.
    /// </summary>
    public static async Task<(bool Success, string? Error)> ReplacePlaceAssetAsync(
        string connectionString,
        string assetsDirectory,
        long placeId,
        byte[] fileBytes,
        CancellationToken cancellationToken = default,
        AssetService? assetService = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            return (false, "Connection string is required");
        if (string.IsNullOrWhiteSpace(assetsDirectory))
            return (false, "Assets directory not configured");
        if (placeId <= 0)
            return (false, "Invalid place ID");
        if (fileBytes == null || fileBytes.Length == 0)
            return (false, "Empty file body");

        // Validate the place file content
        var (isValid, validationError) = AssetValidationHelper.ValidatePlaceContent(fileBytes);
        if (!isValid)
            return (false, validationError);

        // Verify the asset exists and is a place
        long? ownerId;
        string? currentHash;
        using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            const string sql = @"SELECT asset_id, content_hash, owner_user_id FROM assets WHERE asset_id = @placeId AND is_place = true";

            using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("placeId", placeId);

            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                return (false, $"Asset {placeId} not found or is not a place.");

            currentHash = reader.IsDBNull(1) ? null : reader.GetString(1);
            ownerId = reader.IsDBNull(2) ? (long?)null : reader.GetInt64(2);
        }

        var newHash = HashingUtilities.GenerateFileHash(fileBytes);

        if (string.Equals(currentHash, newHash, StringComparison.OrdinalIgnoreCase))
            return (true, null);

        // Save the file to the assets directory
        var assetFolder = Path.Combine(assetsDirectory, "asset");
        Directory.CreateDirectory(assetFolder);
        var fileName = newHash + ".rbxl";
        var filePath = Path.Combine(assetFolder, fileName);

        try
        {
            File.WriteAllBytes(filePath, fileBytes);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to save file: {ex.Message}");
        }

        // Archive the old hash in version history (if there was one)
        if (!string.IsNullOrWhiteSpace(currentHash))
        {
            try
            {
                await VersionHistory.AddVersionEntryAsync(connectionString, placeId, currentHash, cancellationToken, assetService).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[ReplacePlaceAssetAsync] Failed to add version entry for asset {placeId}: {ex.Message}");
            }
        }

        // Update the asset record
        using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            const string updateSql = @"
                UPDATE assets 
                SET content_hash = @newHash,
                    file_extension = '.rbxl',
                    content_type = 'application/octet-stream',
                    last_updated = CURRENT_TIMESTAMP
                WHERE asset_id = @placeId AND is_place = true";

            using var cmd = new NpgsqlCommand(updateSql, conn) { CommandTimeout = 30 };
            cmd.Parameters.AddWithValue("newHash", newHash);
            cmd.Parameters.AddWithValue("placeId", placeId);

            var rowsAffected = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rowsAffected == 0)
                return (false, $"Failed to update asset {placeId}.");
        }

        return (true, null);
    }

    public static async Task<string?> GetUniverseAliasesAsync(string connectionString, long universeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT aliases FROM universes WHERE universe_id = @universeId";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result == null || result == DBNull.Value)
            return null;

        return result.ToString();
    }

    public static async Task<bool> ValidatePlaceJoinAsync(string connectionString, long placeId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var cmd = new NpgsqlCommand(
            "SELECT asset_type_id FROM assets WHERE asset_id = @placeId LIMIT 1", conn);
        cmd.Parameters.AddWithValue("placeId", placeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is int typeId && typeId == 9;
    }

    public static async Task<List<GamePassStoreItem>> GetGamePassesForUniverseAsync(
        string connectionString,
        long universeId,
        int startIndex = 0,
        int maxRows = 50,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT a.asset_id, a.name, a.thumbnail_url, COALESCE(a.price, 0), a.owner_user_id
            FROM assets a
            WHERE a.belongs_to_universe = @universeId
              AND a.asset_type_id = 34
              AND a.on_sale = true
            ORDER BY a.created_at DESC, a.asset_id DESC
            LIMIT @maxRows OFFSET @startIndex";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);
        cmd.Parameters.AddWithValue("maxRows", maxRows);
        cmd.Parameters.AddWithValue("startIndex", startIndex);

        var items = new List<GamePassStoreItem>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new GamePassStoreItem
            {
                AssetId = reader.GetInt64(0),
                Name = reader.IsDBNull(1) ? "Unnamed" : reader.GetString(1),
                ThumbnailUrl = reader.IsDBNull(2) ? null : reader.GetString(2),
                Price = reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                OwnerUserId = reader.IsDBNull(4) ? 0 : reader.GetInt64(4),
            });
        }

        return items;
    }

    public static async Task<int> GetGamePassCountForUniverseAsync(
        string connectionString,
        long universeId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (universeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(universeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT COUNT(*) FROM assets
            WHERE belongs_to_universe = @universeId
              AND asset_type_id = 34
              AND on_sale = true";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("universeId", universeId);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is int count ? count : 0;
    }

    public sealed class BadgeInfo
    {
        public long AssetId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string? ThumbnailUrl { get; set; }
        public DateTime CreatedAt { get; set; }
        public string CreatorName { get; set; } = string.Empty;
        public long CreatorUserId { get; set; }
        public long TotalWon { get; set; }
        public long WonYesterday { get; set; }
        public string Rarity { get; set; } = string.Empty;
    }

    public static (double NumericPercent, string Label) GetRarity(long totalWon, long totalVisits)
    {
        if (totalVisits <= 0)
            return (0.0, "Impossible");

        var pct = (double)totalWon / totalVisits * 100.0;
        var label = pct switch
        {
            < 1.0  => "Impossible",
            < 5.0  => "Insane",
            < 15.0 => "Extreme",
            < 30.0 => "Hard",
            _      => "Moderate"
        };
        return (Math.Round(pct, 1), label);
    }

    public static string GetRarityString(long totalWon, long totalVisits)
    {
        var (pct, label) = GetRarity(totalWon, totalVisits);
        return $"{pct:0.0}% ({label})";
    }

    public static async Task<List<BadgeInfo>> GetBadgesForPlaceAsync(
        string connectionString,
        long placeId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (placeId <= 0)
            throw new ArgumentOutOfRangeException(nameof(placeId));

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT a.asset_id, a.name, a.description, a.thumbnail_url, a.created_at,
                u.user_name, u.user_id
            FROM assets a
            LEFT JOIN users u ON a.owner_user_id = u.user_id
            WHERE a.belongs_to_universe = (
                SELECT universe_id FROM universes
                WHERE @placeId = ANY(place_ids) OR root_place_id = @placeId
                LIMIT 1
            )
            AND a.asset_type_id = 21
            ORDER BY a.created_at DESC, a.asset_id DESC
            LIMIT 100";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("placeId", placeId);

        var badges = new List<BadgeInfo>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            badges.Add(new BadgeInfo
            {
                AssetId = reader.GetInt64(0),
                Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                Description = reader.IsDBNull(2) ? null : reader.GetString(2),
                ThumbnailUrl = reader.IsDBNull(3) ? null : reader.GetString(3),
                CreatedAt = reader.GetDateTime(4),
                CreatorName = reader.IsDBNull(5) ? string.Empty : reader.GetString(5),
                CreatorUserId = reader.IsDBNull(6) ? 0 : reader.GetInt64(6),
            });
        }

        return badges;
    }

    public static async Task<Dictionary<long, (long TotalWon, long WonYesterday)>> GetBadgeStatsAsync(
        string connectionString,
        IReadOnlyList<long> badgeIds,
        CancellationToken cancellationToken = default,
        bool subtractCreator = false)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("connectionString is required", nameof(connectionString));
        if (badgeIds == null || badgeIds.Count == 0)
            return new Dictionary<long, (long, long)>();

        using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        const string sql = @"SELECT asset_id, COUNT(*),
                COUNT(*) FILTER (WHERE created_at >= now() - interval '1 day')
            FROM user_assets
            WHERE asset_id = ANY(@ids)
            GROUP BY asset_id;";

        using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("ids", badgeIds);

        var dict = new Dictionary<long, (long TotalWon, long WonYesterday)>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var totalWon = reader.GetInt64(1);
            var wonYesterday = reader.GetInt64(2);
            if (subtractCreator)
            {
                totalWon = Math.Max(0, totalWon - 1);
                wonYesterday = Math.Max(0, wonYesterday - 1);
            }
            dict[reader.GetInt64(0)] = (totalWon, wonYesterday);
        }
        return dict;
    }
}
