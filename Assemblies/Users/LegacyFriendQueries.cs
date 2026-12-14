using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;

namespace Users
{
    /// <summary>
    /// Backing queries for the legacy www.roblox.com/friends/json endpoint that the 2016 core
    /// scripts call through Http.GetFriendsAsync / Http.GetRequestedFriendsAsync
    /// (PlatformContent/durango/scripts/ui/Modules/Http.lua).
    ///
    /// currentPage is a ROW OFFSET (0, pageSize, pageSize * 2, ...), matching the paging the
    /// friends page uses on /users/friends/list-json.
    /// </summary>
    public static partial class UserQueries
    {
        /// <summary>
        /// Legacy friends/json accepts friendsType as a number (Http.GetFriendsAsync sends 1,
        /// Http.GetRequestedFriendsAsync sends 3) or as the name the friends page uses
        /// (AllFriends, FriendRequests, Following, Followers). Anything unknown falls back to AllFriends.
        /// </summary>
        public static string NormalizeLegacyFriendsType(string? friendsType)
        {
            if (string.IsNullOrWhiteSpace(friendsType))
                return "AllFriends";

            switch (friendsType!.Trim().ToLowerInvariant())
            {
                case "0":
                case "1":
                case "allfriends":
                case "bestfriends":
                    return "AllFriends";
                case "2":
                case "requestingfriends":
                    return "RequestingFriends";
                case "3":
                case "requestedfriends":
                case "friendrequests":
                    return "RequestedFriends";
                case "4":
                case "following":
                    return "Following";
                case "5":
                case "followers":
                    return "Followers";
                default:
                    return "AllFriends";
            }
        }

        /// <summary>
        /// Returns the legacy friends/json envelope:
        /// UserId, TotalFriends, CurrentPage, PageSize, TotalPages, FriendsType, Friends[].
        /// Every friend entry carries UserId, Username, AvatarUri, AvatarFinal, IsBestFriend,
        /// FriendshipStatus (number), OnlineStatus { LocationOrLastSeen, ImageUrl, AlternateText }
        /// and, for the request types, InvitationId.
        /// </summary>
        public static async Task<Dictionary<string, object?>> GetLegacyFriendsJsonAsync(
            string connectionString, long userId, long currentPage, int pageSize, string? friendsType,
            CancellationToken cancellationToken = default)
        {
            var resolvedType = NormalizeLegacyFriendsType(friendsType);
            var offset = currentPage > 0 ? currentPage : 0;
            var limit = pageSize <= 0 ? 30 : Math.Min(pageSize, 100);

            var envelope = new Dictionary<string, object?>
            {
                ["UserId"] = userId,
                ["TotalFriends"] = 0,
                ["CurrentPage"] = offset,
                ["PageSize"] = limit,
                ["TotalPages"] = 0,
                ["FriendsType"] = resolvedType,
                ["Friends"] = new List<Dictionary<string, object?>>()
            };

            if (string.IsNullOrWhiteSpace(connectionString) || userId <= 0)
                return envelope;

            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            // All list queries return 11 columns:
            // 0: user_id, 1: user_name, 2: thumbnail_url, 3: last_activity,
            // 4: presence_universe_id, 5: in_game, 6: in_studio, 7: status_text,
            // 8: presence universe name, 9: total_points, 10: invitation_id (null unless a request type)
            string sql;
            switch (resolvedType)
            {
                case "RequestingFriends":
                    sql = @"
                        select u.user_id, u.user_name, coalesce(u.headshot_thumbnail_url, '') as thumbnail_url,
                               u.last_activity, u.presence_universe_id, u.in_game, u.in_studio, u.status_text,
                               un.name, u.total_points, fr.id as invitation_id
                        from friend_requests fr
                        join users u on u.user_id = fr.receiver_id
                        left join universes un on un.universe_id = u.presence_universe_id
                        where fr.sender_id = @userId and fr.status = 'pending'
                        order by fr.created_at desc
                        offset @offset limit @limit";
                    break;

                case "RequestedFriends":
                    sql = @"
                        select u.user_id, u.user_name, coalesce(u.headshot_thumbnail_url, '') as thumbnail_url,
                               u.last_activity, u.presence_universe_id, u.in_game, u.in_studio, u.status_text,
                               un.name, u.total_points, fr.id as invitation_id
                        from friend_requests fr
                        join users u on u.user_id = fr.sender_id
                        left join universes un on un.universe_id = u.presence_universe_id
                        where fr.receiver_id = @userId and fr.status = 'pending'
                        order by fr.created_at desc
                        offset @offset limit @limit";
                    break;

                case "Following":
                    sql = @"
                        select u.user_id, u.user_name, coalesce(u.headshot_thumbnail_url, '') as thumbnail_url,
                               u.last_activity, u.presence_universe_id, u.in_game, u.in_studio, u.status_text,
                               un.name, u.total_points, null::bigint as invitation_id
                        from users u
                        left join universes un on un.universe_id = u.presence_universe_id
                        where u.user_id = any(
                            select unnest(following) from users where user_id = @userId
                        )
                        order by u.user_name
                        offset @offset limit @limit";
                    break;

                case "Followers":
                    sql = @"
                        select u.user_id, u.user_name, coalesce(u.headshot_thumbnail_url, '') as thumbnail_url,
                               u.last_activity, u.presence_universe_id, u.in_game, u.in_studio, u.status_text,
                               un.name, u.total_points, null::bigint as invitation_id
                        from users u
                        left join universes un on un.universe_id = u.presence_universe_id
                        where u.user_id = any(
                            select unnest(followers) from users where user_id = @userId
                        )
                        order by u.user_name
                        offset @offset limit @limit";
                    break;

                default: // AllFriends
                    sql = @"
                        select u.user_id, u.user_name, coalesce(u.headshot_thumbnail_url, '') as thumbnail_url,
                               u.last_activity, u.presence_universe_id, u.in_game, u.in_studio, u.status_text,
                               un.name, u.total_points, null::bigint as invitation_id
                        from user_friends uf
                        join users u on u.user_id = uf.friend_user_id
                        left join universes un on un.universe_id = u.presence_universe_id
                        where uf.user_id = @userId
                        order by u.user_name
                        offset @offset limit @limit";
                    break;
            }

            var friends = new List<Dictionary<string, object?>>();
            using (var cmd = new NpgsqlCommand(sql, conn))
            {
                cmd.Parameters.AddWithValue("userId", userId);
                cmd.Parameters.AddWithValue("offset", offset);
                cmd.Parameters.AddWithValue("limit", limit);

                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var friendUserId = reader.GetInt64(0);
                    var username = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    var thumbnailUrl = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    DateTime? lastActivity = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3);
                    bool inGame = !reader.IsDBNull(5) && reader.GetBoolean(5);
                    bool inStudio = !reader.IsDBNull(6) && reader.GetBoolean(6);
                    var statusText = reader.IsDBNull(7) ? "" : reader.GetString(7);
                    var universeName = reader.IsDBNull(8) ? "" : reader.GetString(8);
                    var points = reader.IsDBNull(9) ? 0L : Convert.ToInt64(reader.GetValue(9));

                    // Presence is derived the same way the rest of the server derives it.
                    var isOnline = lastActivity.HasValue && (DateTime.UtcNow - lastActivity.Value).TotalMinutes < 5;
                    friends.Add(BuildLegacyFriendEntry(
                        friendUserId, username, thumbnailUrl, isOnline, inGame, inStudio,
                        statusText, universeName, points, lastActivity,
                        resolvedType,
                        reader.IsDBNull(10) ? (long?)null : reader.GetInt64(10)));
                }
            }

            var totalFriends = await GetLegacyFriendsCountAsync(conn, userId, resolvedType, cancellationToken).ConfigureAwait(false);

            envelope["TotalFriends"] = totalFriends;
            envelope["TotalPages"] = limit > 0 ? (totalFriends + limit - 1) / limit : 0;
            envelope["Friends"] = friends;
            return envelope;
        }

        private static Dictionary<string, object?> BuildLegacyFriendEntry(
            long friendUserId, string username, string thumbnailUrl, bool isOnline, bool inGame, bool inStudio,
            string statusText, string universeName, long points, DateTime? lastActivity,
            string resolvedType, long? invitationId)
        {
            string locationOrLastSeen;
            string alternateText;
            string imageUrl;

            if (isOnline)
            {
                if (inGame)
                {
                    locationOrLastSeen = string.IsNullOrWhiteSpace(universeName) ? "Game" : universeName;
                    alternateText = string.Format(CultureInfo.InvariantCulture, "{0} is online at {1}.", username, locationOrLastSeen);
                }
                else if (inStudio)
                {
                    locationOrLastSeen = "Studio";
                    alternateText = string.Format(CultureInfo.InvariantCulture, "{0} is online in Studio.", username);
                }
                else
                {
                    locationOrLastSeen = string.IsNullOrWhiteSpace(statusText) ? "Website" : statusText;
                    alternateText = string.IsNullOrWhiteSpace(statusText)
                        ? string.Format(CultureInfo.InvariantCulture, "{0} is online.", username)
                        : string.Format(CultureInfo.InvariantCulture, "{0} is online at {1}.", username, locationOrLastSeen);
                }

                // 2016-era www served presence icons from the friends status sprite sheet.
                imageUrl = "/images/Home/friendsstatus.svg";
            }
            else
            {
                var lastSeen = lastActivity.HasValue
                    ? lastActivity.Value.ToUniversalTime().ToString("M/d/yyyy h:mm:ss tt", CultureInfo.InvariantCulture)
                    : "";
                locationOrLastSeen = lastSeen;
                alternateText = string.IsNullOrEmpty(lastSeen)
                    ? string.Format(CultureInfo.InvariantCulture, "{0} is offline.", username)
                    : string.Format(CultureInfo.InvariantCulture, "{0} is offline (last seen {1}).", username, lastSeen);
                imageUrl = "";
            }

            var fullPoints = points.ToString("#,0", CultureInfo.InvariantCulture);
            var truncated = points >= 10000;

            var entry = new Dictionary<string, object?>
            {
                ["UserId"] = friendUserId,
                ["Username"] = username,
                ["AvatarUri"] = thumbnailUrl,
                ["AvatarFinal"] = !string.IsNullOrEmpty(thumbnailUrl),
                ["IsBestFriend"] = false,
                // Enum.FriendStatus: NotFriend = 1, Friend = 2, FriendRequestSent = 3, FriendRequestReceived = 4
                ["FriendshipStatus"] = resolvedType switch
                {
                    "AllFriends" => 2,
                    "RequestingFriends" => 3,
                    "RequestedFriends" => 4,
                    _ => 1
                },
                ["OnlineStatus"] = new Dictionary<string, object?>
                {
                    ["LocationOrLastSeen"] = locationOrLastSeen,
                    ["ImageUrl"] = imageUrl,
                    ["AlternateText"] = alternateText
                },
                ["Points"] = new Dictionary<string, object?>
                {
                    ["FullPoints"] = fullPoints,
                    ["WasPointsTruncated"] = truncated,
                    ["DisplayPoints"] = truncated
                        ? string.Format(CultureInfo.InvariantCulture, "{0}K+", points / 1000)
                        : fullPoints
                }
            };

            if (invitationId.HasValue)
                entry["InvitationId"] = invitationId.Value;

            return entry;
        }

        private static async Task<long> GetLegacyFriendsCountAsync(
            NpgsqlConnection conn, long userId, string resolvedType, CancellationToken cancellationToken)
        {
            string sql = resolvedType switch
            {
                "RequestingFriends" => "select count(*) from friend_requests where sender_id = @userId and status = 'pending'",
                "RequestedFriends" => "select count(*) from friend_requests where receiver_id = @userId and status = 'pending'",
                "Following" => "select coalesce(array_length((select following from users where user_id = @userId), 1), 0)",
                "Followers" => "select coalesce(array_length((select followers from users where user_id = @userId), 1), 0)",
                _ => "select count(*) from user_friends where user_id = @userId"
            };

            using var cmd = new NpgsqlCommand(sql, conn);
            cmd.Parameters.AddWithValue("userId", userId);
            var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return result == null || result is DBNull ? 0L : Convert.ToInt64(result);
        }
    }
}
