using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace RCCArbiter.Endpoints
{
    public class CloseupEndpoint : ICompiledEndpoint
    {
        private IConfiguration? _configuration;
        public string Route => "/renderheadshot";
        public string ScriptName => "Closeup";

        public void SetConfiguration(IConfiguration configuration)
        {
            _configuration = configuration;
        }

        public IDictionary<string, string> MapParameters(HttpRequest req)
        {
            var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            var type = "headshot";
            var userId = req.Query.TryGetValue("userId", out var uid) ? uid.ToString() :
                        (req.Query.TryGetValue("playerId", out var pid) ? pid.ToString() : "1");

            var defaultX = "1024";
            var defaultY = "1024";

            var x = req.Query.TryGetValue("x", out var xv) ? xv.ToString() : defaultX;
            var y = req.Query.TryGetValue("y", out var yv) ? yv.ToString() : defaultY;

            string? configuredBase = _configuration?["Arbiter:BaseUrl"];
            var host = req.Host.HasValue ? req.Host.Value : "localhost";
            var scheme = string.IsNullOrEmpty(req.Scheme) ? "http" : req.Scheme;
            string inferred = $"{scheme}://{host}";
            var baseUrl = !string.IsNullOrWhiteSpace(configuredBase)
                ? configuredBase!
                : (req.Query.TryGetValue("baseUrl", out var bu) && !string.IsNullOrWhiteSpace(bu)
                    ? bu.ToString()
                    : inferred);

            var uploadUrl = req.Query.TryGetValue("uploadUrl", out var uu) && !string.IsNullOrWhiteSpace(uu)
                ? uu.ToString()
                : _configuration?["Arbiter:UploadUrl"] ?? string.Empty;

            var accessKey = req.Query.TryGetValue("accessKey", out var ak) && !string.IsNullOrWhiteSpace(ak)
                ? ak.ToString()
                : _configuration?["Arbiter:AccessKey"] ?? string.Empty;

            p["type"] = type;
            p["userId"] = userId;
            p["fileExtension"] = "PNG";
            p["x"] = x;
            p["y"] = y;
            p["baseUrl"] = baseUrl;
            p["uploadUrl"] = uploadUrl;
            p["accessKey"] = accessKey;
            p["characterAppearanceUrl"] = $"{baseUrl}/v1.1/avatar-fetch?placeId=0&userId={userId}";
            p["quadratic"] = "true";
            p["baseHatZoom"] = "40";
            p["maxHatZoom"] = "60";
            p["cameraOffsetX"] = "0";
            p["cameraOffsetY"] = "0";
            return p;
        }
    }
}
