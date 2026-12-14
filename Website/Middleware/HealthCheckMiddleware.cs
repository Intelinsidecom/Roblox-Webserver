using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Website.Middleware
{
    public class HealthCheckMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly IConfiguration _configuration;
        private static readonly Stopwatch Uptime = Stopwatch.StartNew();

        public HealthCheckMiddleware(RequestDelegate next, IConfiguration configuration)
        {
            _next = next;
            _configuration = configuration;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var path = context.Request.Path.Value;
            if (path == null)
            {
                await _next(context);
                return;
            }

            bool isHealth = path.Equals("/health", StringComparison.OrdinalIgnoreCase);
            bool isHealthJson = path.Equals("/health/json", StringComparison.OrdinalIgnoreCase);
            if (!isHealth && !isHealthJson)
            {
                await _next(context);
                return;
            }

            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                await _next(context);
                return;
            }

            var connStr = _configuration.GetConnectionString("Default");
            var (databaseHealthy, databaseError, _) = await WebHealth.CheckDatabaseAsync(
                connStr, context.RequestAborted);

            bool healthy = databaseHealthy;
            context.Response.StatusCode = healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers["Cache-Control"] = "no-store, no-cache";
            context.Response.Headers["Pragma"] = "no-cache";
            context.Response.Headers["Roblox-Machine-Id"] = WebHealth.GetMachineId(_configuration);

            if (isHealthJson)
            {
                context.Response.ContentType = "application/json; charset=utf-8";
                if (HttpMethods.IsHead(context.Request.Method))
                    return;

                // Maintenance mode is a deliberate state, so report it instead of letting a
                // probe guess from the HTML body it gets on other routes.
                var (lockdownEnabled, lockdownReason) = databaseHealthy
                    ? await WebHealth.GetLockdownAsync(connStr, context.RequestAborted)
                    : (false, null);

                var arbiterUrl = _configuration["ArbiterUrl"] ?? "http://localhost:5000";
                var payload = new
                {
                    status = healthy ? WebHealth.HealthyBody : WebHealth.UnhealthyBody,
                    machineId = Environment.MachineName,
                    uptimeSeconds = Math.Round(Uptime.Elapsed.TotalSeconds, 1),
                    maintenance = lockdownEnabled,
                    maintenanceReason = lockdownReason,
                    checks = new
                    {
                        web = new { status = "Healthy" },
                        database = new
                        {
                            status = databaseHealthy ? "Healthy" : "Unhealthy",
                            error = databaseError
                        },
                        arbiter = new { url = arbiterUrl }
                    }
                };

                await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(payload,
                    new System.Text.Json.JsonSerializerOptions
                    {
                        PropertyNamingPolicy = null,
                        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
                    }), context.RequestAborted);
                return;
            }

            // Legacy shape: text/plain body of exactly "Healthy" or "Unhealthy".
            context.Response.ContentType = "text/plain";
            if (HttpMethods.IsHead(context.Request.Method))
                return;

            await context.Response.WriteAsync(healthy ? WebHealth.HealthyBody : WebHealth.UnhealthyBody,
                context.RequestAborted);
        }
    }
}
