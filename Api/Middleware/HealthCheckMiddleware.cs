using System;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Api.Middleware;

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
        var path = context.Request.Path;
        bool isHealth = path.Equals("/health", StringComparison.OrdinalIgnoreCase);
        bool isHealthJson = path.Equals("/health/json", StringComparison.OrdinalIgnoreCase);

        if ((!isHealth && !isHealthJson) ||
            (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)))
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

        if (HttpMethods.IsHead(context.Request.Method))
            return;

        if (isHealthJson)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            var payload = new
            {
                status = healthy ? WebHealth.HealthyBody : WebHealth.UnhealthyBody,
                machineId = Environment.MachineName,
                uptimeSeconds = Math.Round(Uptime.Elapsed.TotalSeconds, 1),
                checks = new
                {
                    api = new { status = "Healthy" },
                    database = new
                    {
                        status = databaseHealthy ? "Healthy" : "Unhealthy",
                        error = databaseError
                    }
                }
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(payload, new JsonSerializerOptions
            {
                PropertyNamingPolicy = null,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
            }), context.RequestAborted);
            return;
        }

        context.Response.ContentType = "text/plain";
        await context.Response.WriteAsync(healthy ? WebHealth.HealthyBody : WebHealth.UnhealthyBody,
            context.RequestAborted);
    }
}
