using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using RCCArbiter.Scripting;
using RCCArbiter.Endpoints;
using System.Reflection;
using System.Net.Sockets;
using System.Globalization;

namespace RCCArbiter
{
    public class PlayerCountRequest
    {
        public int PlayerCount { get; set; }
    }

    /// <summary>
    /// Token-based callback system for game server reporting
    /// Ensures only authorized callbacks can complete report requests
    /// </summary>
    public class ReportCallbackManager
    {
        private readonly ConcurrentDictionary<string, CallbackEntry> _pendingCallbacks = new();
        private readonly Timer _cleanupTimer;
        private readonly TimeSpan _tokenTimeout = TimeSpan.FromSeconds(30);

        private class CallbackEntry
        {
            public string Token { get; set; } = string.Empty;
            public string GameId { get; set; } = string.Empty;
            public TaskCompletionSource<Dictionary<string, object>> CompletionSource { get; set; } = new();
            public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
            public bool IsCompleted { get; set; } = false;
        }

        public ReportCallbackManager()
        {
            _cleanupTimer = new Timer(_ => Program.RunGuarded("ReportCallbackManager.CleanupExpiredTokens", () => CleanupExpiredTokens()), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }

        /// <summary>
        /// Create a new callback token and return the completion task
        /// </summary>
        public (string token, Task<Dictionary<string, object>> completionTask) CreateCallback(string gameId)
        {
            var token = Guid.NewGuid().ToString("N"); // N format = 32 chars no dashes
            var entry = new CallbackEntry
            {
                Token = token,
                GameId = gameId,
                CreatedAt = DateTime.UtcNow
            };

            _pendingCallbacks[token] = entry;
            return (token, entry.CompletionSource.Task);
        }

        /// <summary>
        /// Complete a callback with received data. Returns true if token was valid.
        /// </summary>
        public bool CompleteCallback(string token, Dictionary<string, object> data)
        {
            if (!_pendingCallbacks.TryGetValue(token, out var entry))
            {
                return false;
            }

            if (entry.IsCompleted)
            {
                return false;
            }

            if (DateTime.UtcNow - entry.CreatedAt > _tokenTimeout)
            {
                _pendingCallbacks.TryRemove(token, out _);
                return false;
            }

            entry.IsCompleted = true;
            _pendingCallbacks.TryRemove(token, out _);
            entry.CompletionSource.TrySetResult(data);
            
            return true;
        }

        /// <summary>
        /// Cancel a pending callback (e.g., if script execution fails)
        /// </summary>
        public void CancelCallback(string token, string reason)
        {
            if (_pendingCallbacks.TryRemove(token, out var entry))
            {
                entry.CompletionSource.TrySetCanceled();
            }
        }

        private void CleanupExpiredTokens()
        {
            var now = DateTime.UtcNow;
            var expired = _pendingCallbacks
                .Where(kvp => now - kvp.Value.CreatedAt > _tokenTimeout)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var token in expired)
            {
                if (_pendingCallbacks.TryRemove(token, out var entry))
                {
                    entry.CompletionSource.TrySetCanceled();
                }
            }
        }

        public void Dispose()
        {
            _cleanupTimer?.Dispose();
        }
    }

    partial class Program
    {
        private static RCCClient? _rccClient;
        private static IConfiguration? _configuration;
        private static RCCProcessManager? _renderingRCC;
        private static RenderingRccManager? _renderMgr;
        private static GameServerManager? _gameServerManager;
        private static CloudEditManager? _cloudEditManager;

        /// <summary>
        /// Resolves year and forceJson for a given config section (e.g. "RCCService" or "Rendering").
        /// Reads from root-level RccConfigs section, falling back to the section's own Year key.
        /// </summary>
        private static (string? year, bool forceJson) GetRccYearConfig(IConfiguration config, string section)
        {
            var year = config[$"{section}:Year"];
            bool forceJson = false;

            if (!string.IsNullOrWhiteSpace(year))
            {
                var forceJsonVal = config[$"RccConfigs:{year}:ForceJson"];
                if (string.Equals(forceJsonVal, "true", StringComparison.OrdinalIgnoreCase))
                    forceJson = true;
            }

            return (year, forceJson);
        }

        static void Main(string[] args)
        {
            Console.WriteLine("=== RCC Service Arbiter ===");
            Console.WriteLine();

            AppDomain.CurrentDomain.UnhandledException += (sender, e) => LogCrash(e.ExceptionObject as Exception, "AppDomain.UnhandledException");
            TaskScheduler.UnobservedTaskException += (sender, e) =>
            {
                LogCrash(e.Exception, "TaskScheduler.UnobservedTaskException");
                e.SetObserved();
            };

            _configuration = new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json", optional: true, reloadOnChange: true)
                .Build();

            PortManager.Initialize(_configuration);

            string rccUrl;
            bool autoStartRCC = false;
            bool httpFlag = args.Any(a => string.Equals(a, "--http", StringComparison.OrdinalIgnoreCase));
            bool httpEnabledInConfig = string.Equals(_configuration["HttpServer:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
            
            if (httpFlag || httpEnabledInConfig)
            {
                autoStartRCC = string.Equals(_configuration["Rendering:AutoStart"], "true", StringComparison.OrdinalIgnoreCase);
                
                if (autoStartRCC)
                {
                    try
                    {
                        _renderingRCC = new RCCProcessManager(_configuration, "Rendering");
                        _renderingRCC.Start();
                        _renderingRCC.EnableAutoRestart();
                        rccUrl = _renderingRCC.ServiceUrl;
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Failed to start Rendering RCC: {ex.Message}");
                        Console.WriteLine("Falling back to configured RCC Service URL...");
                        Console.WriteLine();
                        rccUrl = _configuration["RCCService:ServiceUrl"] ?? "http://localhost:53640";
                    }
                }
                else
                {
                    rccUrl = _configuration["RCCService:ServiceUrl"] ?? "http://localhost:53640";
                    if (args.Length > 0 && !args[0].StartsWith("--"))
                    {
                        rccUrl = args[0];
                    }
                }
                
                Console.WriteLine($"HTTP Mode - Connecting to RCC Service at: {rccUrl}");
                Console.WriteLine();
                StartHttpServer(rccUrl);
                return;
            }
            
            autoStartRCC = string.Equals(_configuration["Rendering:AutoStart"], "true", StringComparison.OrdinalIgnoreCase);
            
            if (autoStartRCC)
            {
                try
                {
                    _renderingRCC = new RCCProcessManager(_configuration, "Rendering");
                    _renderingRCC.Start();
                    _renderingRCC.EnableAutoRestart();
                    rccUrl = _renderingRCC.ServiceUrl;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to start Rendering RCC: {ex.Message}");
                    Console.WriteLine("Falling back to configured RCC Service URL...");
                    Console.WriteLine();
                    rccUrl = _configuration["RCCService:ServiceUrl"] ?? "http://localhost:53640";
                }
            }
            else
            {
                rccUrl = _configuration["RCCService:ServiceUrl"] ?? "http://localhost:53640";
                if (args.Length > 0 && !args[0].StartsWith("--"))
                {
                    rccUrl = args[0];
                }
            }
            
            Console.WriteLine($"Interactive Mode - Connecting to RCC Service at: {rccUrl}");
            Console.WriteLine();

            try
            {
                using (var client = new RCCClient(rccUrl))
                {
                    Console.WriteLine("Interactive Mode");
                    Console.WriteLine("Type Lua and press Enter to execute.");
                    Console.WriteLine("Type 'exit' to quit.");
                    Console.WriteLine("Shortcut: press 'o' to run Scripts/HelloWorld.lua if present.");
                    Console.WriteLine();

                    while (true)
                    {
                        Console.Write("Lua> ");
                        string? input = Console.ReadLine();

                        if (string.IsNullOrWhiteSpace(input))
                            continue;

                        if (input.Equals("exit", StringComparison.OrdinalIgnoreCase))
                            break;

                        string luaScript = input;
                        if (input.Length == 1 && (input.Equals("o", StringComparison.OrdinalIgnoreCase)))
                        {
                            var helloPath = Path.Combine(Directory.GetCurrentDirectory(), "Scripts", "HelloWorld.lua");
                            if (File.Exists(helloPath))
                            {
                                luaScript = File.ReadAllText(helloPath);
                            }
                            else
                            {
                                luaScript = "print('Hello World from Lua!')";
                            }
                            Console.WriteLine("(HelloWorld)");
                        }
                        else
                        {
                            var scriptsDir = Path.Combine(Directory.GetCurrentDirectory(), "Scripts");
                            string fileName = input.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ? input : input + ".lua";
                            var fullPath = Path.Combine(scriptsDir, fileName);
                            if (File.Exists(fullPath))
                            {
                                luaScript = File.ReadAllText(fullPath);
                                Console.WriteLine($"(Loaded {fileName})");
                            }
                        }

                        try
                        {
                            var job = new Job
                            {
                                id = Guid.NewGuid().ToString(),
                                expirationInSeconds = 60,
                                category = 0,
                                cores = 1
                            };

                            var scriptExecution = new ScriptExecution
                            {
                                name = "InteractiveScript",
                                script = luaScript,
                                arguments = null
                            };

                            var results = client.BatchJobEx(job, scriptExecution);

                            var formatted = FormatLuaValues(results);
                            string json = JsonSerializer.Serialize(formatted, new JsonSerializerOptions { WriteIndented = true });
                            Console.WriteLine(json);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"Error: {ex.Message}");
                        }

                        Console.WriteLine();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Fatal Error: {ex.Message}");
                if (ex.InnerException != null)
                {
                    Console.WriteLine($"Inner Exception: {ex.InnerException.Message}");
                }
            }
            finally
            {
                if (_renderingRCC != null)
                {
                    Console.WriteLine();
                    _renderingRCC.Dispose();
                }
            }
        }

        /// <summary>
        /// Automatically collect status reports from all active game servers
        /// </summary>
        private static async Task CollectReportsFromAllServersAsync(GameServerManager gameServerManager, string rccUrl, ReportCallbackManager callbackManager)
        {
            var servers = gameServerManager.GetAllGameServers().ToList();
            
            if (servers.Count == 0)
            {
                return;
            }
            
            var tasks = servers.Select(async server =>
            {
                try
                {
                    var reportData = await CollectSingleServerReportAsync(server.GameId, gameServerManager, rccUrl, callbackManager);
                    
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AutoCollect] Error collecting report from {server.GameId}: {ex.Message}");
                }
            });
            
            await Task.WhenAll(tasks);
            Console.WriteLine("[AutoCollect] Automatic status collection completed");
        }
        
        /// <summary>
        /// Collect status reports only from game servers running a specific place ID
        /// Optimized to avoid querying irrelevant RCC instances
        /// </summary>
        private static async Task<List<(string GameId, Dictionary<string, object> Data)>> CollectReportsForPlaceAsync(int placeId, GameServerManager gameServerManager, string rccUrl, ReportCallbackManager callbackManager)
        {
            var servers = gameServerManager.GetGameServersByPlaceId(placeId);
            var results = new List<(string GameId, Dictionary<string, object> Data)>();

            if (servers.Count == 0)
            {
                return results;
            }

            var tasks = servers.Select(async server =>
            {
                try
                {
                    var reportData = await CollectSingleServerReportAsync(server.GameId, gameServerManager, rccUrl, callbackManager);
                    if (reportData != null)
                    {
                        lock (results)
                        {
                            results.Add((server.GameId, reportData));
                        }
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[PlaceCollect] Error collecting report from {server.GameId} for place {placeId}: {ex.Message}");
                }
            });

            await Task.WhenAll(tasks);
            return results;
        }

        /// <summary>
        /// Collect status report from a single game server
        /// </summary>
        private static async Task<Dictionary<string, object>?> CollectSingleServerReportAsync(string gameId, GameServerManager gameServerManager, string rccUrl, ReportCallbackManager callbackManager)
        {
            try
            {
                var serverInfo = gameServerManager.GetGameServerInfo(gameId);
                if (serverInfo == null)
                {
                    return null;
                }

                string urlToUse = rccUrl;
                var dedicatedRccUrl = gameServerManager.GetGameServerRccUrl(gameId);
                if (!string.IsNullOrWhiteSpace(dedicatedRccUrl))
                {
                    urlToUse = dedicatedRccUrl;
                }

                var (year, forceJson) = _configuration != null
                    ? GetRccYearConfig(_configuration, "RCCService")
                    : (null, false);

                var serverYear = gameServerManager.GetGameServerRccYear(gameId);
                var effectiveYear = !string.IsNullOrWhiteSpace(serverYear) ? serverYear : year;

                var effectiveForceJson = _configuration != null
                    ? string.Equals(_configuration[$"RccConfigs:{effectiveYear}:ForceJson"], "true", StringComparison.OrdinalIgnoreCase)
                    : forceJson;

                // Skip JSON-only RCCs (they can't execute Lua monitoring scripts).
                // Use IsJsonPreferred instead of a hardcoded year range so Lua-capable
                // RCCs in years 2018-2022 still receive the CollectGameServerStatus script.

                try
                {
                    using var healthClient = new RCCClient(urlToUse, effectiveYear, effectiveForceJson);
                    healthClient.GetVersion();

                    if (healthClient.IsJsonPreferred(effectiveForceJson))
                    {
                        Console.WriteLine($"[AutoCollect] Skipping Lua script collection for JSON-only RCC at {urlToUse}");
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[RCC Health] RCC unreachable for game server {gameId} at {urlToUse}: {ex.Message}");
                    gameServerManager.RecordFailedReport(gameId);
                    return null;
                }

                var (token, completionTask) = callbackManager.CreateCallback(gameId);
                var scriptsRoot = Path.Combine(Directory.GetCurrentDirectory(), "Scripts");
                var provider = new FileScriptProvider(scriptsRoot, effectiveYear);
                var renderer = new ScriptRenderer();

                if (!provider.TryGetScript("CollectGameServerStatus", out var template))
                {
                    callbackManager.CancelCallback(token, "Script not found");
                    return null;
                }

                var parameters = new Dictionary<string, string>
                {
                    ["reportType"] = "ping",
                    ["callbackToken"] = token,
                    ["arbiterUrl"] = "http://freblx.com"
                };

                var renderedScript = renderer.Render(template, parameters);
                using var client = new RCCClient(urlToUse, effectiveYear, effectiveForceJson);
                var script = new ScriptExecution
                {
                    name = "CollectGameServerStatus",
                    script = renderedScript,
                    arguments = null
                };
                
                _ = Task.Run(async () =>
                {
                    // sometimes RCC doesn't receive the script
                    const int maxRetries = 3;
                    for (int attempt = 1; attempt <= maxRetries; attempt++)
                    {
                        try
                        {
                            var results = client.ExecuteEx(gameId, script);
                            
                            if (results != null && results.Length > 0)
                            {
                                return;
                            }
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[AutoCollect] ExecuteEx attempt {attempt} failed for {gameId}: {ex.Message}");
                            if (attempt == maxRetries)
                            {
                                Console.WriteLine($"[AutoCollect] All {maxRetries} attempts failed for {gameId}, script did not execute RCC-side");
                            }
                            else
                            {
                                await Task.Delay(500 * attempt);
                            }
                        }
                    }
                });
                
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(5));
                var completedTask = await Task.WhenAny(completionTask, timeoutTask);
                
                if (completedTask == timeoutTask)
                {
                    callbackManager.CancelCallback(token, "Timeout");
                    return null;
                }
                
                var statusData = await completionTask;
                gameServerManager.UpdateGameServerStatus(gameId, statusData);
                
                return statusData;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AutoCollect] Error collecting report from {gameId}: {ex.Message}");
                return null;
            }
        }

        private static async Task<IResult> HandleRefresh(Guid gameId, long clientCount, double gameTime)
        {
            var gameServerManager = _gameServerManager;
            if (gameServerManager == null)
                return Results.Problem("GameServerManager not initialized");

            try
            {
                // Pekora kill logic: if no players AND gameTime > 50 seconds, shut down
                var serverInfo = gameServerManager.GetGameServerInfo(gameId.ToString());
                if (serverInfo == null)
                {
                    return Results.NotFound(new { error = "Game server not found" });
                }

                gameServerManager.UpdateServerActivity(gameId.ToString());
                gameServerManager.UpdatePlayerCount(gameId.ToString(), (int)clientCount);

                if (clientCount == 0 && gameTime > 50)
                {
                    Console.WriteLine($"[Refresh] Zero players after {gameTime}s, shutting down server {gameId}");
                    gameServerManager.KillZeroPlayerServer(gameId.ToString());
                    return Results.Ok(new { shutdown = true, reason = "zero_players_timeout" });
                }

                return Results.Ok(new { shutdown = false, serverId = gameId });
            }
            catch (Exception ex)
            {
                return Results.Problem(ex.Message);
            }
        }

        private static void StartHttpServer(string rccUrl)
        {
            var builder = WebApplication.CreateBuilder();
            var urls = builder.Configuration["HttpServer:Urls"];
            if (!string.IsNullOrWhiteSpace(urls))
            {
                builder.WebHost.UseUrls(urls);
            }
            
            builder.Services.AddHostedService<RCCCleanupService>();
            builder.Services.AddRequestDecompression();
            
            var app = builder.Build();
            app.UseRequestDecompression();

            var scriptsRoot = Path.Combine(Directory.GetCurrentDirectory(), "Scripts");
            var jsonRoot = Path.Combine(Directory.GetCurrentDirectory(), "Json");
            var (renderingYear, renderingForceJson) = GetRccYearConfig(builder.Configuration, "Rendering");
            var provider = new FileScriptProvider(scriptsRoot, renderingYear);
            var renderer = new ScriptRenderer();
            _renderMgr = new RenderingRccManager(builder.Configuration);
            var callbackManager = new ReportCallbackManager();

            // Same health contract as the web services: GET /health answers "Healthy" as plain
            // text, GET /health/json answers with details for the control panel.
            app.MapGet("/health", () => Results.Text("Healthy", "text/plain"));

            app.MapGet("/health/json", () =>
            {
                var asm = Assembly.GetExecutingAssembly();
                var name = asm.GetName();
                return Results.Ok(new
                {
                    ok = true,
                    status = "Healthy",
                    arbiter = new
                    {
                        name = name.Name,
                        version = name.Version != null ? name.Version.ToString() : "unknown"
                    },
                    rcc = new
                    {
                        url = rccUrl
                    }
                });
            });

            app.MapGet("/version", () =>
            {
                var asm = Assembly.GetExecutingAssembly();
                var name = asm.GetName();
                var arbiterVersion = name.Version != null ? name.Version.ToString() : "unknown";

                string currentRccUrl = rccUrl;
                string? rccVersion = null;
                int? rccEnvironmentCount = null;
                string? rccError = null;

                bool TryFetchStatus(string url)
                {
                    try
                    {
                        using var client = new RCCClient(url);
                        var status = client.GetStatus();
                        rccVersion = status.version;
                        rccEnvironmentCount = status.environmentCount;
                        rccError = null;
                        return true;
                    }
                    catch (Exception ex)
                    {
                        rccError = ex.Message;
                        return false;
                    }
                }

                if (!TryFetchStatus(currentRccUrl))
                {
                    try
                    {
                        if (_configuration != null)
                        {
                            if (_renderingRCC == null)
                            {
                                _renderingRCC = new RCCProcessManager(_configuration, "Rendering");
                                _renderingRCC.Start();
                                _renderingRCC.EnableAutoRestart();
                            }

                            currentRccUrl = _renderingRCC.ServiceUrl;
                            TryFetchStatus(currentRccUrl);
                        }
                    }
                    catch (Exception ex)
                    {
                        rccError = ex.Message;
                    }
                }

                var payload = new
                {
                    arbiter = new
                    {
                        name = name.Name,
                        version = arbiterVersion
                    },
                    rcc = new
                    {
                        url = currentRccUrl,
                        version = rccVersion,
                        environmentCount = rccEnvironmentCount,
                        error = rccError
                    }
                };

                return Results.Ok(payload);
            });

            app.MapGet("/status", async () =>
            {
                bool rccReachable = false;
                string? rccError = null;

                try
                {
                    if (Uri.TryCreate(rccUrl, UriKind.Absolute, out var uri))
                    {
                        var host = uri.Host;
                        var port = uri.Port;
                        using var client = new TcpClient();
                        var connectTask = client.ConnectAsync(host, port);
                        var timeoutTask = Task.Delay(1000);
                        var completed = await Task.WhenAny(connectTask, timeoutTask);
                        if (completed == connectTask && client.Connected)
                        {
                            rccReachable = true;
                        }
                        else if (!client.Connected)
                        {
                            rccError = "Timeout while connecting to RCC";
                        }
                    }
                    else
                    {
                        rccError = "Invalid RCC URL";
                    }
                }
                catch (Exception ex)
                {
                    rccError = ex.Message;
                }

                var status = new
                {
                    ok = true,
                    rcc = new
                    {
                        url = rccUrl,
                        reachable = rccReachable,
                        error = rccError
                    }
                };

                return Results.Ok(status);
            });

            app.MapGet("/rcc/years", () =>
            {
                var baseDir = Directory.GetCurrentDirectory();
                var rccDir = Path.Combine(baseDir, "RCC");
                var years = new List<string>();

                if (Directory.Exists(rccDir))
                {
                    years = Directory.GetDirectories(rccDir)
                        .Select(Path.GetFileName)
                        .Where(name => !string.IsNullOrEmpty(name))
                        .OrderBy(name => name)
                        .ToList()!;
                }

                return Results.Ok(years);
            });

            foreach (var kv in Functions.Registry)
            {
                var name = kv.Key;
                var fn = kv.Value;
                var route = "/" + name;

                app.MapPost(route, async (HttpRequest req) =>
                {
                    try
                    {
                        string urlToUse = rccUrl;
                        IDisposable? lease = null;
                        if (_renderMgr != null)
                        {
                            var acquired = _renderMgr.AcquireIfTriggered(name);
                            if (acquired.HasValue)
                            {
                                urlToUse = acquired.Value.url;
                                lease = acquired.Value.lease;
                            }
                        }
                        using (lease)
                        {
                            var parameters = await Functions.ExtractParametersAsync(req, fn);
                            var results = Functions.Run(urlToUse, provider, renderer, fn, parameters, renderingYear, renderingForceJson);
                            var formatted = FormatLuaValues(results);
                            return Results.Json(formatted);
                        }
                    }
                    catch (Exception ex)
                    {
                        return Results.Problem(ex.Message);
                    }
                });

                app.MapGet(route, async (HttpRequest req) =>
                {
                    try
                    {
                        string urlToUse = rccUrl;
                        IDisposable? lease = null;
                        if (_renderMgr != null)
                        {
                            var acquired = _renderMgr.AcquireIfTriggered(name);
                            if (acquired.HasValue)
                            {
                                urlToUse = acquired.Value.url;
                                lease = acquired.Value.lease;
                            }
                        }
                        using (lease)
                        {
                            var parameters = await Functions.ExtractParametersAsync(req, fn);
                            var results = Functions.Run(urlToUse, provider, renderer, fn, parameters, renderingYear, renderingForceJson);
                            var formatted = FormatLuaValues(results);
                            return Results.Json(formatted);
                        }
                    }
                    catch (Exception ex)
                    {
                        return Results.Problem(ex.Message);
                    }
                });
            }

            app.MapMethods("/run/{name}", new[] { "GET", "POST" }, async (HttpRequest req) =>
            {
                try
                {
                    var name = (string?)req.RouteValues["name"] ?? string.Empty;
                    if (!Functions.Registry.TryGetValue(name, out var fn))
                    {
                        return Results.NotFound(new { error = $"Function '{name}' not found" });
                    }

                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered(name);
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        var parameters = await Functions.ExtractParametersAsync(req, fn);
                        var results = Functions.Run(urlToUse, provider, renderer, fn, parameters, renderingYear, renderingForceJson);
                        var formatted = FormatLuaValues(results);
                        return Results.Json(formatted);
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            var endpointTypes = Assembly.GetExecutingAssembly()
                .GetTypes();
            foreach (var t in endpointTypes)
            {
                if (!typeof(ICompiledEndpoint).IsAssignableFrom(t) || t.IsInterface || t.IsAbstract)
                    continue;

                if (Activator.CreateInstance(t) is not ICompiledEndpoint endpoint)
                    continue;

                endpoint.SetConfiguration(builder.Configuration);

                var route = endpoint.Route.StartsWith("/") ? endpoint.Route : "/" + endpoint.Route;

                async Task<IResult> Handle(HttpRequest req)
                {
                    try
                    {
                        var mapped = endpoint.MapParameters(req);

                        string urlToUse = rccUrl;
                        IDisposable? lease = null;
                        if (_renderMgr != null)
                        {
                            var acquired = _renderMgr.AcquireIfTriggered(route);
                            if (acquired.HasValue)
                            {
                                urlToUse = acquired.Value.url;
                                lease = acquired.Value.lease;
                            }
                        }
                        using (lease)
                        {
                            const int maxAttempts = 3;
                            LuaValue[] results = Array.Empty<LuaValue>();
                            SocketException? lastConnectionException = null;

                            for (int attempt = 1; attempt <= maxAttempts; attempt++)
                            {
                                try
                                {
                                    using var client = new RCCClient(urlToUse, renderingYear, renderingForceJson);

                                    bool forceJson = renderingForceJson;
                                    if (req.Query.TryGetValue("ForceJson", out var fq) || req.Query.TryGetValue("forceJson", out fq))
                                    {
                                        var raw = fq.ToString();
                                        if (!string.IsNullOrWhiteSpace(raw))
                                        {
                                            forceJson = string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) ||
                                                        raw == "1";
                                        }
                                    }

                                    bool preferJson = client.IsJsonPreferred(forceJson);

                                    var runner = new ScriptRunner(client, renderer);

                                    if (preferJson)
                                    {
                                        var jsonPath = Path.Combine(jsonRoot, endpoint.ScriptName + ".json");
                                        if (!File.Exists(jsonPath))
                                        {
                                            if (!provider.TryGetScript(endpoint.ScriptName, out var luaTemplateFallback))
                                            {
                                                return Results.NotFound(new { error = $"Script '{endpoint.ScriptName}.lua' or JSON template '{endpoint.ScriptName}.json' not found" });
                                            }

                                            Console.WriteLine($"[JSON] '{endpoint.ScriptName}.json' not found in '{jsonRoot}', falling back to '{endpoint.ScriptName}.lua'");
                                            results = runner.RunScript(endpoint.ScriptName, luaTemplateFallback, mapped);
                                        }
                                        else
                                        {
                                            var jsonTemplate = File.ReadAllText(jsonPath, Encoding.UTF8);
                                            var renderedJson = renderer.Render(jsonTemplate, mapped, ScriptRenderer.RenderMode.Json);
                                            var scriptName = endpoint.ScriptName + "JsonPayload";
                                            results = runner.RunRawScript(scriptName, renderedJson ?? string.Empty);
                                        }
                                    }
                                    else
                                    {
                                        if (!provider.TryGetScript(endpoint.ScriptName, out var template))
                                        {
                                            return Results.NotFound(new { error = $"Script '{endpoint.ScriptName}.lua' not found" });
                                        }

                                        results = runner.RunScript(endpoint.ScriptName, template, mapped);
                                    }

                                    lastConnectionException = null;
                                    break;
                                }
                                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
                                {
                                    lastConnectionException = ex;
                                    if (attempt < maxAttempts)
                                    {
                                        await Task.Delay(500);
                                    }
                                }
                            }

                            if (lastConnectionException != null && (results == null || results.Length == 0))
                            {
                                throw lastConnectionException;
                            }

                            if (req.Query.TryGetValue("GiveImage", out var giveImg) &&
                                string.Equals(giveImg.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                            {
                                if (results != null && results.Length > 0 && results[0].type == LuaType.LUA_TSTRING)
                                {
                                    try
                                    {
                                        var base64 = results[0].value as string ?? string.Empty;
                                        var bytes = Convert.FromBase64String(base64);
                                        return Results.File(bytes, "image/png");
                                    }
                                    catch
                                    {
                                    }
                                }
                            }

                            var formatted = FormatLuaValues(results);
                            return Results.Json(formatted);
                        }
                    }
                    catch (Exception ex)
                    {
                        return Results.Problem(ex.Message);
                    }
                }

                app.MapGet(route, Handle);
                app.MapPost(route, Handle);
            }

            var gameServerManager = new GameServerManager(rccUrl, builder.Configuration);
            _gameServerManager = gameServerManager;
            var cloudEditRccManager = new CloudEditRccManager(builder.Configuration);
            var cloudEditManager = new CloudEditManager(rccUrl, builder.Configuration, cloudEditRccManager);
            _cloudEditManager = cloudEditManager;
            var reportCollectionTimer = new Timer(async _ => 
            {
                try
                {
                    await CollectReportsFromAllServersAsync(gameServerManager, rccUrl, callbackManager);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[AutoReportCollection] Error: {ex.Message}");
                }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));

            app.MapPost("/api/gameservers/start", async (StartGameServerRequest request) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-start");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        var port = request.Port;
                        if (port == 0)
                        {
                            port = RCCArbiter.Endpoints.StartGameServerEndpoint.GenerateAvailablePort();
                        }
                        
                        var gameId = await gameServerManager.StartGameServerAsync(
                            request.PlaceId, 
                            port, 
                            request.MaxPlayers, 
                            request.PrivateServerId ?? "", 
                            request.BaseUrl ?? "",
                            request.MaxInactive ?? 0,
                            request.Year,
                            request.UniverseId,
                            request.CreatorId
                        );
                        
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(3000);
                                var report = await CollectSingleServerReportAsync(gameId, gameServerManager, rccUrl, callbackManager);
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[InitialReport] Error collecting first report from {gameId}: {ex.Message}");
                            }
                        });
                        
                        return Results.Ok(new { gameId = gameId, status = "started", rccYear = gameServerManager.GetGameServerRccYear(gameId) });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/start", async (HttpRequest req) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-start");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        var placeId = int.TryParse(req.Query["placeId"], out var pid) ? pid : 15;
                        
                        int port;
                        if (int.TryParse(req.Query["port"], out var p))
                        {
                            port = p;
                        }
                        else
                        {
                            port = RCCArbiter.Endpoints.StartGameServerEndpoint.GenerateAvailablePort();
                        }
                        
                        var maxPlayers = int.TryParse(req.Query["maxPlayers"], out var mp) ? mp : 10;
                        var privateServerId = req.Query["privateServerId"].FirstOrDefault() ?? "";
                        var baseUrl = req.Query["baseUrl"].FirstOrDefault() ?? "http://freblx.com";
                        var maxInactive = int.TryParse(req.Query["maxInactive"], out var mi) ? mi : 0;
                        var rccYear = req.Query["year"].FirstOrDefault();
                        var universeId = long.TryParse(req.Query["universeId"], out var ui) ? (long?)ui : null;
                        var creatorId = long.TryParse(req.Query["creatorId"], out var ci) ? (long?)ci : null;

                        var gameId = await gameServerManager.StartGameServerAsync(
                            placeId, 
                            port, 
                            maxPlayers, 
                            privateServerId, 
                            baseUrl,
                            maxInactive,
                            rccYear,
                            universeId,
                            creatorId
                        );
                        
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Task.Delay(3000);
                                Console.WriteLine($"[InitialReport] Collecting first report from new server {gameId}");
                                var report = await CollectSingleServerReportAsync(gameId, gameServerManager, rccUrl, callbackManager);
                                if (report != null)
                                {
                                    Console.WriteLine($"[InitialReport] First report collected for {gameId}: {report.GetValueOrDefault("playerCount", 0)} players");
                                }
                            }
                            catch (Exception ex)
                            {
                                Console.WriteLine($"[InitialReport] Error collecting first report from {gameId}: {ex.Message}");
                            }
                        });
                        
                        return Results.Ok(new { gameId = gameId, status = "started", rccYear = gameServerManager.GetGameServerRccYear(gameId) });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/start-cloudedit", async (HttpRequest req) =>
            {
                try
                {
                    var placeId = int.TryParse(req.Query["placeId"], out var pid) ? pid : 15;
                    var port = StartGameServerEndpoint.GenerateAvailablePort();
                    var maxPlayers = int.TryParse(req.Query["maxPlayers"], out var mp) ? mp : 10;
                    var baseUrl = req.Query["baseUrl"].FirstOrDefault() ?? "http://freblx.com";
                    var universeId = int.TryParse(req.Query["universeId"], out var uid) ? uid : 0;

                    var gameId = await cloudEditManager.StartCloudEditServerAsync(
                        placeId,
                        port,
                        maxPlayers,
                        baseUrl,
                        universeId
                    );

                    return Results.Ok(new { gameId = gameId, port = port, status = "started" });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/cloudedit/sessions", (HttpRequest req) =>
            {
                try
                {
                    var universeId = int.TryParse(req.Query["universeId"], out var uid) ? uid : 0;

                    if (universeId <= 0)
                    {
                        return Results.BadRequest(new { error = "universeId is required" });
                    }

                    var sessions = cloudEditManager.GetSessionsByUniverseId(universeId);
                    var editors = new List<object>();

                    foreach (var session in sessions)
                    {
                        foreach (var editorUserId in session.Editors)
                        {
                            editors.Add(new
                            {
                                userId = editorUserId,
                                gameId = session.GameId,
                                placeId = session.PlaceId,
                                startTime = session.StartTime
                            });
                        }
                    }

                    return Results.Ok(new
                    {
                        universeId = universeId,
                        totalEditors = editors.Count,
                        editors = editors
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/{gameId}/status", async (string gameId) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-status");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        var status = await gameServerManager.GetGameServerStatusAsync(gameId, urlToUse);
                        var serverInfo = gameServerManager.GetGameServerInfo(gameId);
                        
                        var response = new
                        {
                            gameId = status.GameId,
                            placeId = status.PlaceId,
                            port = status.Port,
                            maxPlayers = status.MaxPlayers,
                            playerCount = status.PlayerCount,
                            status = status.Status,
                            startTime = status.StartTime,
                            expiration = status.Expiration,
                            baseUrl = status.BaseUrl,
                            privateServerId = status.PrivateServerId,
                            lastActivityTime = status.LastActivityTime,
                            inactivityTimeout = serverInfo?.InactivityTimeout ?? TimeSpan.MaxValue,
                            autoKillEnabled = serverInfo?.AutoKillEnabled ?? false,
                            lastStatus = status.LastStatus
                        };
                        
                        return Results.Ok(response);
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapDelete("/api/gameservers/{gameId}", (string gameId) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-stop");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        gameServerManager.StopGameServer(gameId);
                        return Results.Ok(new { gameId = gameId, status = "stopped" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapPost("/api/gameservers/trigger-inactivity-check", () =>
            {
                try
                {
                    gameServerManager.TriggerInactivityCheck();
                    return Results.Ok(new { message = "Inactivity check triggered" });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/by-place/{placeId}", (int placeId) =>
            {
                try
                {
                    var servers = gameServerManager.GetAllGameServers()
                        .Where(s => s.PlaceId == placeId)
                        .Select(s => new
                        {
                            gameId = s.GameId,
                            port = s.Port,
                            playerCount = s.PlayerCount,
                            authenticatedPlayerCount = s.AuthenticatedPlayerCount,
                            guestPlayerCount = s.GuestPlayerCount,
                            status = s.Status,
                            startTime = s.StartTime,
                            maxPlayers = s.MaxPlayers,
                            baseUrl = s.BaseUrl,
                            rccYear = s.RccYear,
                            privateServerId = s.PrivateServerId,
                            players = s.AuthenticatedPlayers.Select(p => new
                            {
                                userId = p.UserId,
                                name = p.Name,
                                displayName = p.DisplayName,
                                joinTime = p.JoinTime
                            }).ToList(),
                            connectionUrl = $"roblox://localhost:{s.Port}?gameId={s.GameId}&placeId={placeId}"
                        })
                        .OrderByDescending(s => s.startTime)
                        .ToList();

                    return Results.Ok(new
                    {
                        placeId = placeId,
                        serverCount = servers.Count,
                        servers = servers
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/by-gameids", (string ids) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(ids))
                        return Results.Ok(new { servers = Array.Empty<object>() });

                    var gameIdArray = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    var servers = new List<object>();

                    foreach (var gameId in gameIdArray)
                    {
                        var info = gameServerManager.GetGameServerInfo(gameId);
                        if (info == null || info.Status == "stopped" || info.Status == "expired")
                            continue;

                        var players = info.AuthenticatedPlayers.Select(p => new
                        {
                            userId = p.UserId,
                            name = p.Name,
                            displayName = p.DisplayName,
                            joinTime = p.JoinTime
                        }).ToList();

                        servers.Add(new
                        {
                            gameId = info.GameId,
                            placeId = info.PlaceId,
                            port = info.Port,
                            playerCount = info.PlayerCount,
                            authenticatedPlayerCount = info.AuthenticatedPlayerCount,
                            guestPlayerCount = info.GuestPlayerCount,
                            maxPlayers = info.MaxPlayers,
                            status = info.Status,
                            startTime = info.StartTime,
                            expiration = info.Expiration,
                            baseUrl = info.BaseUrl,
                            rccYear = info.RccYear,
                            privateServerId = info.PrivateServerId,
                            players = players,
                            connectionUrl = $"roblox://localhost:{info.Port}?gameId={info.GameId}&placeId={info.PlaceId}"
                        });
                    }

                    return Results.Ok(new
                    {
                        serverCount = servers.Count,
                        servers = servers
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/by-private-server/{privateServerId}", (string privateServerId) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(privateServerId))
                        return Results.NotFound(new { error = "privateServerId is required" });

                    var server = gameServerManager.GetAllGameServers()
                        .Where(s => s.PrivateServerId == privateServerId && s.Status != "stopped" && s.Status != "expired")
                        .OrderByDescending(s => s.StartTime)
                        .FirstOrDefault();

                    if (server == null)
                        return Results.NotFound(new { error = $"No active server found for private server {privateServerId}" });

                    return Results.Ok(new
                    {
                        gameId = server.GameId,
                        placeId = server.PlaceId,
                        port = server.Port,
                        playerCount = server.PlayerCount,
                        authenticatedPlayerCount = server.AuthenticatedPlayerCount,
                        guestPlayerCount = server.GuestPlayerCount,
                        maxPlayers = server.MaxPlayers,
                        status = server.Status,
                        startTime = server.StartTime,
                        expiration = server.Expiration,
                        baseUrl = server.BaseUrl,
                        privateServerId = server.PrivateServerId,
                        players = server.AuthenticatedPlayers.Select(p => new
                        {
                            userId = p.UserId,
                            name = p.Name,
                            displayName = p.DisplayName,
                            joinTime = p.JoinTime
                        }).ToList(),
                        connectionUrl = $"roblox://localhost:{server.Port}?gameId={server.GameId}&placeId={server.PlaceId}"
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/best-server/{placeId}", (int placeId) =>
            {
                try
                {
                    var bestServer = gameServerManager.GetAllGameServers()
                        .Where(s => s.PlaceId == placeId && s.Status == "running")
                        .OrderBy(s => s.PlayerCount)
                        .ThenByDescending(s => s.StartTime)
                        .FirstOrDefault();

                    if (bestServer == null)
                    {
                        return Results.NotFound(new { error = $"No active servers found for place {placeId}" });
                    }

                    return Results.Ok(new
                    {
                        gameId = bestServer.GameId,
                        port = bestServer.Port,
                        playerCount = bestServer.PlayerCount,
                        maxPlayers = bestServer.MaxPlayers,
                        status = bestServer.Status,
                        startTime = bestServer.StartTime,
                        baseUrl = bestServer.BaseUrl,
                        connectionUrl = $"roblox://localhost:{bestServer.Port}?gameId={bestServer.GameId}&placeId={placeId}",
                        reason = bestServer.PlayerCount == 0 ? "Empty server available" :
                                bestServer.PlayerCount < bestServer.MaxPlayers / 2 ? "Low population server" : "Best available server"
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            /// <summary>
            /// Get player count and list of authenticated players for a specific place ID
            /// Aggregates data from all running game servers for this place
            /// </summary>
            app.MapGet("/api/gameservers/players/{placeId}", async (int placeId, bool live = false) =>
            {
                try
                {
                    if (live)
                    {
                        var freshReports = await CollectReportsForPlaceAsync(placeId, gameServerManager, rccUrl, callbackManager);
                        int totalAuthCount = 0;
                        int totalGuestCount = 0;
                        var allPlayers = new List<object>();

                        foreach (var (gameId, data) in freshReports)
                        {
                            if (data.TryGetValue("players", out var playersObj) && playersObj is Dictionary<string, object> playersDict)
                            {
                                if (playersDict.TryGetValue("count", out var countObj))
                                {
                                    totalAuthCount += Convert.ToInt32(countObj);
                                }
                                if (playersDict.TryGetValue("list", out var listObj) && listObj is List<Dictionary<string, object>> playerList)
                                {
                                    foreach (var p in playerList)
                                    {
                                        allPlayers.Add(new
                                        {
                                            userId = p.TryGetValue("UserId", out var uid) ? uid : 0,
                                            name = p.TryGetValue("Name", out var name) ? name : "",
                                            ping = p.TryGetValue("Ping", out var ping) ? ping : 0,
                                            characterLoaded = p.TryGetValue("CharacterAdded", out var charAdded) ? charAdded : false
                                        });
                                    }
                                }
                            }
                        }

                        return Results.Ok(new
                        {
                            placeId = placeId,
                            totalPlayerCount = totalAuthCount + totalGuestCount,
                            authenticatedPlayerCount = totalAuthCount,
                            guestPlayerCount = totalGuestCount,
                            serverCount = freshReports.Count,
                            live = true,
                            players = allPlayers
                        });
                    }

                    var (authenticatedCount, guestCount, totalCount, players) = gameServerManager.GetPlayerCountByPlaceId(placeId);
                    var servers = gameServerManager.GetGameServersByPlaceId(placeId);

                    return Results.Ok(new
                    {
                        placeId = placeId,
                        totalPlayerCount = totalCount,
                        authenticatedPlayerCount = authenticatedCount,
                        guestPlayerCount = guestCount,
                        serverCount = servers.Count,
                        live = false,
                        servers = servers.Select(s => new
                        {
                            gameId = s.GameId,
                            playerCount = s.PlayerCount,
                            authenticatedCount = s.AuthenticatedPlayerCount,
                            guestCount = s.GuestPlayerCount,
                            status = s.Status
                        }),
                        players = players.Select(p => new
                        {
                            userId = p.UserId,
                            name = p.Name,
                            displayName = p.DisplayName,
                            ping = p.Ping,
                            joinTime = p.JoinTime,
                            characterLoaded = p.CharacterLoaded
                        })
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/{gameId}/stop", (string gameId) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-stop");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        gameServerManager.StopGameServer(gameId);
                        return Results.Ok(new { gameId = gameId, status = "stopped" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/{gameId}/kill", (string gameId) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-stop");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        gameServerManager.StopGameServer(gameId, keepRccAlive: false);
                        return Results.Ok(new { gameId = gameId, status = "killed" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapPost("/api/gameservers/{gameId}/renew", async (string gameId, RenewLeaseRequest request) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-renew");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        await gameServerManager.RenewGameServerLeaseAsync(gameId, request.AdditionalSeconds);
                        return Results.Ok(new { gameId = gameId, status = "renewed" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/{gameId}/renew", async (string gameId, HttpRequest req) =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-renew");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        var additionalSeconds = int.TryParse(req.Query["additionalSeconds"], out var seconds) ? seconds : 3600;
                        await gameServerManager.RenewGameServerLeaseAsync(gameId, additionalSeconds);
                        return Results.Ok(new { gameId = gameId, status = "renewed", additionalSeconds = additionalSeconds });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers", async () =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-list");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        await CollectReportsFromAllServersAsync(gameServerManager, rccUrl, callbackManager);
                        
                        var servers = gameServerManager.GetAllGameServers();
                        return Results.Ok(servers);
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapPost("/api/gameservers/cleanup", () =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-cleanup");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        gameServerManager.CleanupExpiredServers();
                        return Results.Ok(new { status = "cleanup_completed" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapPost("/api/gameservers/{gameId}/playercount", (string gameId, PlayerCountRequest request) =>
            {
                try
                {
                    gameServerManager.UpdatePlayerCount(gameId, request.PlayerCount);
                    return Results.Ok(new { gameId = gameId, playerCount = request.PlayerCount, updated = true });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            app.MapGet("/api/gameservers/cleanup", () =>
            {
                try
                {
                    string urlToUse = rccUrl;
                    IDisposable? lease = null;
                    if (_renderMgr != null)
                    {
                        var acquired = _renderMgr.AcquireIfTriggered("gameserver-cleanup");
                        if (acquired.HasValue)
                        {
                            urlToUse = acquired.Value.url;
                            lease = acquired.Value.lease;
                        }
                    }
                    using (lease)
                    {
                        gameServerManager.CleanupExpiredServers();
                        return Results.Ok(new { status = "cleanup_completed" });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            async Task<IResult> HandleReportRequest(HttpRequest req)
            {
                try
                {
                    var gameId = req.Query["gameId"].FirstOrDefault() ?? "";
                    var placeId = int.TryParse(req.Query["placeId"], out var pid) ? pid : 0;
                    var reportType = req.Query["type"].FirstOrDefault() ?? "full";
                    
                    if (string.IsNullOrWhiteSpace(gameId))
                    {
                        return Results.BadRequest(new { error = "gameId is required" });
                    }
                    
                    var serverInfo = gameServerManager.GetGameServerInfo(gameId);
                    if (serverInfo == null)
                    {
                        return Results.NotFound(new { error = $"Game server {gameId} not found" });
                    }
                    
                    string urlToUse = rccUrl;

                    if (!string.IsNullOrWhiteSpace(serverInfo.BaseUrl))
                    {
                        var dedicatedRccUrl = gameServerManager.GetGameServerRccUrl(gameId);
                        if (!string.IsNullOrWhiteSpace(dedicatedRccUrl))
                        {
                            urlToUse = dedicatedRccUrl;
                        }
                    }
                    
                    var (token, completionTask) = callbackManager.CreateCallback(gameId);
                    var scriptsRoot = Path.Combine(Directory.GetCurrentDirectory(), "Scripts");
                    var (year, forceJson) = _configuration != null
                        ? GetRccYearConfig(_configuration, "Rendering")
                        : (null, false);

                    // Don't send the monitoring script to older RCC years (2018-2022)
                    if (!string.IsNullOrWhiteSpace(year) && int.TryParse(year, out var rccYearInt2) && rccYearInt2 >= 2018 && rccYearInt2 <= 2022)
                    {
                        callbackManager.CancelCallback(token, "RCC year blocked");
                        return Results.NotFound(new { error = "RCC year blocked" });
                    }

                    var provider = new FileScriptProvider(scriptsRoot, year);
                    var renderer = new ScriptRenderer();

                    if (!provider.TryGetScript("CollectGameServerStatus", out var template))
                    {
                        callbackManager.CancelCallback(token, "Script not found");
                        return Results.NotFound(new { error = "Status collection script not found" });
                    }

                    var parameters = new Dictionary<string, string>
                    {
                        ["reportType"] = reportType,
                        ["callbackToken"] = token,
                        ["arbiterUrl"] = "http://freblx.com"
                    };

                    var renderedScript = renderer.Render(template, parameters);
                    using var client = new RCCClient(urlToUse, year, forceJson);
                    var script = new ScriptExecution
                    {
                        name = "CollectGameServerStatus",
                        script = renderedScript,
                        arguments = null
                    };
                    
                    _ = Task.Run(async () =>
                    {
                        const int maxRetries = 3;
                        for (int attempt = 1; attempt <= maxRetries; attempt++)
                        {
                            try
                            {
                                var results = client.ExecuteEx(gameId, script);

                                if (results != null && results.Length > 0 && results[0].type != LuaType.LUA_TNIL)
                                {
                                    return; // Success, exit retry loop
                                }
                            }
                            catch (Exception ex)
                            {
                                if (attempt == maxRetries)
                                {
                                    Console.WriteLine($"[Report] All {maxRetries} attempts failed for {gameId}, script did NOT execute RCC-side");
                                }
                                else
                                {
                                    await Task.Delay(500 * attempt);
                                }
                            }
                        }
                    });
                    
                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(10));
                    var completedTask = await Task.WhenAny(completionTask, timeoutTask);
                    
                    if (completedTask == timeoutTask)
                    {
                        callbackManager.CancelCallback(token, "Timeout waiting for callback");
                        
                        var cachedServerInfo = gameServerManager.GetGameServerInfo(gameId);
                        if (cachedServerInfo != null && cachedServerInfo.HasReceivedReport)
                        {
                            return Results.Ok(new 
                            { 
                                gameId = gameId, 
                                reportType = reportType,
                                collected = true,
                                source = "cached",
                                playerCount = cachedServerInfo.PlayerCount,
                                warning = "Callback timeout, using cached data"
                            });
                        }
                        
                        return Results.Ok(new 
                        { 
                            gameId = gameId, 
                            reportType = reportType,
                            collected = false,
                            error = "Timeout waiting for game server report callback",
                            token = token.Substring(0, 8) + "..."
                        });
                    }
                    

                    try
                    {
                        var statusData = await completionTask;
                        gameServerManager.UpdateGameServerStatus(gameId, statusData);
                        int playerCount = 0;
                        if (statusData.TryGetValue("players", out var playersObj) && playersObj is Dictionary<string, object> players)
                        {
                            if (players.TryGetValue("total", out var totalObj))
                            {
                                if (totalObj is double total)
                                {
                                    playerCount = (int)total;
                                }
                                else if (totalObj is long totalLong)
                                {
                                    playerCount = (int)totalLong;
                                }
                                else if (int.TryParse(totalObj?.ToString(), out var parsedInt))
                                {
                                    playerCount = parsedInt;
                                }
                            }
                        }
                        
                        return Results.Ok(new 
                        { 
                            gameId = gameId, 
                            reportType = reportType,
                            collected = true,
                            source = "callback",
                            playerCount = playerCount,
                            data = statusData
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        return Results.Ok(new 
                        { 
                            gameId = gameId, 
                            reportType = reportType,
                            collected = false,
                            error = "Callback was cancelled"
                        });
                    }
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            }
            
            app.MapGet("/api/gameservers/report", HandleReportRequest);
            app.MapPost("/api/gameservers/report", HandleReportRequest);

            // RCC's built-in game-instance heartbeat (v2/CreateOrUpdate). The Website controller
            // forwards it here so the Arbiter can track live server state for builds that don't run
            // the CollectGameServerStatus monitoring script.
            IResult HandleInstanceHeartbeat(HttpRequest req)
            {
                try
                {
                    var gameId = req.Query["gameId"].FirstOrDefault() ?? "";
                    if (string.IsNullOrWhiteSpace(gameId))
                        return Results.BadRequest(new { error = "gameId is required" });

                    var placeId = int.TryParse(req.Query["placeId"], out var pid) ? pid : 0;
                    var clientCount = int.TryParse(req.Query["clientCount"], out var cc) ? cc : 0;
                    var maxPlayers = int.TryParse(req.Query["gameCapacity"], out var gc) ? gc : 0;
                    if (maxPlayers <= 0)
                        maxPlayers = int.TryParse(req.Query["preferredPlayerCapacity"], out var ppc) ? ppc : 0;

                    double ReadDouble(string name)
                    {
                        var raw = req.Query[name].FirstOrDefault();
                        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                    }

                    long ReadLong(string name)
                    {
                        var raw = req.Query[name].FirstOrDefault();
                        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                    }

                    var serverInfo = gameServerManager.GetGameServerInfo(gameId);
                    if (serverInfo == null)
                    {
                        // Unknown/stale job: acknowledge so RCC does not treat monitoring as failed.
                        return Results.Ok(new { received = true, tracked = false });
                    }

                    var fps = ReadDouble("fps");
                    var ping = ReadDouble("ping");

                    var statusData = new Dictionary<string, object>
                    {
                        ["gameId"] = gameId,
                        ["placeId"] = placeId,
                        ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        ["isAlive"] = true,
                        ["source"] = "rcc-heartbeat",
                        ["eventSource"] = req.Query["eventSource"].FirstOrDefault() ?? "",
                        ["fps"] = fps,
                        ["ping"] = ping,
                        ["heartbeatRate"] = ReadDouble("heartbeatRate"),
                        ["cpuUsage"] = ReadDouble("cpuUsage"),
                        ["usedMemoryBytes"] = ReadLong("usedMemoryBytes"),
                        ["seqNum"] = ReadLong("seqNum"),
                        ["rccVersion"] = req.Query["rccVersion"].FirstOrDefault() ?? "",
                        ["players"] = new Dictionary<string, object>
                        {
                            ["total"] = clientCount,
                            ["authenticatedCount"] = clientCount,
                            ["guestCount"] = 0,
                            ["maxPlayers"] = maxPlayers
                        }
                    };

                    gameServerManager.RecordHeartbeat(gameId, statusData, clientCount);
                    Console.WriteLine($"[Heartbeat] {gameId} place={placeId} players={clientCount}/{maxPlayers} fps={fps:0.0}");

                    return Results.Ok(new { received = true, tracked = true });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Heartbeat] Error: {ex.Message}");
                    return Results.Ok(new { received = false, error = ex.Message });
                }
            }

            app.MapGet("/api/gameservers/heartbeat", HandleInstanceHeartbeat);
            app.MapPost("/api/gameservers/heartbeat", HandleInstanceHeartbeat);
            app.MapPost("/gs/callback", async (HttpRequest req) =>
            {
                try
                {
                    var form = await req.ReadFormAsync();
                    
                    if (!form.TryGetValue("CallbackToken", out var tokenValue) || 
                        string.IsNullOrWhiteSpace(tokenValue))
                    {
                        return Results.BadRequest(new { error = "CallbackToken is required" });
                    }
                    
                    var token = tokenValue.ToString();
                    
                    if (!form.TryGetValue("ServerId", out var serverIdValue) || 
                        string.IsNullOrWhiteSpace(serverIdValue))
                    {
                        return Results.BadRequest(new { error = "serverId is required" });
                    }
                    
                    var serverId = serverIdValue.ToString();
                    var placeId = int.TryParse(form["PlaceId"], out var pid) ? pid : 0;
                    var playerCount = int.TryParse(form["PlayerCount"], out var pc) ? pc : 0;
                    var authenticatedCount = int.TryParse(form["AuthenticatedCount"], out var ac) ? ac : 0;
                    var guestCount = int.TryParse(form["GuestCount"], out var gc) ? gc : 0;
                    var fps = double.TryParse(form["FPS"], out var f) ? f : 0;
                    var memory = int.TryParse(form["Memory"], out var m) ? m : 0;
                    var ping = double.TryParse(form["Ping"], out var p) ? p : 0;
                    var timestamp = double.TryParse(form["Timestamp"], out var t) ? t : 0;
                    
                    var authenticatedPlayersList = new List<object>();
                    var guestPlayersList = new List<object>();
                    
                    var authPlayersJson = form["AuthenticatedPlayers"].ToString();
                    if (!string.IsNullOrWhiteSpace(authPlayersJson))
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(authPlayersJson);
                            if (parsed != null)
                            {
                                foreach (var entry in parsed)
                                {
                                    var pi = new GameServerManager.PlayerInfo
                                    {
                                        Name = entry.TryGetValue("Name", out var na) ? na?.ToString() ?? "" : "",
                                        UserId = entry.TryGetValue("UserId", out var uid) ? Convert.ToInt64(uid) : 0,
                                        DisplayName = entry.TryGetValue("DisplayName", out var dn) ? dn?.ToString() ?? "" : "",
                                        CharacterLoaded = entry.TryGetValue("CharacterLoaded", out var cl) && Convert.ToBoolean(cl),
                                        Ping = entry.TryGetValue("Ping", out var pg) ? Convert.ToDouble(pg) : 0,
                                        JoinTime = DateTime.UtcNow
                                    };
                                    authenticatedPlayersList.Add(pi);
                                }
                            }
                        }
                        catch { }
                    }
                    
                    var guestPlayersJson = form["GuestPlayers"].ToString();
                    if (!string.IsNullOrWhiteSpace(guestPlayersJson))
                    {
                        try
                        {
                            var parsed = JsonSerializer.Deserialize<List<Dictionary<string, object>>>(guestPlayersJson);
                            if (parsed != null)
                            {
                                foreach (var entry in parsed)
                                {
                                    var pi = new GameServerManager.PlayerInfo
                                    {
                                        Name = entry.TryGetValue("Name", out var na) ? na?.ToString() ?? "" : "",
                                        UserId = entry.TryGetValue("UserId", out var uid) ? Convert.ToInt64(uid) : 0,
                                        DisplayName = entry.TryGetValue("DisplayName", out var dn) ? dn?.ToString() ?? "" : "",
                                        CharacterLoaded = entry.TryGetValue("CharacterLoaded", out var cl) && Convert.ToBoolean(cl),
                                        Ping = entry.TryGetValue("Ping", out var pg) ? Convert.ToDouble(pg) : 0,
                                        JoinTime = DateTime.UtcNow
                                    };
                                    guestPlayersList.Add(pi);
                                }
                            }
                        }
                        catch { }
                    }
                    
                    var statusData = new Dictionary<string, object>
                    {
                        ["gameId"] = serverId,
                        ["placeId"] = placeId,
                        ["timestamp"] = timestamp,
                        ["isAlive"] = true,
                        ["players"] = new Dictionary<string, object>
                        {
                            ["total"] = playerCount,
                            ["authenticatedCount"] = authenticatedCount,
                            ["guestCount"] = guestCount,
                            ["maxPlayers"] = 10,
                            ["authenticated"] = authenticatedPlayersList.ToArray(),
                            ["guests"] = guestPlayersList.ToArray()
                        },
                        ["performance"] = new Dictionary<string, object>
                        {
                            ["fps"] = fps,
                            ["memoryUsage"] = memory,
                            ["averagePing"] = ping
                        }
                    };
                    
                    var success = callbackManager.CompleteCallback(token, statusData);
                    
                    if (!success)
                    {
                        return Results.BadRequest(new { error = "Invalid or expired token" });
                    }
                    
                    return Results.Ok(new 
                    { 
                        received = true,
                        token = token.Substring(0, Math.Min(8, token.Length)) + "..."
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });
            
            app.MapPost("/gs/ping", (GameServerPingRequest request) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(request.ServerId))
                    {
                        return Results.BadRequest(new { error = "serverId is required" });
                    }
                    
                    gameServerManager.UpdateServerActivity(request.ServerId);
                    gameServerManager.UpdatePlayerCount(request.ServerId, request.PlayerCount);
                    
                    return Results.Ok(new 
                    { 
                        serverId = request.ServerId,
                        received = true,
                        timestamp = DateTime.UtcNow
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });
            
            app.MapPost("/gs/players/report", (PlayerEventRequest request) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(request.ServerId))
                    {
                        return Results.BadRequest(new { error = "serverId is required" });
                    }
                    
                    gameServerManager.RecordPlayerEvent(request.ServerId, request.UserId, request.EventType);
                    
                    return Results.Ok(new 
                    { 
                        serverId = request.ServerId,
                        userId = request.UserId,
                        eventType = request.EventType,
                        recorded = true
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });
            
            app.MapPost("/gs/shutdown", (GameServerShutdownRequest request) =>
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(request.ServerId))
                    {
                        return Results.BadRequest(new { error = "serverId is required" });
                    }
                    
                    gameServerManager.RecordShutdown(request.ServerId, request.Reason);
                    
                    return Results.Ok(new 
                    { 
                        serverId = request.ServerId,
                        reason = request.Reason,
                        shutdownRecorded = true
                    });
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            // Pekora-style endpoints for JSON-mode (2018/2020+) monitoring
            // These replace the Lua MonitoringScript.lua that JSON-mode builds don't run

            // Player joins the game server
            app.MapPost("presence/register-game-presence", async (HttpRequest req) =>
            {
                try
                {
                    var query = req.Query;
                    if (!query.TryGetValue("visitorId", out var visitorIdStr) ||
                        !query.TryGetValue("placeId", out var placeIdStr) ||
                        !query.TryGetValue("gameId", out var gameIdStr))
                    {
                        return Results.BadRequest(new { error = "visitorId, placeId, gameId required" });
                    }

                    if (!long.TryParse(visitorIdStr, out var visitorId) ||
                        !int.TryParse(placeIdStr, out var placeId) ||
                        !Guid.TryParse(gameIdStr, out var gameId))
                    {
                        return Results.BadRequest(new { error = "invalid parameter format" });
                    }

                    // Security: validate this is a real game server
                    var serverInfo = gameServerManager.GetGameServerInfo(gameId.ToString());
                    if (serverInfo == null || serverInfo.PlaceId != placeId)
                    {
                        return Results.Unauthorized();
                    }

                    gameServerManager.RecordPlayerEvent(gameId.ToString(), visitorId, "Join");
                    gameServerManager.UpdateServerActivity(gameId.ToString());

                    return Results.Ok();
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            // Player leaves the game server
            app.MapPost("presence/register-absence", async (HttpRequest req) =>
            {
                try
                {
                    var query = req.Query;
                    if (!query.TryGetValue("visitorId", out var visitorIdStr))
                    {
                        return Results.BadRequest(new { error = "visitorId required" });
                    }

                    if (!long.TryParse(visitorIdStr, out var visitorId))
                    {
                        return Results.BadRequest(new { error = "invalid visitorId" });
                    }

                    // Find which server this user is on
                    var allServers = gameServerManager.GetAllGameServers();
                    string? targetGameId = null;
                    int targetPlaceId = 0;
                    foreach (var s in allServers)
                    {
                        if (s.AuthenticatedPlayers.Any(p => p.UserId == visitorId) || s.GuestPlayers.Any(p => p.UserId == visitorId))
                        {
                            targetGameId = s.GameId;
                            targetPlaceId = s.PlaceId;
                            break;
                        }
                    }

                    if (targetGameId == null)
                    {
                        return Results.NotFound(new { error = "user not found in any server" });
                    }

                    gameServerManager.RecordPlayerEvent(targetGameId, visitorId, "Leave");
                    gameServerManager.UpdateServerActivity(targetGameId);

                    return Results.Ok();
                }
                catch (Exception ex)
                {
                    return Results.Problem(ex.Message);
                }
            });

            // v1.0/Refresh and v2.0/Refresh - server heartbeat with player count & game time
            // Pekora kills the server when clientCount == 0 && gameTime > 50
            app.MapGet("v1.0/Refresh", async (Guid gameId, long clientCount, decimal gameTime) =>
            {
                return await HandleRefresh(gameId, clientCount, (double)gameTime);
            });
            app.MapPost("v1.0/Refresh", async (Guid gameId, long clientCount, decimal gameTime) =>
            {
                return await HandleRefresh(gameId, clientCount, (double)gameTime);
            });
            app.MapGet("v2.0/Refresh", async (Guid gameId, long clientCount, decimal gameTime) =>
            {
                return await HandleRefresh(gameId, clientCount, (double)gameTime);
            });
            app.MapPost("v2.0/Refresh", async (Guid gameId, long clientCount, decimal gameTime) =>
            {
                return await HandleRefresh(gameId, clientCount, (double)gameTime);
            });

            // Stub for telemetry endpoint the engine may call
            app.MapPost("/game/report-stats", (HttpRequest req) =>
            {
                // Log telemetry if needed, just accept it
                return Results.Ok(new { received = true });
            });

            var bound = string.IsNullOrWhiteSpace(urls) ? "default Kestrel URLs (e.g. http://localhost:5000)" : urls;
            Console.WriteLine($"HTTP mode: listening on {bound}");
            app.Run();
        }

        private const int MaxLuaDepth = 32;
        private static readonly object _crashLogLock = new();
        private static readonly string CrashLogPath = Path.Combine(Directory.GetCurrentDirectory(), "crash.log");

        /// <summary>
        /// Executes a background action (timer callbacks, fire-and-forget tasks) with a safety net so
        /// an exception cannot crash the whole arbiter process.
        /// </summary>
        public static void RunGuarded(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{what}] Unhandled exception: {ex.Message}");
                LogCrash(ex, what);
            }
        }

        private static void LogCrash(Exception? ex, string source)
        {
            try
            {
                lock (_crashLogLock)
                {
                    var line = $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff}Z] [{source}] {ex?.GetType().FullName}: {ex?.Message}\n{ex?.StackTrace}";
                    Console.WriteLine($"[CRASH] [{source}] {ex?.Message}");
                    File.AppendAllText(CrashLogPath, line + Environment.NewLine);
                }
            }
            catch
            {
            }
        }

        static object[] FormatLuaValues(LuaValue[]? values)
        {
            return FormatLuaValues(values, 0);
        }

        static object[] FormatLuaValues(LuaValue[]? values, int depth)
        {
            if (values == null || values.Length == 0 || depth > MaxLuaDepth)
                return Array.Empty<object>();

            var result = new object[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                result[i] = FormatLuaValue(values[i], depth);
            }
            return result;
        }

        static object FormatLuaValue(LuaValue value, int depth)
        {
            if (depth > MaxLuaDepth)
                return new { type = "table", value = Array.Empty<object>() };

            return value.type switch
            {
                LuaType.LUA_TNIL => new { type = "nil", value = (string?)null },
                LuaType.LUA_TBOOLEAN => new { type = "boolean", value = value.value },
                LuaType.LUA_TNUMBER => new { type = "number", value = value.value },
                LuaType.LUA_TSTRING => new { type = "string", value = value.value },
                LuaType.LUA_TTABLE => new { type = "table", value = FormatLuaValues(value.table, depth + 1) },
                _ => new { type = "unknown", value = (string?)null }
            };
        }

        /// <summary>
        /// Parses a Lua table value into a Dictionary for use with GameServerManager.UpdateGameServerStatus
        /// </summary>
        static Dictionary<string, object> ParseLuaTableToDictionary(LuaValue tableValue)
        {
            return ParseLuaTableToDictionary(tableValue, 0);
        }

        static Dictionary<string, object> ParseLuaTableToDictionary(LuaValue tableValue, int depth)
        {
            var dict = new Dictionary<string, object>();

            if (tableValue.type != LuaType.LUA_TTABLE || tableValue.table == null || depth > MaxLuaDepth)
                return dict;

            for (int i = 0; i < tableValue.table.Length - 1; i += 2)
            {
                var key = tableValue.table[i];
                var value = tableValue.table[i + 1];

                if (key.type == LuaType.LUA_TSTRING && !string.IsNullOrEmpty(key.value))
                {
                    dict[key.value] = ConvertLuaValueToObject(value, depth);
                }
            }

            return dict;
        }

        /// <summary>
        /// Converts a LuaValue to its corresponding C# object for dictionary storage
        /// </summary>
        static object? ConvertLuaValueToObject(LuaValue value, int depth)
        {
            if (depth > MaxLuaDepth)
                return null;

            return value.type switch
            {
                LuaType.LUA_TNIL => null,
                LuaType.LUA_TBOOLEAN => bool.TryParse(value.value, out var b) ? b : value.value,
                LuaType.LUA_TNUMBER => double.TryParse(value.value, out var n) ? n : value.value,
                LuaType.LUA_TSTRING => value.value,
                LuaType.LUA_TTABLE => ParseLuaTableToDictionary(value, depth + 1),
                _ => value.value
            };
        }

    }

    /// <summary>
    /// Background service to clean up RCC process when HTTP server shuts down
    /// </summary>
    public class RCCCleanupService : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Console.WriteLine();
            Console.WriteLine("Shutting down HTTP server...");

            Program.GetGameServerManager()?.Dispose();
            Program.GetCloudEditManager()?.Dispose();
            Program.GetRenderingManager()?.Dispose();

            if (Program.GetRenderingRCC() != null)
            {
                Program.GetRenderingRCC()?.Dispose();
            }

            return Task.CompletedTask;
        }
    }

    partial class Program
    {
        public static RCCProcessManager? GetRenderingRCC() => _renderingRCC;
        public static RenderingRccManager? GetRenderingManager() => _renderMgr;
        public static GameServerManager? GetGameServerManager() => _gameServerManager;
        public static CloudEditManager? GetCloudEditManager() => _cloudEditManager;
    }
}

public class StartGameServerRequest
{
    public int PlaceId { get; set; }
    public int Port { get; set; } = 0;
    public int MaxPlayers { get; set; } = 10;
    public string? PrivateServerId { get; set; }
    public string? BaseUrl { get; set; }
    public int? MaxInactive { get; set; }
    public string? Year { get; set; }
    public long? UniverseId { get; set; }
    public long? CreatorId { get; set; }
}

public class RenewLeaseRequest
{
    public int AdditionalSeconds { get; set; } = 3600;
}

public class GameServerPingRequest
{
    public string ServerId { get; set; } = string.Empty;
    public int PlayerCount { get; set; } = 0;
    public int PlaceId { get; set; } = 0;
}

public class PlayerEventRequest
{
    public string ServerId { get; set; } = string.Empty;
    public long UserId { get; set; } = 0;
    public string EventType { get; set; } = string.Empty; // "Join" or "Leave"
    public int PlaceId { get; set; } = 0;
}

public class GameServerShutdownRequest
{
    public string ServerId { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public int PlaceId { get; set; } = 0;
}

public class GameServerCallbackRequest
{
    public string Token { get; set; } = string.Empty;
    public string ServerId { get; set; } = string.Empty;
    public int PlaceId { get; set; } = 0;
    public double Timestamp { get; set; } = 0;
    public Dictionary<string, object>? Players { get; set; }
    public Dictionary<string, object>? Performance { get; set; }
    public Dictionary<string, object>? Network { get; set; }
}
