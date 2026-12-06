using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Arma3Manager.Api.Application;
using Arma3Manager.Api.Configuration;
using Arma3Manager.Api.Contracts;
using Arma3Manager.Api.Domain;
using Arma3Manager.Api.Infrastructure;
using Arma3Manager.Api.Infrastructure.Persistence;
using Arma3Manager.Api.Security;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Arma3Manager.Api.Endpoints;

/// <summary>Registers the stable REST and authentication surface of the manager.</summary>
public static class ApiEndpoints
{
    /// <summary>Maps all existing API routes without changing their public contracts.</summary>
    public static void MapApiEndpoints(this WebApplication app, AppConfig cfg, ServerPaths paths, SqliteStore store)
    {
        app.MapGet("/api/health", () => Results.Json(new
        {
            status = "ok",
            backend = "dotnet-kestrel",
            sqlite = store.DbPath,
            commit = Environment.GetEnvironmentVariable("GIT_COMMIT") ?? "unknown",
            buildDate = Environment.GetEnvironmentVariable("BUILD_DATE") ?? "unknown",
        }));
        
        var trustedProxies = cfg.TrustedProxyNetworks();
        app.MapPost("/api/auth/login", async (HttpContext http, LoginRequest req, LoginThrottle throttle, ILoggerFactory loggers) =>
        {
            var client = ClientAddress.Resolve(http, trustedProxies);
            var auth = await store.GetPanelAuthAsync(cfg);
            var namesPanelAccount = string.Equals(req.Username, auth.Username, StringComparison.Ordinal);

            // Blocked attempts are answered before the password is checked: no guessing during a lockout.
            if (throttle.RetryAfter(client, namesPanelAccount) is { } wait)
            {
                var seconds = (int)Math.Ceiling(wait.TotalSeconds);
                http.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Results.Json(new
                {
                    error = $"Too many failed sign-in attempts. Try again in {RetryText(wait)}.",
                    code = "too_many_attempts",
                    retryAfterSeconds = seconds
                }, statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (namesPanelAccount && !string.IsNullOrEmpty(req.Password) && PasswordHasher.Verify(req.Password, auth.PasswordSalt, auth.PasswordHash))
            {
                throttle.RecordSuccess(client);
                http.Session.SetString("authenticated", "true");
                http.Session.SetString("authProof", SessionProof.Create(cfg.SessionSecret));
                http.Session.SetString("authMethod", "password");
                return Results.Json(new { ok = true });
            }

            var lockedNow = throttle.RecordFailure(client, namesPanelAccount);
            // The typed username is never logged: people sometimes type their password into that field.
            loggers.CreateLogger("PanelSignIn").LogWarning(
                "Failed panel sign-in from {Client} ({Target}){Lockout}",
                client,
                namesPanelAccount ? "panel account" : "unknown username",
                lockedNow ? "; too many failures, further attempts are blocked for 15 minutes" : "");
            return Results.Json(new { error = "Invalid credentials" }, statusCode: 401);
        });
        
        app.MapPost("/api/auth/logout", (HttpContext http) =>
        {
            http.Session.Clear();
            return Results.Json(new { ok = true });
        });
        
        app.MapGet("/api/auth/check", (HttpContext http) => Results.Json(new
        {
            authenticated = IsAuthed(http, cfg),
            method = http.Session.GetString("authMethod"),
            steamId = http.Session.GetString("steamId"),
            steamSignIn = SteamOpenId.SignInEnabled(cfg.SteamOwnerIds, cfg.BaseUrl)
        }));

        // Steam has two uses: signing in as a configured owner account, and attaching a Steam identity (for the
        // audit trail of kicks/bans) to a session that already signed in with the panel password. Signing in needs
        // steam.owner_ids AND web.base_url; without them it is off, never open to every Steam account.
        app.MapGet("/auth/steam", (HttpContext http, ILoggerFactory loggers) =>
        {
            var signedIn = IsAuthed(http, cfg);
            var trustedBase = SteamOpenId.TrustedBaseUrl(cfg.BaseUrl);
            if (!signedIn && !SteamOpenId.SignInEnabled(cfg.SteamOwnerIds, cfg.BaseUrl))
            {
                loggers.CreateLogger("SteamSignIn").LogWarning(
                    "Steam sign-in refused: it needs steam.owner_ids (allowed SteamID64s) and web.base_url (the panel's public URL)");
                return Results.Redirect("/?steam_error=disabled");
            }
            // Ties the return to a flow started in this browser, and expires it.
            http.Session.SetString(SteamFlowKey, DateTimeOffset.UtcNow.ToString("O"));
            return Results.Redirect(SteamOpenId.LoginUrl(trustedBase ?? BaseUrl(http, cfg)));
        });

        app.MapGet("/auth/steam/return", async (HttpContext http, SteamNonceCache nonces, ILoggerFactory loggers) =>
        {
            var now = DateTimeOffset.UtcNow;
            var flowStarted = http.Session.GetString(SteamFlowKey);
            http.Session.Remove(SteamFlowKey);
            var signedIn = IsAuthed(http, cfg);
            var failure = signedIn ? "/?steam_link_error=" : "/?steam_error=";

            if (!signedIn && !SteamOpenId.SignInEnabled(cfg.SteamOwnerIds, cfg.BaseUrl))
                return Results.Redirect("/?steam_error=disabled");
            if (!DateTimeOffset.TryParse(flowStarted, null, System.Globalization.DateTimeStyles.RoundtripKind, out var started)
                || now - started > SteamOpenId.MaxFlowAge || started > now.AddMinutes(1))
                return Results.Redirect(failure + "expired");

            var query = http.Request.Query.ToDictionary(pair => pair.Key, pair => pair.Value.ToString(), StringComparer.Ordinal);
            // A sign-in must be addressed to the configured URL. Linking an already signed-in session may use the
            // address the browser is on, since it grants nothing new.
            var expectedReturn = SteamOpenId.ReturnUrl(SteamOpenId.TrustedBaseUrl(cfg.BaseUrl) ?? BaseUrl(http, cfg));
            var (assertion, error) = SteamOpenId.ValidateResponse(query, expectedReturn, now);
            if (assertion is null) return Results.Redirect(failure + error);
            if (!nonces.TryUse(assertion.ResponseNonce, now)) return Results.Redirect(failure + "expired");

            bool verified;
            try { verified = await SteamOpenId.VerifyWithSteamAsync(query, http.RequestAborted); }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                loggers.CreateLogger("SteamSignIn").LogWarning(exception, "Steam OpenID verification failed");
                return Results.Redirect(failure + "server_error");
            }
            if (!verified) return Results.Redirect(failure + "invalid");

            if (!signedIn)
            {
                if (!cfg.SteamOwnerIds.Contains(assertion.SteamId)) return Results.Redirect("/?steam_error=unauthorized");
                http.Session.SetString("authenticated", "true");
                http.Session.SetString("authProof", SessionProof.Create(cfg.SessionSecret));
                http.Session.SetString("authMethod", "steam");
            }
            http.Session.SetString("steamId", assertion.SteamId);
            return Results.Redirect(signedIn ? "/?steam_linked=1#settings" : "/");
        });
        
        var api = app.MapGroup("/api").AddEndpointFilter(AuthFilter);
        
        api.MapGet("/steam/status", async () =>
        {
            var auth = await store.GetSteamAuthAsync();
            var user = ResolvedSteamUser(cfg, auth);
            var hasCachedLogin = SteamCmdSession.HasCachedLogin(user);
            return Results.Json(new
            {
                hasCredentials = !string.IsNullOrWhiteSpace(user),
                hasPassword = !string.IsNullOrWhiteSpace(cfg.SteamPass),
                hasCachedLogin,
                requiresLogin = !hasCachedLogin,
                user = string.IsNullOrWhiteSpace(user) ? "anonymous" : user,
                steamcmd = paths.SteamCmd,
                login = SteamCmdSession.EmptyPublicState()
            });
        });
        
        // idleFPSLimit lives in server.cfg. The form shows the panel's value or, if the panel never set one, whatever
        // server.cfg has; clearing a value the form showed removes the line.
        async Task<StartupSettings> WithIdleFpsFromServerCfgAsync(StartupSettings settings) => settings.IdleFpsLimit is null
            ? settings with { IdleFpsLimit = await ServerCfgWriter.ReadIntegerAsync(settings.ServerCfg, ServerCfgWriter.IdleFpsLimitKey) }
            : settings;

        api.MapGet("/startup", async () =>
        {
            var settings = await WithIdleFpsFromServerCfgAsync(await store.GetStartupAsync(paths, cfg));
            var mods = await store.GetActiveCreatorDlcPathsAsync(cfg);
            return Results.Json(new { settings, command = CommandBuilder.Build(paths, settings, mods), cpus = CpuTopology.Describe() });
        });
        
        api.MapPut("/startup", async (StartupSettings settings, RuntimeState runtime) =>
        {
            settings = settings.Normalized(paths, cfg);
            if (StartupSettingsValidator.Validate(settings) is { } error) return Results.Json(new { error }, statusCode: 400);
            var shown = await WithIdleFpsFromServerCfgAsync(await store.GetStartupAsync(paths, cfg));
            await store.SaveStartupAsync(settings);
            await ServerCfgWriter.ApplyAsync(settings);
            if (settings.IdleFpsLimit is null && shown.IdleFpsLimit is not null)
                await ServerCfgWriter.RemoveIntegerAsync(settings.ServerCfg, ServerCfgWriter.IdleFpsLimitKey);
            var mods = await store.GetActiveCreatorDlcPathsAsync(cfg);
            return Results.Json(new { settings, command = CommandBuilder.Build(paths, settings, mods), cpus = CpuTopology.Describe() });
        });

        api.MapGet("/missions", async () =>
        {
            var settings = await store.GetStartupAsync(paths, cfg);
            return Results.Json(new { selected = MissionConfig.ReadSelected(settings.ServerCfg), missions = MissionConfig.List(paths) });
        });

        api.MapPut("/startup/mission", async (MissionSelectionRequest req, ServerLifecycleCoordinator lifecycle) =>
        {
            if (LifecycleOwnsServer(await lifecycle.GetStatusAsync())) return Results.Json(new { error = "Stop or cancel the game server before changing the mission" }, statusCode: 409);
            var template = req.Template.EndsWith(".pbo", StringComparison.OrdinalIgnoreCase) ? req.Template[..^4] : req.Template;
            var mission = MissionConfig.List(paths).FirstOrDefault(item => item.Template.Equals(template, StringComparison.OrdinalIgnoreCase));
            if (mission is null) return Results.Json(new { error = "Mission not found in mpmissions" }, statusCode: 404);
            var settings = await store.GetStartupAsync(paths, cfg);
            await MissionConfig.ApplyAsync(settings.ServerCfg, mission.Template);
            return Results.Json(new { ok = true, selected = mission.Template });
        });
        
        api.MapGet("/server/status", async (RuntimeState runtime, ServerLifecycleCoordinator lifecycle, PlayerActivityService activity) =>
        {
            var startup = await store.GetStartupAsync(paths, cfg);
            var status = await lifecycle.GetStatusAsync();
            var joinHost = !string.IsNullOrWhiteSpace(cfg.PublicJoinHost)
                ? cfg.PublicJoinHost
                : Uri.TryCreate(cfg.BaseUrl, UriKind.Absolute, out var baseUri) ? baseUri.Host : "";
            return Results.Json(new
            {
                status.Phase, status.Running, status.Busy, status.Stage, status.OperationId, status.Since,
                status.LastError, status.Managed, status.Pid, status.RunId, status.ConflictingPids,
                port = startup.Port, joinHost, headlessClientPids = runtime.HeadlessClientPids, playerTracking = activity.State
            });
        });
        
        api.MapPost("/server/start", async (RuntimeState runtime, ServerLifecycleCoordinator lifecycle, PlayerActivityService activity, ModJobRegistry jobs) =>
            await StartServerAsync(cfg, paths, store, runtime, lifecycle, activity, jobs));

        api.MapPost("/server/stop", async (ServerLifecycleCoordinator lifecycle, BattlEyeRconClient rcon) =>
        {
            var result = await lifecycle.StopAsync("stopped");
            if (!result.Accepted)
                return Results.Json(new { error = result.Error, code = result.Code, status = result.Status }, statusCode: 409);
            await rcon.DisconnectAsync();
            return Results.Json(new { ok = true, status = result.Status });
        });

        api.MapPost("/server/restart", async (RuntimeState runtime, ServerLifecycleCoordinator lifecycle, BattlEyeRconClient rcon, PlayerActivityService activity, ModJobRegistry jobs) =>
        {
            var result = await StartServerAsync(cfg, paths, store, runtime, lifecycle, activity, jobs, restart: true);
            if (result is IStatusCodeHttpResult { StatusCode: StatusCodes.Status202Accepted }) await rcon.DisconnectAsync();
            return result;
        });

        api.MapPost("/server/rcon/command", async (RconCommandRequest req, RuntimeState runtime, BattlEyeRconClient rcon) =>
        {
            if (!runtime.IsRunning) return Results.Json(new { error = "Server is not running" }, statusCode: 400);
            try { return Results.Json(new { ok = true, response = await rcon.SendCommandAsync(req.Command) }); }
            catch (Exception exception) { return Results.Json(new { error = exception.Message }, statusCode: 502); }
        });

        api.MapPost("/server/rcon/say", async (RconSayRequest req, RuntimeState runtime, BattlEyeRconClient rcon) =>
        {
            if (!runtime.IsRunning) return Results.Json(new { error = "Server is not running" }, statusCode: 400);
            try { return Results.Json(new { ok = true, response = await rcon.SendSayAsync(req.Message) }); }
            catch (Exception exception) { return Results.Json(new { error = exception.Message }, statusCode: 502); }
        });

        api.MapGet("/server/rcon/players", async (RuntimeState runtime, BattlEyeRconClient rcon) =>
        {
            if (!runtime.IsRunning) return Results.Json(new { error = "Server is not running" }, statusCode: 400);
            try { return Results.Json(await rcon.GetPlayersAsync()); }
            catch (Exception exception) { return Results.Json(new { error = exception.Message }, statusCode: 502); }
        });

        api.MapPost("/server/rcon/kick", async (HttpContext http, RconKickRequest req, RuntimeState runtime, BattlEyeRconClient rcon, PlayerActivityService activity) =>
        {
            if (!runtime.IsRunning) return Results.Json(new { error = "Server is not running" }, statusCode: 400);
            try
            {
                var player = (await rcon.GetPlayersAsync()).FirstOrDefault(item => item.Id == req.PlayerId);
                var response = await rcon.KickAsync(req.PlayerId, req.Reason);
                activity.RecordManagerAction("kicked", player, req.Reason, response, LogicalOperator(http));
                return Results.Json(new { ok = true, response });
            }
            catch (Exception exception) { return Results.Json(new { error = exception.Message }, statusCode: 502); }
        });

        api.MapPost("/server/rcon/ban", async (HttpContext http, RconBanRequest req, RuntimeState runtime, BattlEyeRconClient rcon, PlayerActivityService activity) =>
        {
            if (!runtime.IsRunning) return Results.Json(new { error = "Server is not running" }, statusCode: 400);
            try
            {
                var player = (await rcon.GetPlayersAsync()).FirstOrDefault(item => item.Id == req.PlayerId);
                var response = await rcon.BanAsync(req.PlayerId, req.Minutes, req.Reason);
                activity.RecordManagerAction("banned", player, req.Reason, response, LogicalOperator(http));
                return Results.Json(new { ok = true, response });
            }
            catch (Exception exception) { return Results.Json(new { error = exception.Message }, statusCode: 502); }
        });

        api.MapGet("/sessions", async (DateTimeOffset? from, DateTimeOffset? to, string? status, string? q, string? sort, string? cursor, int? limit) =>
            Results.Json(await store.GetServerSessionsAsync(from, to, status, cursor, limit ?? 25, q, sort)));

        api.MapGet("/sessions/{runId}", async (string runId) =>
        {
            var session = await store.GetServerSessionAsync(runId);
            return session is null ? Results.Json(new { error = "Session not found" }, statusCode: 404) : Results.Json(session);
        });

        api.MapGet("/player-connections", async (string? runId, string? outcome, string? reasonCode, string? q, string? cursor, int? limit) =>
            Results.Json(await store.GetPlayerConnectionsAsync(runId, outcome, reasonCode, q, cursor, limit ?? 50)));

        api.MapGet("/player-connections/{id:long}/events", async (long id) =>
            Results.Json(await store.GetPlayerEventsAsync(id)));

        api.MapPost("/server/install", async (RuntimeState runtime) =>
        {
            var auth = await store.GetSteamAuthAsync();
            var user = ResolvedSteamUser(cfg, auth);
            if (!SteamCmdSession.HasCachedLogin(user)) return SteamLoginRequired(user);
            var startup = await store.GetStartupAsync(paths, cfg);
            var args = SteamArgs(cfg, auth, ServerUpdateArgs(cfg, startup));
            if (!runtime.RunTask(paths.SteamCmd, ["+force_install_dir", cfg.Arma3Dir, .. args, "+quit"], "install", dedupeKey: "server-maintenance"))
                return Results.Json(new { error = "A server installation or update is already running" }, statusCode: 409);
            return Results.Json(new { ok = true, message = "Server installation started" });
        });
        
        api.MapPost("/server/update", async (RuntimeState runtime) =>
        {
            var auth = await store.GetSteamAuthAsync();
            var user = ResolvedSteamUser(cfg, auth);
            if (!SteamCmdSession.HasCachedLogin(user)) return SteamLoginRequired(user);
            var startup = await store.GetStartupAsync(paths, cfg);
            var args = SteamArgs(cfg, auth, ServerUpdateArgs(cfg, startup));
            if (!runtime.RunTask(paths.SteamCmd, ["+force_install_dir", cfg.Arma3Dir, .. args, "+quit"], "update", dedupeKey: "server-maintenance"))
                return Results.Json(new { error = "A server installation or update is already running" }, statusCode: 409);
            return Results.Json(new { ok = true, message = "Update started" });
        });
        
        api.MapPost("/server/download-creator-dlcs", async (RuntimeState runtime) =>
        {
            var auth = await store.GetSteamAuthAsync();
            var user = ResolvedSteamUser(cfg, auth);
            if (!SteamCmdSession.HasCachedLogin(user)) return SteamLoginRequired(user);
            var args = SteamArgs(cfg, auth, CreatorDlcDownloadArgs(cfg));
            if (!runtime.RunTask(paths.SteamCmd, ["+force_install_dir", cfg.Arma3Dir, .. args, "+quit"], "creator-dlcs"))
                return Results.Json(new { error = "Creator DLC download is already running" }, statusCode: 409);
            return Results.Json(new
            {
                ok = true,
                message = "Creator DLC download started",
                configuredDlcAppIds = cfg.CreatorDlcAppIds
            });
        });
        
        api.MapGet("/creator-dlcs", async () => Results.Json(await store.GetCreatorDlcsAsync(cfg)));
        api.MapPut("/creator-dlcs/{id}", async (string id, CreatorDlcUpdate req) =>
        {
            var dlc = await store.SetCreatorDlcActiveAsync(cfg, id, req.Active);
            return dlc is null ? Results.Json(new { error = "Creator DLC not found" }, statusCode: 404) : Results.Json(dlc);
        });
        
        api.MapGet("/metrics", async (MetricsSampler sampler, ServerPerformanceMonitor performance) =>
        {
            var memory = MetricsReader.ReadMemory();
            var sample = sampler.Current;
            var trackedBytes = await store.GetIndexedRootSizeAsync();
            return Results.Json(new
            {
                cpu = sample.Cpu,
                memory,
                disk = new[] { MetricsReader.ReadDisk(paths.Arma3Dir, "/arma3") },
                trackedDiskUsage = trackedBytes is null ? null : new { bytes = trackedBytes.Value },
                temperature = sample.Temperature,
                serverPerformance = performance.Snapshot(),
                network = Array.Empty<object>()
            });
        });
        
        // Backs "Añadir métricas solicitadas" (issue #12): per-match CPU/RAM history, listed here and
        // downloadable as CSV. A "session" is one game-server run, identified by RuntimeState.RunId; the
        // MetricsSampler background service records a sample every 5s into metrics_samples while it's running.
        api.MapGet("/metrics/sessions", async (RuntimeState runtime) =>
            Results.Json(await store.GetMetricsSessionsAsync(runtime.IsRunning ? runtime.RunId : null)));

        api.MapGet("/metrics/sessions/{runId}", async (string runId) =>
        {
            var detail = await store.GetMetricsSessionDetailAsync(runId);
            return detail is null
                ? Results.Json(new { error = "Session not found" }, statusCode: 404)
                : Results.Json(detail);
        });

        api.MapGet("/metrics/sessions/{runId}/csv", async (string runId) =>
        {
            var samples = await store.GetMetricsSamplesAsync(runId);
            if (samples.Count == 0) return Results.Json(new { error = "No metrics recorded for that session" }, statusCode: 404);

            var bytes = Encoding.UTF8.GetBytes(MetricsCsv.Create(samples));
            return Results.File(bytes, "text/csv", $"session-{runId}.csv");
        });

        // Plain read: no filesystem scan and no writes. Reconciling with disk is the explicit POST /mods/sync below.
        api.MapGet("/mods", async () => Results.Json(await store.GetModsAsync()));
        api.MapPost("/mods/sync", async () =>
        {
            var result = await store.SyncModsAsync(cfg);
            return Results.Json(new { mods = result.Mods, result.Added, result.Pruned, result.LinksFixed, result.Repaired });
        });
        api.MapGet("/mods/jobs", (ModJobRegistry jobs) => Results.Json(jobs.Snapshot()));
        api.MapDelete("/mods/jobs", (ModJobRegistry jobs) => Results.Json(new { cleared = jobs.ClearFinished() }));
        api.MapPut("/mods/{id}", async (string id, ModUpdate req) =>
        {
            var mod = await store.SetModActiveAsync(id, req.Active);
            return mod is null ? Results.Json(new { error = "Mod not found" }, statusCode: 404) : Results.Json(mod);
        });
        api.MapGet("/mods/{id}/removal-preview", async (string id) =>
        {
            var mod = await store.GetModAsync(id);
            return mod is null
                ? Results.Json(new { error = "Mod not found" }, statusCode: 404)
                : Results.Json(await ModRemoval.PreviewAsync(cfg, store, mod));
        });
        api.MapDelete("/mods/{id}", async (string id, ServerLifecycleCoordinator lifecycle, ModJobRegistry jobs) =>
        {
            if (await ServerBlocksModRemovalAsync(lifecycle) is { } blocked) return blocked;
            var mod = await store.GetModAsync(id);
            if (mod is null) return Results.Json(new { error = "Mod not found" }, statusCode: 404);
            var workshopId = ModRemoval.ResolveWorkshopId(cfg, mod);
            if (workshopId is not null && jobs.IsBusy(workshopId))
                return Results.Json(new { error = $"{mod.Name} is still downloading. Wait for the download to finish, then remove it.", code = "mod_busy" }, statusCode: 409);
            var outcome = await ModRemoval.RemoveAsync(cfg, store, mod);
            return outcome.Removed
                ? Results.Json(new { ok = true, freedBytes = outcome.FreedBytes })
                : Results.Json(new
                {
                    error = $"Couldn't delete every file of {mod.Name}. It stays in the list so you can try again.",
                    code = "mod_delete_failed",
                    details = outcome.Errors
                }, statusCode: 500);
        });
        api.MapPost("/mods/install", async (InstallModRequest req, RuntimeState runtime, ModJobRegistry jobs) =>
        {
            var presetMod = new PresetMod(req.Name ?? $"@{req.WorkshopId}", req.WorkshopId);
            return await QueueWorkshopModsAsync(cfg, store, paths, runtime, jobs, [presetMod]);
        });
        api.MapPost("/mods/install-batch", async (InstallBatchRequest req, RuntimeState runtime, ModJobRegistry jobs) =>
        {
            return await QueueWorkshopModsAsync(cfg, store, paths, runtime, jobs, req.Mods);
        });
        api.MapPost("/mods/preset", async (HttpRequest request) =>
        {
            var file = request.Form.Files["preset"];
            if (file is null) return Results.Json(new { error = "preset file required" }, statusCode: 400);
            var savedPath = await PresetFiles.SaveAsync(cfg, file);
            var html = await File.ReadAllTextAsync(savedPath);
            return Results.Json(new { mods = WithInstallStatus(cfg, PresetParser.Parse(html)), savedPath = PathGuard.Relative(cfg.Arma3Dir, savedPath) });
        });
        
        api.MapGet("/mods/preset-files", () => Results.Json(PresetFiles.List(cfg)));
        api.MapPost("/mods/preset-files/load", async (PresetFileLoadRequest req) =>
        {
            var file = PresetFiles.Resolve(cfg, req.Path);
            var html = await File.ReadAllTextAsync(file);
            return Results.Json(new { mods = WithInstallStatus(cfg, PresetParser.Parse(html)), savedPath = PathGuard.Relative(cfg.Arma3Dir, file) });
        });
        api.MapDelete("/mods/preset-files", (string path) =>
        {
            var file = PresetFiles.Resolve(cfg, path);
            File.Delete(file);
            return Results.Json(new { ok = true });
        });
        
        api.MapGet("/modlists", async () => Results.Json(await store.GetModlistsAsync()));
        api.MapPost("/modlists", async (ModlistSaveRequest req) => Results.Json(await store.SaveModlistAsync(req)));
        api.MapPut("/modlists/{id}/activate", async (string id, ServerLifecycleCoordinator lifecycle) =>
        {
            if (LifecycleOwnsServer(await lifecycle.GetStatusAsync())) return Results.Json(new { error = "Stop or cancel the game server before changing the active modlist" }, statusCode: 409);
            var state = await store.ActivateModlistAsync(id);
            var active = state.Lists.FirstOrDefault(list => list.Id == id);
            if (active is null) return Results.Json(new { error = "Modlist not found" }, statusCode: 404);
            var missing = WithInstallStatus(cfg, active.Mods).Where(mod => !mod.Installed).ToArray();
            return Results.Json(new { state.ActiveModlistId, state.Lists, missing });
        });
        api.MapPut("/modlists/{id}/deactivate", async (string id, ServerLifecycleCoordinator lifecycle) =>
        {
            if (LifecycleOwnsServer(await lifecycle.GetStatusAsync())) return Results.Json(new { error = "Stop or cancel the game server before changing the active modlist" }, statusCode: 409);
            var current = await store.GetModlistsAsync();
            if (current.Lists.All(list => list.Id != id)) return Results.Json(new { error = "Modlist not found" }, statusCode: 404);
            if (current.ActiveModlistId != id) return Results.Json(new { error = "Modlist is not active" }, statusCode: 409);
            return Results.Json(await store.DeactivateModlistAsync(id));
        });
        api.MapPost("/modlists/{id}/install-missing", async (string id, RuntimeState runtime, ModJobRegistry jobs) =>
        {
            var list = (await store.GetModlistsAsync()).Lists.FirstOrDefault(item => item.Id == id);
            return list is null
                ? Results.Json(new { error = "Modlist not found" }, statusCode: 404)
                : await QueueWorkshopModsAsync(cfg, store, paths, runtime, jobs, list.Mods);
        });
        api.MapGet("/modlists/{id}/removal-preview", async (string id) =>
        {
            var plan = await store.GetModlistRemovalPlanAsync(id);
            if (plan is null) return Results.Json(new { error = "Modlist not found" }, statusCode: 404);
            var remove = new List<ModRemovalPreview>();
            foreach (var mod in plan.Remove) remove.Add(await ModRemoval.PreviewAsync(cfg, store, mod));
            return Results.Json(new
            {
                name = plan.ModlistName,
                remove,
                keptShared = plan.KeptShared.Select(shared => new { shared.Mod.Name, shared.Mod.WorkshopId, shared.UsedBy }),
                totalBytes = remove.Sum(item => item.Bytes)
            });
        });
        api.MapDelete("/modlists/{id}", async (string id, bool? deleteMods, ServerLifecycleCoordinator lifecycle, ModJobRegistry jobs) =>
        {
            if (deleteMods != true)
            {
                await store.DeleteModlistAsync(id);
                return Results.Json(new { ok = true, deletedMods = 0 });
            }

            if (await ServerBlocksModRemovalAsync(lifecycle) is { } blocked) return blocked;
            var plan = await store.GetModlistRemovalPlanAsync(id);
            if (plan is null) return Results.Json(new { error = "Modlist not found" }, statusCode: 404);
            var busy = plan.Remove.Select(mod => ModRemoval.ResolveWorkshopId(cfg, mod)).Where(value => value is not null && jobs.IsBusy(value)).ToList();
            if (busy.Count > 0)
                return Results.Json(new { error = $"{busy.Count} mods of this modlist are still downloading. Wait for them to finish, then try again.", code = "mod_busy" }, statusCode: 409);

            // Mods that another modlist also uses are kept. Each mod is removed on its own: one failure no longer
            // aborts the rest, and the modlist is kept until every one of its mods is really gone.
            var removed = 0;
            long freedBytes = 0;
            var failed = new List<object>();
            foreach (var mod in plan.Remove)
            {
                try
                {
                    var outcome = await ModRemoval.RemoveAsync(cfg, store, mod);
                    if (outcome.Removed) { removed++; freedBytes += outcome.FreedBytes; }
                    else failed.Add(new { mod.Name, mod.WorkshopId, errors = outcome.Errors });
                }
                catch (Exception exception)
                {
                    failed.Add(new { mod.Name, mod.WorkshopId, errors = new[] { exception.Message } });
                }
            }
            var keptShared = plan.KeptShared.Select(shared => new { shared.Mod.Name, shared.Mod.WorkshopId, shared.UsedBy }).ToList();

            if (failed.Count > 0)
                return Results.Json(new
                {
                    error = $"Couldn't delete {failed.Count} of {plan.Remove.Count} mods. The modlist was kept so you can try again.",
                    code = "modlist_delete_partial",
                    deletedMods = removed,
                    freedBytes,
                    failed,
                    keptShared
                }, statusCode: 500);

            await store.DeleteModlistAsync(id);
            return Results.Json(new { ok = true, deletedMods = removed, freedBytes, keptShared });
        });
        
        api.MapGet("/files", async (string? path, bool? refresh) =>
        {
            var dir = PathGuard.Resolve(cfg.Arma3Dir, path);
            var rel = PathGuard.Relative(cfg.Arma3Dir, dir);
            // Manual sync request: drop just this directory's index row so the read below falls back to a
            // single-level live listing instead of a full-tree rescan, keeping the CPU/RAM cost negligible.
            if (refresh == true) await store.InvalidateFileIndexDirAsync(rel);
            var indexed = WorkshopStorage.IsSymbolicLink(dir) ? null : await store.GetFileIndexChildrenAsync(rel);
            var items = indexed ?? await Task.Run(() => LiveListFallback(dir, cfg.Arma3Dir));
            if (rel.Length == 0)
            {
                var directorySizes = await store.GetRootDisplayDirectorySizesAsync();
                items = items.Select(item => item.IsDir && directorySizes.TryGetValue(item.Name, out var size)
                    ? item with { Size = size }
                    : item).ToArray();
            }
            return Results.Json(new { path = rel, rootName = "Arma 3 Server", items });
        });
        api.MapGet("/files/search", async (string? q) =>
        {
            if (string.IsNullOrWhiteSpace(q)) return Results.Json(new { items = Array.Empty<FileItem>() });
            return Results.Json(new { items = await store.SearchFileIndexAsync(q.Trim()) });
        });
        api.MapGet("/files/content", async (string path) =>
        {
            var file = PathGuard.Resolve(cfg.Arma3Dir, path);
            if (ProtectedFiles.IsProtected(PathGuard.Relative(cfg.Arma3Dir, file))) return Results.Json(new { error = "Protected file" }, statusCode: 403);
            if (Directory.Exists(file)) return Results.Json(new { error = "Path is a directory" }, statusCode: 400);
            var info = new FileInfo(file);
            if (info.Length > 2 * 1024 * 1024) return Results.Json(new { error = "File too large to edit (>2 MB)" }, statusCode: 400);
            return Results.Json(new { path = PathGuard.Relative(cfg.Arma3Dir, file), content = await File.ReadAllTextAsync(file) });
        });
        api.MapGet("/files/download", (string path) =>
        {
            var file = PathGuard.Resolve(cfg.Arma3Dir, path);
            if (Directory.Exists(file)) return Results.Json(new { error = "Path is a directory" }, statusCode: 400);
            if (!File.Exists(file)) return Results.Json(new { error = "File not found" }, statusCode: 404);
            if (ProtectedFiles.IsProtected(PathGuard.Relative(cfg.Arma3Dir, file))) return Results.Json(new { error = "Protected file" }, statusCode: 403);
            return Results.File(file, "application/octet-stream", Path.GetFileName(file), enableRangeProcessing: true);
        });
        api.MapPut("/files/content", async (FileWriteRequest req) =>
        {
            var file = PathGuard.Resolve(cfg.Arma3Dir, req.Path);
            if (ProtectedFiles.IsProtected(PathGuard.Relative(cfg.Arma3Dir, file))) return Results.Json(new { error = "Protected file" }, statusCode: 403);
            await File.WriteAllTextAsync(file, req.Content);
            return Results.Json(new { ok = true });
        });
        api.MapPost("/files/upload", async (HttpRequest request, string? dir) =>
        {
            var target = PathGuard.Resolve(cfg.Arma3Dir, dir);
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) || string.IsNullOrWhiteSpace(mediaType.Boundary.Value))
                return Results.Json(new { error = "Expected multipart form data" }, statusCode: 400);
            var uploaded = await StreamUploadsAsync(request, target);
            // Invalidate just this directory's index row so the next listing falls back to a live read until
            // the watchdog's next cycle re-indexes it — keeps the upload visible immediately.
            await store.InvalidateFileIndexDirAsync(PathGuard.Relative(cfg.Arma3Dir, target));
            return Results.Json(new { ok = true, uploaded });
        });
        api.MapDelete("/files", async (string path, ServerLifecycleCoordinator lifecycle) =>
        {
            var target = PathGuard.Resolve(cfg.Arma3Dir, path);
            if (Path.GetFullPath(target) == Path.GetFullPath(cfg.Arma3Dir))
                return Results.Json(new { error = "Cannot delete server root" }, statusCode: 400);
            if (ProtectedFiles.IsProtected(PathGuard.Relative(cfg.Arma3Dir, target))) return Results.Json(new { error = "Protected file" }, statusCode: 403);
            if (IsModPath(cfg, target) && await ServerBlocksModRemovalAsync(lifecycle) is { } blocked) return blocked;
            // EntryExists also sees a broken "@id" link, which Directory.Exists reports as missing.
            if (WorkshopStorage.EntryExists(target))
            {
                var errors = WorkshopStorage.DeleteLocal(target);
                if (errors.Count > 0)
                {
                    await store.RemoveFileIndexForDeletedPathAsync(PathGuard.Relative(cfg.Arma3Dir, target));
                    return Results.Json(new { error = "Couldn't delete everything", details = errors }, statusCode: 500);
                }
            }
            else if (File.Exists(target)) File.Delete(target);
            var removedMods = await store.RemoveModsForDeletedPathAsync(target);
            await store.RemoveFileIndexForDeletedPathAsync(PathGuard.Relative(cfg.Arma3Dir, target));
            return Results.Json(new { ok = true, removedMods });
        });

        api.MapPut("/files/rename", async (FileRenameRequest req, ServerLifecycleCoordinator lifecycle) =>
        {
            var source = PathGuard.Resolve(cfg.Arma3Dir, req.Path);
            if (IsModPath(cfg, source) && await ServerBlocksModRemovalAsync(lifecycle) is { } blocked) return blocked;
            var newName = Path.GetFileName(req.NewName?.Trim() ?? "");
            if (string.IsNullOrWhiteSpace(newName) || newName.Contains('/') || newName.Contains('\\') || newName == "." || newName == "..")
                return Results.Json(new { error = "Invalid name" }, statusCode: 400);
            if (ProtectedFiles.IsProtected(PathGuard.Relative(cfg.Arma3Dir, source)))
                return Results.Json(new { error = "Protected file" }, statusCode: 403);
            var parent = Path.GetDirectoryName(source) ?? cfg.Arma3Dir;
            var dest = Path.GetFullPath(Path.Combine(parent, newName));
            if (!dest.StartsWith(Path.GetFullPath(cfg.Arma3Dir), StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "Access denied" }, statusCode: 403);
            // Renaming something TO "@name" creates a mod folder the next sync would register.
            if (IsModPath(cfg, dest) && await ServerBlocksModRemovalAsync(lifecycle) is { } destinationBlocked) return destinationBlocked;
            if (Path.Exists(dest) && !string.Equals(source, dest, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { error = "A file or folder with that name already exists" }, statusCode: 409);
            if (Directory.Exists(source)) Directory.Move(source, dest);
            else File.Move(source, dest);
            var relNew = PathGuard.Relative(cfg.Arma3Dir, dest);
            await store.RemoveModsForDeletedPathAsync(source);
            await store.RemoveFileIndexForDeletedPathAsync(PathGuard.Relative(cfg.Arma3Dir, source));
            return Results.Json(new { ok = true, newPath = relNew, newName });
        });
        
        api.MapGet("/config", async (string? file) =>
        {
            file ??= "server.cfg";
            if (file is not ("server.cfg" or "basic.cfg")) return Results.Json(new { error = "Unknown config file" }, statusCode: 400);
            var full = Path.Combine(paths.ConfigDir, file);
            return Results.Json(new { file, content = await File.ReadAllTextAsync(full) });
        });
        api.MapPut("/config", async (ConfigWriteRequest req) =>
        {
            if (req.File is not ("server.cfg" or "basic.cfg")) return Results.Json(new { error = "Unknown config file" }, statusCode: 400);
            await File.WriteAllTextAsync(Path.Combine(paths.ConfigDir, req.File), req.Content);
            return Results.Json(new { ok = true });
        });
        api.MapGet("/logs", (RuntimeState runtime, int? limit) =>
            Results.Json(runtime.GetLogs(Math.Clamp(limit ?? 300, 0, LogHub.DefaultCapacity))));
        
        // Server-Sent Events — stable IDs support native Last-Event-ID reconnects while the
        // bounded LogHub reports an explicit gap if a client falls behind its retained history.
        api.MapGet("/logs/stream", (HttpContext http, LogStreamService stream, CancellationToken ct, long since = 0, string? batch = null) =>
        {
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
            var lastId = Math.Max(0, since);
            if (long.TryParse(http.Request.Headers["Last-Event-ID"], out var reconnectId))
                lastId = Math.Max(lastId, reconnectId);
            var batched = batch == "1" || bool.TryParse(batch, out var enabled) && enabled;
            return TypedResults.ServerSentEvents(stream.Stream(lastId, ct, batched));
        });
        
        api.MapGet("/paths", () => Results.Json(paths));
        
        api.MapGet("/settings/account", async () =>
        {
            var auth = await store.GetPanelAuthAsync(cfg);
            return Results.Json(new { username = auth.Username });
        });
        
        api.MapPut("/settings/account", async (HttpContext http, AccountUpdateRequest req) =>
        {
            var current = await store.GetPanelAuthAsync(cfg);
            if (!PasswordHasher.Verify(req.CurrentPassword, current.PasswordSalt, current.PasswordHash))
                return Results.Json(new { error = "Current password is incorrect" }, statusCode: 400);
        
            var username = string.IsNullOrWhiteSpace(req.Username) ? current.Username : req.Username.Trim();
            var password = string.IsNullOrWhiteSpace(req.NewPassword) ? req.CurrentPassword : req.NewPassword;
            var updated = PasswordHasher.Create(username, password);
            await store.SavePanelAuthAsync(updated);
            http.Session.SetString("authenticated", "true");
            http.Session.SetString("authProof", SessionProof.Create(cfg.SessionSecret));
            return Results.Json(new { ok = true, username = updated.Username });
        });

        api.MapPost("/system/restart", async (RestartAppRequest req, RuntimeState runtime, ServerLifecycleCoordinator lifecycle, SteamCmdSession steam, IHostApplicationLifetime lifetime) =>
        {
            if (LifecycleOwnsServer(await lifecycle.GetStatusAsync()))
                return Results.Json(new { error = "Stop or cancel the game server before restarting the panel" }, statusCode: 409);
            if (runtime.IsMaintenanceBusy || steam.IsRunning)
                return Results.Json(new { error = "Wait for SteamCMD and maintenance tasks to finish" }, statusCode: 409);
            var auth = await store.GetPanelAuthAsync(cfg);
            if (!PasswordHasher.Verify(req.CurrentPassword, auth.PasswordSalt, auth.PasswordHash))
                return Results.Json(new { error = "Current password is incorrect" }, statusCode: 400);

            // Exits the process only; podman's `restart: unless-stopped` policy brings the container straight
            // back up. No volumes are touched, so mods, config, and SQLite state survive untouched.
            _ = Task.Run(async () =>
            {
                await Task.Delay(750);
                lifetime.StopApplication();
            });
            return Results.Json(new { accepted = true, message = "Panel is restarting. This takes a few seconds." }, statusCode: StatusCodes.Status202Accepted);
        });

        api.MapPost("/system/factory-reset", async (FactoryResetRequest req, RuntimeState runtime, ServerLifecycleCoordinator lifecycle, SteamCmdSession steam, IHostApplicationLifetime lifetime) =>
        {
            if (LifecycleOwnsServer(await lifecycle.GetStatusAsync()))
                return Results.Json(new { error = "Stop or cancel the game server before factory reset" }, statusCode: 409);
            if (runtime.IsMaintenanceBusy || steam.IsRunning)
                return Results.Json(new { error = "Wait for SteamCMD and maintenance tasks to finish" }, statusCode: 409);
            var auth = await store.GetPanelAuthAsync(cfg);
            if (!PasswordHasher.Verify(req.CurrentPassword, auth.PasswordSalt, auth.PasswordHash))
                return Results.Json(new { error = "Current password is incorrect" }, statusCode: 400);
            if (!string.Equals(req.Confirmation, FactoryResetExecutor.Confirmation, StringComparison.Ordinal))
                return Results.Json(new { error = $"Confirmation must be exactly: {FactoryResetExecutor.Confirmation}" }, statusCode: 400);

            await FactoryResetExecutor.PrepareAsync(cfg.Arma3Dir);
            _ = Task.Run(async () =>
            {
                await Task.Delay(750);
                lifetime.StopApplication();
            });
            return Results.Json(new
            {
                accepted = true,
                message = "Factory reset queued. The API will restart, erase all persistent volume contents, and initialize clean storage."
            }, statusCode: StatusCodes.Status202Accepted);
        });
        
        api.MapPost("/steamcmd/factory-reset", (RuntimeState runtime) =>
        {
            SteamCmdSession.ResetCache();
            if (!runtime.RunTask(paths.SteamCmd, ["+quit"], "steamcmd-factory-reset"))
                return Results.Json(new { error = "SteamCMD factory reset is already running" }, statusCode: 409);
            return Results.Json(new { ok = true, message = "SteamCMD reset started" });
        });
        
        api.MapGet("/steamcmd/login", async (SteamCmdSession steam) => Results.Json(await steam.PublicStateAsync(true)));
        api.MapPost("/steamcmd/login/start", async (SteamLoginRequest req, SteamCmdSession steam) =>
        {
            await steam.StartAsync(req.Username, req.Password);
            await store.SaveSteamAuthAsync(req.Username);
            return Results.Json(await steam.PublicStateAsync(true));
        });
        api.MapPost("/steamcmd/login/input", async (SteamInputRequest req, SteamCmdSession steam) =>
        {
            steam.Write(req.Input);
            return Results.Json(new { ok = true });
        });
        api.MapPost("/steamcmd/login/cancel", (SteamCmdSession steam) =>
        {
            steam.Cancel();
            return Results.Json(new { ok = true });
        });
        
    }

    // Read-only listing used only when a directory hasn't been indexed yet (startup race, or a just-invalidated
    // upload target). Never writes to file_index — the watchdog is the sole writer to avoid write contention.
    static FileItem[] LiveListFallback(string dir, string arma3Dir) =>
        Directory.EnumerateFileSystemEntries(dir).Select(p =>
        {
            var info = new FileInfo(p);
            var isDir = Directory.Exists(p);
            return new FileItem(Path.GetFileName(p), PathGuard.Relative(arma3Dir, p), isDir, isDir ? 0 : info.Length, info.LastWriteTimeUtc);
        }).Where(i => !ProtectedFiles.IsProtected(i.Path)).OrderByDescending(i => i.IsDir).ThenBy(i => i.Name).ToArray();

    const string SteamFlowKey = "steamFlowStartedAt";

    static string RetryText(TimeSpan wait)
    {
        var minutes = (int)Math.Ceiling(wait.TotalMinutes);
        return minutes <= 1 ? "1 minute" : $"{minutes} minutes";
    }

    static bool IsAuthed(HttpContext http, AppConfig cfg) =>
        http.Session.GetString("authenticated") == "true" &&
        SessionProof.Verify(cfg.SessionSecret, http.Session.GetString("authProof"));

    static string LogicalOperator(HttpContext http)
    {
        var steamId = http.Session.GetString("steamId");
        return !string.IsNullOrWhiteSpace(steamId)
            ? $"steam:{steamId}"
            : http.Session.GetString("authMethod") ?? "panel";
    }

    static bool LifecycleOwnsServer(ServerLifecycleStatus status) => status.Phase is not ("stopped" or "faulted");

    /// <summary>
    /// Removing mod files under a running (or starting) server can crash the mission, so it needs the server stopped.
    /// Installing new mods stays allowed: it only adds folders the running server does not use.
    /// </summary>
    static async Task<IResult?> ServerBlocksModRemovalAsync(ServerLifecycleCoordinator lifecycle) =>
        LifecycleOwnsServer(await lifecycle.GetStatusAsync())
            ? Results.Json(new
            {
                error = "Stop the game server before removing or renaming mods. Deleting files a running server uses can crash the mission.",
                code = "server_running"
            }, statusCode: 409)
            : null;

    /// <summary>True for an "@..." folder (or anything inside one), the Workshop downloads, or a folder that contains them.</summary>
    static bool IsModPath(AppConfig cfg, string fullPath)
    {
        var relative = PathGuard.Relative(cfg.Arma3Dir, fullPath);
        if (relative.Split('/')[0].StartsWith('@')) return true;
        var contentRoot = WorkshopStorage.ContentRoot(cfg);
        return PathGuard.IsSameOrInside(fullPath, contentRoot) || PathGuard.IsSameOrInside(contentRoot, fullPath);
    }
    
    static async ValueTask<object?> AuthFilter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var cfg = http.RequestServices.GetRequiredService<AppConfig>();
        if (!IsAuthed(http, cfg)) return Results.Json(new { error = "Unauthorized" }, statusCode: 401);
        return await next(ctx);
    }
    
    static string BaseUrl(HttpContext http, AppConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.BaseUrl)) return cfg.BaseUrl;
        var proto = http.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? http.Request.Scheme;
        var host = http.Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? http.Request.Host.ToString();
        return $"{proto}://{host}";
    }
    
    static string? ResolvedSteamUser(AppConfig cfg, SteamAuth? auth) =>
        !string.IsNullOrWhiteSpace(cfg.SteamUser) && cfg.SteamUser != "anonymous" ? cfg.SteamUser : auth?.Username;
    
    static IResult SteamLoginRequired(string? username) => Results.Json(new
    {
        error = "SteamCMD login required before installing server files or mods.",
        code = "steam_login_required",
        username
    }, statusCode: 409);
    
    static string[] SteamArgs(AppConfig cfg, SteamAuth? auth, params string[] tail)
    {
        var user = ResolvedSteamUser(cfg, auth);
        if (string.IsNullOrWhiteSpace(user)) throw new InvalidOperationException("Steam credentials required");
        var args = new List<string> { "+login", user };
        if (!string.IsNullOrWhiteSpace(cfg.SteamPass)) args.Add(cfg.SteamPass);
        args.AddRange(tail);
        return args.ToArray();
    }
    
    static string[] ServerUpdateArgs(AppConfig cfg, StartupSettings startup)
    {
        var args = new List<string> { "+app_update", "233780" };
        args.Add("validate");
        args.AddRange(CommandBuilder.SplitArgs(startup.SteamCmdFlags));
        return args.ToArray();
    }
    
    static string[] CreatorDlcDownloadArgs(AppConfig cfg)
    {
        var args = new List<string> { "+app_update", "233780", "-beta", "creatordlc", "validate" };
        foreach (var appId in cfg.CreatorDlcAppIds)
        {
            args.AddRange(["+app_update", appId, "validate"]);
        }
        return args.ToArray();
    }

    static List<PresetMod> WithInstallStatus(AppConfig cfg, IEnumerable<PresetMod> mods) => mods
        .Where(mod => Regex.IsMatch(mod.WorkshopId ?? "", @"^\d+$"))
        .GroupBy(mod => mod.WorkshopId)
        .Select(group => group.First() with { Installed = WorkshopStorage.IsInstalled(cfg, group.Key) })
        .ToList();

    static async Task<IResult> QueueWorkshopModsAsync(AppConfig cfg, SqliteStore store, ServerPaths paths, RuntimeState runtime, ModJobRegistry jobs, IEnumerable<PresetMod> requested)
    {
        var mods = WithInstallStatus(cfg, requested);
        if (mods.Count == 0) return Results.Json(new { error = "No valid Workshop IDs" }, statusCode: 400);

        var installed = mods.Where(mod => mod.Installed).ToList();
        if (installed.Count > 0) await FinalizeWorkshopModsAsync(cfg, store, installed);
        var missing = mods.Where(mod => !mod.Installed).ToList();
        if (missing.Count == 0) return Results.Json(new { ok = true, queued = 0, alreadyQueued = 0, alreadyInstalled = installed.Count });

        var auth = await store.GetSteamAuthAsync();
        var user = ResolvedSteamUser(cfg, auth);
        if (!SteamCmdSession.HasCachedLogin(user)) return SteamLoginRequired(user);

        // Ids already queued or downloading are skipped, so a double click or a second tab cannot queue them twice.
        var accepted = jobs.TryQueue(missing, "install");
        if (accepted.Count > 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var failed = await DownloadWorkshopModsWithRetriesAsync(cfg, store, paths, runtime, auth, accepted, "mods:batch", jobs);
                    if (failed.Count > 0) runtime.Push("stderr", $"Workshop mods failed after retries: {string.Join(", ", failed.Select(mod => mod.WorkshopId))}");
                }
                catch (Exception exception)
                {
                    jobs.FailActive(accepted.Select(mod => mod.WorkshopId), $"The download stopped unexpectedly: {exception.Message}");
                    runtime.Push("stderr", $"Workshop download failed: {exception.Message}");
                }
            });
        }
        return Results.Json(new { ok = true, queued = accepted.Count, alreadyQueued = missing.Count - accepted.Count, alreadyInstalled = installed.Count });
    }
    
    static async Task<int> FinalizeWorkshopModsAsync(AppConfig cfg, SqliteStore store, IEnumerable<PresetMod> mods)
    {
        var completed = 0;
        foreach (var mod in mods
            .Where(m => Regex.IsMatch(m.WorkshopId ?? "", @"^\d+$"))
            .GroupBy(m => m.WorkshopId)
            .Select(g => g.First()))
        {
            var source = WorkshopStorage.Source(cfg, mod.WorkshopId);
            if (!Directory.Exists(source)) continue;
            var path = WorkshopStorage.EnsureReference(cfg, mod.WorkshopId);
            await store.UpsertModAsync(new Mod(Guid.NewGuid().ToString("n"), string.IsNullOrWhiteSpace(mod.Name) ? $"@{mod.WorkshopId}" : mod.Name, path, true, mod.WorkshopId));
            completed++;
        }
        WorkshopStorage.RepairDuplicates(cfg);
        await store.NormalizeWorkshopModPathsAsync(cfg);
        if (completed > 0)
        {
            // One completion event per batch: force only affected File Manager listings to read live once.
            await store.InvalidateFileIndexDirAsync("");
            await store.InvalidateFileIndexDirAsync("steamapps/workshop/content/107410");
        }
        return completed;
    }

    static async Task<List<PresetMod>> DownloadWorkshopModsWithRetriesAsync(
        AppConfig cfg, SqliteStore store, ServerPaths paths, RuntimeState runtime, SteamAuth? auth,
        IReadOnlyCollection<PresetMod> requested, string kind, IModJobTracker? jobs = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mods = requested.GroupBy(mod => mod.WorkshopId).Select(group => group.First()).ToList();
        var ids = mods.Select(mod => mod.WorkshopId).ToList();
        var delays = new[] { 2, 5, 15 };
        var maxAttempts = delays.Length + 1;
        try
        {
            var initial = await runtime.RunTaskCaptureAsync(paths.SteamCmd, WorkshopDownloadArgs(cfg, auth, mods), $"{kind}:{mods.Count}",
                onStart: () => jobs?.MarkDownloading(ids));
            cancellationToken.ThrowIfCancellationRequested();
            var failed = FailedWorkshopMods(cfg, mods, initial);
            var reasons = WorkshopFailureReasons(initial);
            var succeeded = mods.Where(mod => failed.All(item => item.WorkshopId != mod.WorkshopId)).ToList();
            await FinalizeWorkshopModsAsync(cfg, store, succeeded);
            jobs?.MarkDone(succeeded.Select(mod => mod.WorkshopId));
            // Retries run one mod at a time; the ones waiting their turn must not keep showing "Downloading".
            foreach (var mod in failed)
            {
                reasons.TryGetValue(mod.WorkshopId, out var firstReason);
                jobs?.MarkRetrying(mod.WorkshopId, 2, maxAttempts, firstReason);
            }

            var remaining = new List<PresetMod>();
            foreach (var mod in failed)
            {
                var downloaded = false;
                reasons.TryGetValue(mod.WorkshopId, out var reason);
                for (var attempt = 0; attempt < delays.Length; attempt++)
                {
                    jobs?.MarkRetrying(mod.WorkshopId, attempt + 2, maxAttempts, reason);
                    runtime.Push("system", $"Workshop {mod.WorkshopId} retry {attempt + 1}/{delays.Length} in {delays[attempt]}s");
                    await Task.Delay(TimeSpan.FromSeconds(delays[attempt]), cancellationToken);
                    var result = await runtime.RunTaskCaptureAsync(paths.SteamCmd, WorkshopDownloadArgs(cfg, auth, [mod]), $"{kind}:retry:{mod.WorkshopId}:{attempt + 1}",
                        onStart: () => jobs?.MarkDownloadingAgain(mod.WorkshopId));
                    cancellationToken.ThrowIfCancellationRequested();
                    if (FailedWorkshopMods(cfg, [mod], result).Count != 0)
                    {
                        if (WorkshopFailureReasons(result).TryGetValue(mod.WorkshopId, out var latest)) reason = latest;
                        continue;
                    }
                    await FinalizeWorkshopModsAsync(cfg, store, [mod]);
                    jobs?.MarkDone([mod.WorkshopId]);
                    runtime.Push("system", $"Workshop {mod.WorkshopId} downloaded successfully after retry {attempt + 1}");
                    downloaded = true;
                    break;
                }
                if (!downloaded)
                {
                    remaining.Add(mod);
                    jobs?.MarkFailed(mod.WorkshopId, WorkshopFailureMessage(reason, maxAttempts));
                }
            }
            return remaining;
        }
        catch (OperationCanceledException)
        {
            jobs?.FailActive(ids, "Cancelled before it finished.");
            throw;
        }
        catch (Exception exception)
        {
            // Any failure must release the jobs: an entry stuck "downloading" blocks removing that mod (409 mod_busy).
            jobs?.FailActive(ids, $"The download stopped unexpectedly: {exception.Message}");
            throw;
        }
    }

    static string[] WorkshopDownloadArgs(AppConfig cfg, SteamAuth? auth, IEnumerable<PresetMod> mods)
    {
        var args = new List<string> { "+force_install_dir", cfg.Arma3Dir };
        args.AddRange(SteamArgs(cfg, auth));
        foreach (var mod in mods) args.AddRange(["+workshop_download_item", "107410", mod.WorkshopId, "validate"]);
        args.Add("+quit");
        return args.ToArray();
    }

    static List<PresetMod> FailedWorkshopMods(AppConfig cfg, IEnumerable<PresetMod> mods, TaskRunResult result)
    {
        var text = string.Join('\n', result.Output);
        var failedIds = Regex.Matches(text, @"Download item\s+(\d+)\s+failed", RegexOptions.IgnoreCase)
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var globalFailure = result.ExitCode != 0 && failedIds.Count == 0;
        return mods.Where(mod => globalFailure || failedIds.Contains(mod.WorkshopId) || !Directory.Exists(WorkshopStorage.Source(cfg, mod.WorkshopId))).ToList();
    }

    /// <summary>
    /// Pre-start update check: mods that failed but are already on disk are "stale" (start anyway, warn); mods with
    /// no files at all are "not installed" (the start must stop).
    /// </summary>
    public static (List<PresetMod> NotInstalled, List<PresetMod> Stale) SplitStartupFailures(AppConfig cfg, IEnumerable<PresetMod> failed)
    {
        var list = failed.ToList();
        return (
            list.Where(mod => !WorkshopStorage.IsInstalled(cfg, mod.WorkshopId)).ToList(),
            list.Where(mod => WorkshopStorage.IsInstalled(cfg, mod.WorkshopId)).ToList());
    }

    /// <summary>SteamCMD's own reason per item, from lines like "ERROR! Download item 123 failed (Timeout).".</summary>
    public static Dictionary<string, string> WorkshopFailureReasons(TaskRunResult result)
    {
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Regex.Matches(string.Join('\n', result.Output), @"Download item\s+(\d+)\s+failed\s*\(([^)\r\n]*)\)", RegexOptions.IgnoreCase))
            reasons[match.Groups[1].Value] = match.Groups[2].Value.Trim();
        return reasons;
    }

    /// <summary>Turns SteamCMD's terse reason into something an admin can act on.</summary>
    public static string WorkshopFailureMessage(string? reason, int attempts)
    {
        var hint = reason?.ToLowerInvariant() switch
        {
            null or "" => "SteamCMD gave no reason. Check Server Logs.",
            var r when r.Contains("timeout") => "Steam timed out. Try again later.",
            var r when r.Contains("no subscription") || r.Contains("access denied") =>
                "This Steam account can't download it. The item may be private, removed, or need a game or DLC the account doesn't own.",
            var r when r.Contains("disk") || r.Contains("space") => "Not enough disk space.",
            _ => $"SteamCMD said: {reason}.",
        };
        return $"Download failed after {attempts} attempts. {hint}";
    }

    static async Task<List<string>> StreamUploadsAsync(HttpRequest request, string target)
    {
        var mediaType = MediaTypeHeaderValue.Parse(request.ContentType!);
        var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!;
        var reader = new MultipartReader(boundary, request.Body);
        var uploaded = new List<string>();
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(request.HttpContext.RequestAborted)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || !disposition.IsFileDisposition()) continue;
            var encodedName = disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName;
            var name = Path.GetFileName(HeaderUtilities.RemoveQuotes(encodedName).Value);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (ProtectedFiles.IsProtected(name)) throw new BadHttpRequestException("Protected file", StatusCodes.Status403Forbidden);

            var destination = Path.Combine(target, name);
            var temporary = Path.Combine(target, $".a3mgr-upload-{Guid.NewGuid():N}");
            try
            {
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await section.Body.CopyToAsync(output, request.HttpContext.RequestAborted);
                File.Move(temporary, destination, true);
                uploaded.Add(name);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        return uploaded;
    }

    // Fast checks (binary present, Steam login cached) run synchronously so bad requests still fail fast.
    // The slow part — Workshop mod update/download, which can run for minutes — moves to a background task
    // so the HTTP request returns immediately instead of blocking until it's done. Previously the whole
    // sequence ran inline, and browsers/reverse proxies would drop the connection (499) long before it
    // finished, making the panel look hung even though the start was still progressing server-side.
    static async Task<IResult> StartServerAsync(
        AppConfig cfg,
        ServerPaths paths,
        SqliteStore store,
        RuntimeState runtime,
        ServerLifecycleCoordinator lifecycle,
        PlayerActivityService activity,
        ModJobRegistry jobs,
        bool restart = false)
    {
        var startup = await store.GetStartupAsync(paths, cfg);
        var bin = Path.Combine(cfg.Arma3Dir, startup.ServerBinary);
        if (!cfg.MockServer && !File.Exists(bin))
            return Results.Json(new { error = "Server binary not found. Please install the server first." }, statusCode: 400);

        var workshopMods = await store.GetActiveWorkshopModsAsync();
        SteamAuth? auth = null;
        if (workshopMods.Count > 0)
        {
            auth = await store.GetSteamAuthAsync();
            var user = ResolvedSteamUser(cfg, auth);
            if (!SteamCmdSession.HasCachedLogin(user)) return SteamLoginRequired(user);
        }

        var reservation = restart
            ? await lifecycle.TryBeginRestartAsync()
            : await lifecycle.TryBeginStartAsync();
        if (!reservation.Accepted || reservation.OperationId is null)
            return Results.Json(new
            {
                error = restart ? "Server cannot be restarted in its current state" : "A server start or active session already exists",
                code = "server_lifecycle_conflict",
                status = reservation.Status
            }, statusCode: 409);

        var operationId = reservation.OperationId;
        lifecycle.QueueStart(operationId, async cancellationToken =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (workshopMods.Count > 0)
            {
                if (!await lifecycle.SetStartStageAsync(operationId, "preparing", "updating_mods"))
                    throw new OperationCanceledException(cancellationToken);
                runtime.Push("system", $"Checking updates for {workshopMods.Count} active Workshop mods before server start");
                var checking = workshopMods.Select(mod => new PresetMod(mod.Name, mod.WorkshopId!)).ToList();
                // Mods the admin is already installing keep their own job entry; this check still makes sure they
                // are on disk before launch, but only reports progress for the entries it registered itself.
                var tracker = jobs.Scoped(jobs.TryQueue(checking, "startup-check").Select(mod => mod.WorkshopId));
                var failed = await DownloadWorkshopModsWithRetriesAsync(cfg, store, paths, runtime, auth, checking, "mods:startup-check", tracker, cancellationToken);

                // A mod that is already on disk but could not be checked for updates (Steam down, item removed from
                // the Workshop, ...) must not block the server: start with the installed version and warn. Only
                // mods with no files at all still stop the start.
                var (notInstalled, stale) = SplitStartupFailures(cfg, failed);
                foreach (var mod in stale)
                    tracker.MarkFailed(mod.WorkshopId, "Couldn't check for updates. The server uses the version already installed.");
                if (notInstalled.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"These active Workshop mods aren't installed and couldn't be downloaded: {string.Join(", ", notInstalled.Select(mod => $"{mod.Name} ({mod.WorkshopId})"))}. " +
                        "Turn them off on the Mods page or try again. Details are in Server Logs.");
                }
                runtime.Push(stale.Count > 0 ? "stderr" : "system", stale.Count > 0
                    ? $"Couldn't check updates for {string.Join(", ", stale.Select(mod => mod.WorkshopId))}. Starting with the installed version."
                    : "Active Workshop mods are current and storage is optimized");
            }
            else
            {
                WorkshopStorage.RepairDuplicates(cfg);
                await store.NormalizeWorkshopModPathsAsync(cfg);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!await lifecycle.SetStartStageAsync(operationId, "preparing", "configuring"))
                throw new OperationCanceledException(cancellationToken);
            var mods = (await store.GetActiveCreatorDlcPathsAsync(cfg)).Concat(await store.GetActiveModsAsync()).ToList();
            if (startup.LowerCaseMods)
            {
                var lowercased = ModFileRepair.MakeLowercase(mods);
                if (lowercased > 0) runtime.Push("system", $"Repaired {lowercased} uppercase mod file/folder names before start");
            }
            await ServerCfgWriter.ApplyAsync(startup);
            await BattlEyeConfigWriter.ApplyAsync(startup, cfg);
            var instrumentation = await ServerCfgInstrumentation.ApplyAsync(startup.ServerCfg);
            activity.ReportInstrumentation(instrumentation);
            activity.ConfigureForRun(!startup.DisableBattleEye);
            if (!instrumentation.Complete)
                runtime.Push("stderr", $"Player tracking is partial: {string.Join("; ", instrumentation.Errors)}");
            cancellationToken.ThrowIfCancellationRequested();
            await lifecycle.LaunchAsync(operationId, bin, CommandBuilder.Args(paths, startup, mods), cfg.Arma3Dir, startup.ProfilesDir);

            if (startup.HeadlessClients > 0)
            {
                await Task.Delay(3000, cancellationToken);
                for (var i = 1; i <= startup.HeadlessClients; i++)
                {
                    var hcProfileDir = Path.Combine(startup.ProfilesDir, $"hc{i}");
                    Directory.CreateDirectory(hcProfileDir);
                    lifecycle.StartHeadlessClient(bin, CommandBuilder.HeadlessClientArgs(paths, startup, mods, i, hcProfileDir), cfg.Arma3Dir, i);
                }
            }
        });

        return Results.Json(new { accepted = true, checkedMods = workshopMods.Count, status = reservation.Status }, statusCode: StatusCodes.Status202Accepted);
    }
}
