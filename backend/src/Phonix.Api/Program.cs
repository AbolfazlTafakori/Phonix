using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Phonix.Api.Data;
using Phonix.Api.Security;
using Phonix.Api.Services;
using Serilog;
using Serilog.Formatting.Compact;

// Logs live beside the data store so one volume holds state + diagnostics; overridable on the server.
var logDir = Environment.GetEnvironmentVariable("PHONIX_LOG_DIR")
    ?? Phonix.Api.PersistentPaths.Combine("logs");
Directory.CreateDirectory(logDir);

// Bootstrap logger so even failures during startup land in the console.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Structured logging: console (captured by systemd's journal on the server) + rolling daily JSON files.
    builder.Host.UseSerilog((context, services, config) => config
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .WriteTo.Console()
        .WriteTo.File(
            new CompactJsonFormatter(),
            Path.Combine(logDir, "phonix-.log"),
            rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: 31,
            fileSizeLimitBytes: 50_000_000,
            rollOnFileSizeLimit: true,
            shared: true));

    // Add services to the container.

    builder.Services.AddControllers(options =>
    {
        // Auto-records every mutating staff request into the admin audit trail (see AuditActionFilter).
        options.Filters.Add<AuditActionFilter>();
    }).AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen();
    // Persistence: SQLite is the live store, exposed through the IDataStore abstraction every
    // controller/service depends on. It is durable on COMMIT (WAL), so there is no separate flush worker; the
    // legacy JSON StoreData survives only as the one-time bootstrap seed source (see the block after Build()).
    builder.Services.AddSingleton<SqliteDataStore>();
    builder.Services.AddSingleton<IDataStore>(sp => sp.GetRequiredService<SqliteDataStore>());
    // Audit trail lives in its OWN store/file (audit_store.json) so it never bloats the main store.json.
    // Registered as a singleton (shared state) with a dedicated background flusher on its own schedule.
    builder.Services.AddSingleton<AuditStore>();
    builder.Services.AddHostedService<AuditPersistenceWorker>();
    // The record of outbound email keeps its own file for the same reason the audit trail does: it is
    // high-volume and disposable, so it never touches the main store, its backups or the cluster link.
    builder.Services.AddSingleton<EmailLogStore>();
    builder.Services.AddHostedService<EmailLogPersistenceWorker>();
    builder.Services.AddSingleton<IEmailSender, EmailSender>();
    builder.Services.AddSingleton<IUserMailer, UserMailer>();
    // The automatic card-to-card gateway: the client that reserves payment links, and the sweep that asks
    // it about payments whose confirmation never reached us.
    builder.Services.AddSingleton<IResidGateway, ResidGateway>();
    builder.Services.AddHostedService<ResidReconcileWorker>();
    // Reading the shop's INBOUND mailbox. Stateless — it opens a connection per call — so a singleton is
    // just a cheap way to avoid rebuilding it, not shared state.
    builder.Services.AddSingleton<IMailboxService, MailboxService>();
    // Signs in to the owner-configured Xray panels (Sanaei/3x-ui) to test connectivity and, later, provision
    // the accounts customers buy. Stateless — a fresh cookie jar per call — so a singleton is just reuse.
    builder.Services.AddSingleton<IV2RayPanelConnector, V2RayPanelConnector>();
    // Same job against the owner's W-UI (WireGuard/AmneziaWG/OpenVPN) panels.
    builder.Services.AddSingleton<IWireGuardPanelConnector, WireGuardPanelConnector>();
    builder.Services.AddHttpClient();
    // Live USDT→Toman rate for USD-priced products: one instance serves both the background refresher and
    // the controllers that read/refresh the rate.
    builder.Services.AddSingleton<CatalogCache>();
    builder.Services.AddSingleton<UsdRateService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<UsdRateService>());
    builder.Services.AddSingleton<ITelegramBackupSender, TelegramBackupSender>();
    builder.Services.AddHostedService<TelegramBackupWorker>();
    builder.Services.AddSingleton<ITelegramAlertSender, TelegramAlertSender>();
    // Shared by every path that confirms a payment (checkout, receipts page, transactions page, receipt bot)
    // and by the orders bot's approve button, so the stock pool has exactly one way to deliver.
    builder.Services.AddSingleton<ISeatRosterService, SeatRosterService>();
    builder.Services.AddSingleton<IStockFulfillmentService, StockFulfillmentService>();
    // V2Ray purchases are provisioned on the panel out of band, so an unreachable server never blocks an
    // approval; the worker sweeps approved orders and retries until the account exists.
    builder.Services.AddSingleton<IV2RayFulfillmentService, V2RayFulfillmentService>();
    builder.Services.AddHostedService<V2RayProvisionWorker>();
    // Once provisioned, each account is watched: the customer is warned before its time or its traffic runs
    // out, and an account whose TIME lapsed without a renewal is cleared off the panel after the grace period.
    builder.Services.AddHostedService<V2RayMonitorWorker>();
    // The same three pieces for the W-UI (WireGuard) panels.
    builder.Services.AddSingleton<IWireGuardFulfillmentService, WireGuardFulfillmentService>();
    builder.Services.AddHostedService<WireGuardProvisionWorker>();
    builder.Services.AddHostedService<WireGuardMonitorWorker>();
    // Deposit-receipt review over Telegram: pushes new receipts to the admin chat with approve/reject
    // buttons and long-polls for the admin's decision, applying it through the same store path the panel uses.
    builder.Services.AddSingleton<ITelegramReceiptService, TelegramReceiptService>();
    builder.Services.AddHostedService<TelegramReceiptWorker>();
    // The orders bot is a separate bot in a separate group, so it polls on its own worker.
    builder.Services.AddSingleton<ITelegramOrderService, TelegramOrderService>();
    builder.Services.AddHostedService<TelegramOrderWorker>();
    // The customer bot: customers link their account and get their account mail in Telegram too.
    builder.Services.AddSingleton<ITelegramCustomerBot, TelegramCustomerBot>();
    builder.Services.AddHostedService<TelegramCustomerBotWorker>();
    // The support bot: tickets and live chat are posted to a staff group and answered there by reply.
    builder.Services.AddSingleton<ITelegramSupportBot, TelegramSupportBot>();
    builder.Services.AddHostedService<TelegramSupportBotWorker>();
    // Honeypot IP bans live in memory (ephemeral, like sessions) so they never bloat store.json.
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<IpBanService>();
    builder.Services.AddSingleton<ICaptchaService, CaptchaService>();
    // Makes each TOTP code single-use and locks an ACCOUNT out after repeated wrong codes — neither of which
    // RFC 6238 or the per-IP rate limiter provides. Same memory-cache trust model as the IP bans above.
    builder.Services.AddSingleton<ITwoFactorGuard, TwoFactorGuard>();
    // Identity images (KYC docs, selfies, card photos) are stored outside the web root and only ever
    // streamed back through the authenticated, ownership-checked KYC/Cards download endpoints.
    builder.Services.AddSingleton<IFileStorageService, LocalFileStorageService>();
    // Signs the price a buyer was quoted when they committed to paying, so the order is filed at the amount
    // they actually saw and transferred rather than whatever the live USD rate says minutes later.
    builder.Services.AddSingleton<IPriceLock, PriceLock>();
    // Sends subscription renewal reminders (bell notification + HTML email) before time-based plans expire,
    // on an admin-configured threshold read dynamically each cycle.
    builder.Services.AddHostedService<SubscriptionExpiryWorker>();
    // Closes support tickets left without a message from either side for 24 hours (the customer can reopen
    // one by replying), so the open-ticket queue reflects conversations that are actually live.
    builder.Services.AddHostedService<TicketAutoCloseWorker>();
    // Read-only access to the Serilog output directory for the admin "system logs" page (list + download).
    builder.Services.AddSingleton(new LogFileService(logDir));
    // Background CPU sampler: one owner produces the rate, the dashboard endpoint reads it lock-free.
    builder.Services.AddSingleton<ServerMetricsCollector>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ServerMetricsCollector>());
    builder.Services.AddHealthChecks().AddCheck<StoreHealthCheck>("store");
    // Business-continuity clustering (Primary/Standby): inert unless PHONIX_CLUSTER_MODE is set — the admin
    // panel's Cluster Management page reads live status off the same instance the background loop updates.
    builder.Services.AddSingleton<ClusterSyncService>();
    builder.Services.AddSingleton<IClusterSyncService>(sp => sp.GetRequiredService<ClusterSyncService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ClusterSyncService>());

    // Stateless sessions: claims are encrypted into the httpOnly cookie and validated via a PERSISTED Data
    // Protection key ring (App_Data/keys), so logins survive a restart without an in-memory session table.
    var keysDir = Environment.GetEnvironmentVariable("PHONIX_KEYS_DIR")
        ?? Phonix.Api.PersistentPaths.Combine("keys");
    builder.Services.AddPhonixSessions(keysDir);

    builder.Services.AddAuthentication(TokenAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, TokenAuthenticationHandler>(TokenAuthenticationHandler.SchemeName, null);
    builder.Services.AddAuthorization();

    // JSON compresses to a fraction of its size, and the catalogue alone is ~500 KB raw — on a slow mobile
    // connection that is seconds per page. nginx only gzips text/html, so the API compresses its own JSON.
    // Levels measured on the real catalogue, written in slices the way a response is: "Fastest" Brotli barely
    // compresses it (~216 KB), while "Optimal" gives ~78 KB for ~4 ms — the same CPU. Brotli is what browsers ask for, so it
    // gets Optimal; gzip is only the fallback and stays at Fastest (~114 KB, ~3 ms).
    // HTTPS is on because the request arrives as https through the forwarded headers; see the UseWhen below
    // for what is kept out of it.
    builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
        options.Providers.Add<BrotliCompressionProvider>();
        options.Providers.Add<GzipCompressionProvider>();
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
    builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

    // throttle auth endpoints per client IP to blunt credential brute-forcing.
    const string authRateLimit = "auth";
    // Per-IP login/register attempts per minute. Configurable so test runs (which share one IP across many
    // cases) and high-traffic deployments can tune it; defaults to a tight 10 for abuse protection.
    var authPermitLimit = int.TryParse(Environment.GetEnvironmentVariable("PHONIX_AUTH_RATE_LIMIT"), out var apl) && apl > 0 ? apl : 10;
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        // baseline per-IP ceiling across the whole API to blunt scraping/abuse.
        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = 300,
                    QueueLimit = 0,
                }));
        options.AddPolicy(authRateLimit, context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = authPermitLimit,
                    QueueLimit = 0,
                }));
        // Discount-code preview never consumes a code and returns its exact amount, so it doubles as a free
        // oracle for enumerating active promo codes by brute force. The 300/min global limiter above still
        // applies on top of this, but budgets that across the whole API; this gives the one truly
        // guessable-secret endpoint its own tighter ceiling. Partitioned by IP (not user id) because the rate
        // limiter middleware runs before authentication in the pipeline, so no user claim is available yet.
        options.AddPolicy("discount-validate", context =>
            RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = 20,
                    QueueLimit = 0,
                }));
    });

    const string frontendCors = "frontend";
    // Allow the configured public frontend origin (PHONIX_FRONTEND_URL on the server) alongside the
    // local dev origins, so credentialed cookie auth works from the real domain in production.
    var corsOrigins = new List<string> { "http://localhost:3000", "http://localhost:3001" };
    var frontendOrigin = Environment.GetEnvironmentVariable("PHONIX_FRONTEND_URL")?.TrimEnd('/');
    if (!string.IsNullOrWhiteSpace(frontendOrigin) && !corsOrigins.Contains(frontendOrigin))
        corsOrigins.Add(frontendOrigin);
    builder.Services.AddCors(options =>
    {
        options.AddPolicy(frontendCors, policy => policy
            .WithOrigins(corsOrigins.ToArray())
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials());
    });

    var app = builder.Build();

    // ── One-time bootstrap migration: seed the SQLite store on first run ───────────────────────────────
    // If the database is empty, import the legacy JSON snapshot — the existing store.json if present, else the
    // built-in seed (categories, demo users, pricing). This reuses StoreData's load/seed logic verbatim, so a
    // deployment migrating off JSON keeps all its data and a brand-new install starts fully populated. The
    // production owner is (re)applied from the environment on every start, whether the store was empty or not.
    using (var scope = app.Services.CreateScope())
    {
        var sqlite = scope.ServiceProvider.GetRequiredService<SqliteDataStore>();

        // A Standby that has never bootstrapped must stay empty: its content comes from the Primary's
        // snapshot, not from local seed data. Seeding it here would leave the store non-empty, which is the
        // very condition the initial bootstrap waits on — the node would then sit forever with demo content
        // instead of the Primary's real data. Nothing else changes: standalone and Primary installs seed
        // exactly as before, and a Standby that has already bootstrapped never reaches this branch anyway.
        var awaitingFirstBootstrap =
            string.Equals(Environment.GetEnvironmentVariable("PHONIX_CLUSTER_MODE"), "standby", StringComparison.OrdinalIgnoreCase)
            && sqlite.GetClusterState().BootstrappedAtUtc is null;

        if (sqlite.IsEmpty() && !awaitingFirstBootstrap)
        {
            // A pre-SQLite install still has its store.json; import it once. A fresh install has nothing to
            // import and starts empty — the owner account created below is the way in, and the catalogue is
            // built from the panel rather than from demo content.
            if (LegacyJsonImport.Read(out var legacyPath) is { } legacy)
            {
                Log.Information("SQLite store is empty — importing the legacy JSON snapshot from {Path}.", legacyPath);
                sqlite.LoadSnapshot(legacy);
                sqlite.Save();
            }
            else
            {
                Log.Information("SQLite store is empty and no legacy snapshot was found — starting fresh.");
            }
        }
        else if (awaitingFirstBootstrap && sqlite.IsEmpty())
        {
            Log.Information("Standby has not bootstrapped yet — leaving the store empty so the initial snapshot can be pulled from the Primary.");
        }

        // The owner is still applied on a Standby: it is the only way in before the first snapshot lands,
        // and the Primary's own owner replaces it once that snapshot is restored.
        sqlite.EnsureOwnerFromEnvironment();
        var recoded = sqlite.MigrateLegacyUserCodes();
        if (recoded > 0)
            Log.Information("Rewrote {Count} legacy U-#### user codes to random numeric account ids.", recoded);
        var encrypted = sqlite.MigratePlaintextStockPasswords();
        if (encrypted > 0)
            Log.Information("Encrypted {Count} stock account password(s) that were still stored in plain text.", encrypted);
        var reimaged = sqlite.MigrateFigmaImagesToWebp();
        if (reimaged > 0)
            Log.Information("Repointed {Count} record(s) from the retired /figma PNG artwork to its WebP export.", reimaged);
    }

    // Behind a reverse proxy (nginx/Caddy terminating TLS), trust its X-Forwarded-* so the real client IP
    // (rate-limiting/logs/audit trail) and HTTPS scheme (Secure cookies) are accurate.
    //
    // SECURITY: only headers from EXPLICITLY trusted proxies are honoured. Trusting every upstream (the old
    // cleared KnownProxies/KnownNetworks) lets anyone able to reach the app port forge X-Forwarded-For and
    // spoof their client IP — poisoning the audit trail, evading the rate limiter, and forging honeypot
    // bans. Set PHONIX_TRUSTED_PROXIES to a comma/space-separated list of the reverse proxy IP(s).
    if (Environment.GetEnvironmentVariable("PHONIX_BEHIND_PROXY") == "true")
    {
        var fwd = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
            // Exactly one proxy hop is trusted; the entry it appended is the real client.
            ForwardLimit = 1,
        };
        fwd.KnownNetworks.Clear();
        fwd.KnownProxies.Clear();

        var trustedRaw = Environment.GetEnvironmentVariable("PHONIX_TRUSTED_PROXIES") ?? "";
        var trustedCount = 0;
        foreach (var entry in trustedRaw.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(entry, out var ip))
            {
                fwd.KnownProxies.Add(ip);
                trustedCount++;
            }
            else
            {
                Log.Warning("Ignoring invalid PHONIX_TRUSTED_PROXIES entry: {Entry}", entry);
            }
        }

        if (trustedCount == 0)
            Log.Warning("PHONIX_BEHIND_PROXY=true but no valid PHONIX_TRUSTED_PROXIES configured; " +
                        "X-Forwarded-* headers will be ignored and the direct connection IP used instead.");
        else
            Log.Information("Forwarded headers enabled for {Count} trusted proxy address(es).", trustedCount);

        app.UseForwardedHeaders(fwd);
    }

    // Temporary load-test telemetry: count in-flight requests for the diagnostics endpoint. Only wired when
    // PHONIX_ENABLE_DIAGNOSTICS=true, so production never pays for it. Registered first to wrap everything.
    if (string.Equals(Environment.GetEnvironmentVariable("PHONIX_ENABLE_DIAGNOSTICS"), "true", StringComparison.OrdinalIgnoreCase))
    {
        app.Use(async (context, next) =>
        {
            Phonix.Api.Controllers.InFlightRequestCounter.Increment();
            try { await next(); }
            finally { Phonix.Api.Controllers.InFlightRequestCounter.Decrement(); }
        });
    }

    // Resolved once (singleton): pushes operational alerts to Telegram when enabled.
    var alerts = app.Services.GetRequiredService<ITelegramAlertSender>();

    // Catch-all: log unhandled exceptions with full context and never leak internals to the client.
    app.Use(async (context, next) =>
    {
        try
        {
            await next();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Unhandled exception processing {Method} {Path}",
                context.Request.Method, context.Request.Path.Value);
            // Fire-and-forget so alerting never delays the response or throws from the error path; observe
            // any fault so it surfaces in the log instead of becoming an unobserved task exception.
            _ = alerts.SendAlertAsync($"🔴 خطای داخلی سرور در {context.Request.Method} {context.Request.Path.Value}")
                .ContinueWith(t => Log.Warning(t.Exception, "Failed to send error alert"),
                    TaskContinuationOptions.OnlyOnFaulted);
            if (!context.Response.HasStarted)
            {
                context.Response.Clear();
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                context.Response.ContentType = "application/json; charset=utf-8";
                await context.Response.WriteAsync("{\"error\":\"خطای داخلی سرور.\"}");
            }
        }
    });

    // Trap scanners hitting decoy admin/CMS paths and reject already-banned IPs. Runs after forwarded
    // headers (real client IP) and before routing so banned traffic never touches the app.
    app.UseMiddleware<HoneypotMiddleware>();

    // One structured summary line per request (method, path, status, duration), enriched with caller identity.
    app.UseSerilogRequestLogging(options =>
    {
        options.EnrichDiagnosticContext = (diag, http) =>
        {
            diag.Set("ClientIp", http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            var userId = http.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrEmpty(userId)) diag.Set("UserId", userId);
        };
    });

    // baseline security headers on every response (defense in depth alongside the frontend headers).
    app.Use(async (context, next) =>
    {
        var headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        await next();
    });

    // Only reads, and never the auth endpoints. Compressing a response that carries a secret next to input
    // an attacker controls is what BREACH measures; reads of catalogue and account data are where the bytes
    // are, while auth responses are small and the ones most worth keeping out of it.
    app.UseWhen(
        context => (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
                   && !context.Request.Path.StartsWithSegments("/api/auth"),
        branch => branch.UseResponseCompression());

    // Configure the HTTP request pipeline.
    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI();
    }
    // HTTPS redirect/HSTS only when TLS is actually terminated for the app (set PHONIX_FORCE_HTTPS=true
    // once a TLS proxy is in front). The default HTTP-only container deploy stays clean without it.
    else if (Environment.GetEnvironmentVariable("PHONIX_FORCE_HTTPS") == "true")
    {
        app.UseHsts();
        app.UseHttpsRedirection();
    }

    app.UseRouting();
    app.UseCors(frontendCors);

    // double-submit CSRF guard: cookie-authenticated unsafe requests must echo the CSRF
    // cookie in a header. Bearer-header clients are CSRF-immune and skip this.
    var csrfExemptPaths = new[] { "/api/auth/login", "/api/auth/register", "/api/auth/forgot" };
    app.Use(async (context, next) =>
    {
        var method = context.Request.Method;
        var unsafeMethod = HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
            || HttpMethods.IsDelete(method) || HttpMethods.IsPatch(method);
        var cookieAuth = context.Request.Cookies.ContainsKey(AuthCookies.Token)
            && string.IsNullOrEmpty(context.Request.Headers.Authorization);
        // unauthenticated entry points don't act on an existing session, so they don't need CSRF
        // (and a stale token cookie shouldn't be able to block re-login).
        var exempt = csrfExemptPaths.Contains(context.Request.Path.Value, StringComparer.OrdinalIgnoreCase);
        if (unsafeMethod && cookieAuth && !exempt)
        {
            var cookieCsrf = context.Request.Cookies[AuthCookies.Csrf];
            var headerCsrf = context.Request.Headers[AuthCookies.CsrfHeader].ToString();
            if (string.IsNullOrEmpty(cookieCsrf) || !CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(cookieCsrf), System.Text.Encoding.UTF8.GetBytes(headerCsrf)))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("درخواست نامعتبر (CSRF).");
                return;
            }
        }
        await next();
    });

    // Cluster write-gate: when this node is running Standby/Recovering, only the currently-Primary node may
    // accept BUSINESS writes (orders, products, settings, admin/financial operations) — those return 503 so
    // clients retry against the Primary. Everything else stays reachable:
    //   • reads (non-mutating verbs) always pass;
    //   • the cluster-management/node-to-node routes (/api/cluster) so the panel stays usable and sync works;
    //   • /health for liveness;
    //   • /api/auth — login, register, password reset, email verification, 2FA and session/logout — MUST keep
    //     working on a Standby so staff and customers can still authenticate during failover (Fix 2). These
    //     writes are safe on a Standby because it holds a disjoint id band (Fix 1), so any row it creates can
    //     never collide with the Primary's and converges cleanly once the peer returns.
    // A no-op when clustering isn't configured (Role stays Standalone), so a normal single-server install is
    // unaffected.
    var clusterExemptPaths = new[] { "/api/cluster", "/api/auth", "/health" };
    app.Use(async (context, next) =>
    {
        var method = context.Request.Method;
        var mutating = HttpMethods.IsPost(method) || HttpMethods.IsPut(method)
            || HttpMethods.IsDelete(method) || HttpMethods.IsPatch(method);
        var path = context.Request.Path.Value ?? "";
        // Matched on whole path segments, not as a bare prefix: a plain StartsWith would also exempt any
        // future route that merely begins with these strings (/api/authors, /api/clusters-report, …), which
        // would silently make it writable on a Standby. The exemption has to stay limited to the routes it
        // was reasoned about.
        var exempt = clusterExemptPaths.Any(p =>
            path.Equals(p, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(p + "/", StringComparison.OrdinalIgnoreCase));
        if (mutating && !exempt)
        {
            var cluster = context.RequestServices.GetRequiredService<Phonix.Api.Services.IClusterSyncService>();
            if (cluster.Role is Phonix.Api.Models.ClusterRole.Standby or Phonix.Api.Models.ClusterRole.Recovering)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsync("این سرور در حال حاضر Standby است و درخواست‌های نوشتنی را نمی‌پذیرد.");
                return;
            }
        }
        await next();
    });

    app.UseRateLimiter();

    app.UseAuthentication();
    app.UseAuthorization();

    // Mandatory 2FA enrollment for staff (on by default; set PHONIX_REQUIRE_ADMIN_2FA=false to opt out).
    // Runs after auth so the user's identity/role and id claims are available to the gate.
    if (Environment.GetEnvironmentVariable("PHONIX_REQUIRE_ADMIN_2FA") != "false")
        app.UseMiddleware<TwoFactorSetupGate>();

    app.MapControllers();

    // Liveness/readiness for Docker healthchecks + external uptime monitors (anonymous, JSON).
    app.MapHealthChecks("/health", new HealthCheckOptions
    {
        ResponseWriter = async (ctx, report) =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsJsonAsync(new
            {
                status = report.Status.ToString(),
                checks = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
                totalDurationMs = report.TotalDuration.TotalMilliseconds,
            });
        },
    });

    Log.Information("Phonix API starting up (logs → {LogDir})", logDir);
    // Heads-up that the service (re)started — useful after a deploy or an unexpected restart.
    _ = alerts.SendAlertAsync("✅ سرور فونیکس راه‌اندازی شد.")
        .ContinueWith(t => Log.Warning(t.Exception, "Failed to send startup alert"),
            TaskContinuationOptions.OnlyOnFaulted);
    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Phonix API terminated unexpectedly");
}
finally
{
    Log.CloseAndFlush();
}

// Exposed so the test project can boot the app in-memory via WebApplicationFactory<Program>.
public partial class Program { }
