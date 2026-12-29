using FourCommas.Host.Components;
using FourCommas.Persistence;
using FourCommas.Persistence.Security;
using FourCommas.OfflineIntegration;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Net;

namespace FourCommas.Host;

public class Program
{
    public static async Task Main(string[] args)
    {
        using var instanceLock = LocalInstanceLock.Acquire();
        var builder = WebApplication.CreateBuilder(args);
        var port = LocalHostOptions.GetPort(builder.Configuration["LocalHost:Port"]);
        builder.WebHost.ConfigureKestrel(options =>
        {
            if (builder.Environment.IsDevelopment())
            {
                options.Listen(IPAddress.Loopback, port);
            }
            else
            {
                options.Listen(IPAddress.Loopback, port, listen => listen.UseHttps());
            }
        });

        var localDataRoot = builder.Environment.IsDevelopment() ? builder.Configuration["LocalDataRoot"] : null;
        var offlineBcdEnabled = builder.Configuration.GetValue<bool>("OfflineBcd:Enabled");
        var syntheticExitEnabled = builder.Configuration.GetValue<bool>("OfflineBcd:SyntheticExit:Enabled");
        if (syntheticExitEnabled && (!offlineBcdEnabled || !builder.Environment.IsDevelopment()))
            throw new InvalidOperationException("Synthetic exit fixtures require the Development-only OfflineBcd gate.");
        SyntheticExitFixturePolicy? syntheticExitPolicy = null;
        if (syntheticExitEnabled)
        {
            if (!Guid.TryParse(builder.Configuration["OfflineBcd:SyntheticExit:DealId"], out var fixtureDealId) ||
                fixtureDealId == Guid.Empty ||
                !int.TryParse(builder.Configuration["OfflineBcd:SyntheticExit:StrategyRevision"],
                    NumberStyles.None, CultureInfo.InvariantCulture, out var fixtureRevision) || fixtureRevision < 1 ||
                !decimal.TryParse(builder.Configuration["OfflineBcd:SyntheticExit:TakeProfit"],
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fixtureTakeProfit) ||
                !decimal.TryParse(builder.Configuration["OfflineBcd:SyntheticExit:StopLoss"],
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fixtureStopLoss) ||
                !double.TryParse(builder.Configuration["OfflineBcd:SyntheticExit:MaxAgeSeconds"],
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fixtureMaxAgeSeconds) ||
                !double.IsFinite(fixtureMaxAgeSeconds) || fixtureMaxAgeSeconds <= 0 ||
                fixtureTakeProfit <= 0 || fixtureStopLoss <= 0)
                throw new InvalidOperationException("Enabled synthetic exit fixture requires a deal, revision, positive TP/SL and positive max age.");
            syntheticExitPolicy = new SyntheticExitFixturePolicy(fixtureDealId, fixtureRevision,
                fixtureTakeProfit, fixtureStopLoss, TimeSpan.FromSeconds(fixtureMaxAgeSeconds));
        }
        if (offlineBcdEnabled && !builder.Environment.IsDevelopment())
            throw new InvalidOperationException("OfflineBcd synthetic workflow is available only in the Development environment.");
        if (offlineBcdEnabled)
        {
            if (string.IsNullOrWhiteSpace(localDataRoot))
                throw new InvalidOperationException("Set LocalDataRoot to a disposable directory before enabling OfflineBcd synthetic workflow.");
            var defaultLocalDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.Equals(Path.GetFullPath(localDataRoot), Path.GetFullPath(defaultLocalDataRoot), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("OfflineBcd cannot use the default per-user application data root; provide a separate disposable LocalDataRoot.");
        }
        var databasePath = LocalDatabaseOptions.GetDatabasePath(localDataRoot);
        var connectionString = LocalDatabaseOptions.CreateHostConnectionString(databasePath);
        var dataProtectionKeys = Path.Combine(Path.GetDirectoryName(databasePath)!, "DataProtectionKeys");
        Directory.CreateDirectory(dataProtectionKeys);
        var dataProtection = builder.Services.AddDataProtection()
            .SetApplicationName("4COMMAS.Local")
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionKeys));
        if (OperatingSystem.IsWindows())
        {
            dataProtection.ProtectKeysWithDpapi();
        }
        else
        {
            throw new PlatformNotSupportedException("The local host requires Windows DPAPI for key-ring protection.");
        }
        builder.Services.AddDbContextFactory<TradingDbContext>(options => options
            .UseSqlite(connectionString)
            .AddInterceptors(new SqliteFullSynchronousInterceptor()));
        builder.Services.AddSingleton<SqliteDatabaseInitializer>();
        builder.Services.AddSingleton(LocalAccountBoundary.FromConfiguration(builder.Configuration));
        builder.Services.AddSingleton(sp => new LocalSessionBootstrap(builder.Configuration,
            builder.Environment.IsDevelopment()));
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = ".4commas.local-session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.Events.OnRedirectToLogin = context =>
                {
                    if (context.Request.Path.StartsWithSegments("/api") ||
                        context.Request.Path.StartsWithSegments("/offline-bcd"))
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    else
                        context.Response.Redirect("/login");
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IDurableIntentStore, DurableIntentStore>();
        builder.Services.AddSingleton<IFinancialEventStore, FinancialEventStore>();
        builder.Services.AddSingleton<ProductWorkspaceService>();
        builder.Services.AddSingleton<SyntheticStartupReconciliation>();
        if (syntheticExitPolicy is not null)
        {
            builder.Services.AddSingleton(syntheticExitPolicy);
            builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
        }
        builder.Services.AddSingleton<ISecretStore, WindowsCredentialManagerSecretStore>();
        if (offlineBcdEnabled)
        {
            var cDatabasePath = Path.Combine(Path.GetDirectoryName(databasePath)!, "offline-bcd-c.sqlite");
            var coordinatorDatabasePath = Path.Combine(Path.GetDirectoryName(databasePath)!, "coordinator.sqlite");
            builder.Services.AddSingleton(new SqliteSyntheticCReservationStore(cDatabasePath));
            builder.Services.AddSingleton(new SqliteDcaIntentJournal(coordinatorDatabasePath));
            builder.Services.AddSingleton<IReservationReceiptLookup>(sp =>
                sp.GetRequiredService<SqliteSyntheticCReservationStore>());
            builder.Services.AddSingleton<IntentReceiptRecoveryService>();
            builder.Services.AddSingleton(sp =>
            {
                var account = sp.GetRequiredService<LocalAccountBoundary>();
                return new SyntheticExecutionAuthority(account.AccountId, account.AccountId.ToString("N"), "SYNTHETIC");
            });
            builder.Services.AddSingleton<CoordinatorIntentProjection>();
            builder.Services.AddSingleton(sp => new OfflineBcdWorkflowService(
                sp.GetRequiredService<IDurableIntentStore>(),
                sp.GetRequiredService<SqliteSyntheticCReservationStore>(),
                sp.GetRequiredService<IntentReceiptRecoveryService>(), enabled: true));
            builder.Services.AddSingleton<OfflineBcdFinancialIntegrationService>();
            builder.Services.AddSingleton<SyntheticHostSettlementService>();
            var settlementFixture = builder.Configuration.GetSection("OfflineBcd:SyntheticSettlement:Fixture")
                .Get<SyntheticHostSettlementFixture>();
            if (settlementFixture is not null)
                builder.Services.AddSingleton<ISyntheticHostSettlementFixtureProvider>(
                    new ConfiguredSyntheticHostSettlementFixtureProvider(settlementFixture));
            builder.Services.AddSingleton<SyntheticRecoveryEngine>();
            builder.Services.AddSingleton<SyntheticExecutionService>();
        }
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        var sqliteVersion = await app.Services.GetRequiredService<SqliteDatabaseInitializer>().InitializeAsync();
        var localAccount = app.Services.GetRequiredService<LocalAccountBoundary>();
        var bootstrap = app.Services.GetRequiredService<LocalSessionBootstrap>();
        if (localAccount.IsConfigured && !Console.IsOutputRedirected)
        {
            Console.WriteLine("4COMMAS local browser pairing code (valid 15 minutes, single use):");
            Console.WriteLine(bootstrap.Code);
        }
        if (offlineBcdEnabled)
            await app.Services.GetRequiredService<SqliteSyntheticCReservationStore>().InitializeAsync();
        if (offlineBcdEnabled)
            await app.Services.GetRequiredService<SyntheticRecoveryEngine>().ReconcileAsync();

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error");
            app.UseHsts();
        }

        app.UseStatusCodePages(new StatusCodePagesOptions
        {
            HandleAsync = async statusContext =>
            {
                var response = statusContext.HttpContext.Response;
                response.ContentType = "application/problem+json; charset=utf-8";
                var title = response.StatusCode == StatusCodes.Status404NotFound ? "NOT_FOUND" : "LOCAL_REQUEST_FAILED";
                var body = System.Text.Json.JsonSerializer.Serialize(new { title, status = response.StatusCode });
                await response.WriteAsync(body);
            }
        });
        if (!app.Environment.IsDevelopment())
        {
            app.UseHttpsRedirection();
        }
        app.UseAntiforgery();
        app.MapGet("/login", () => Results.Content(LocalLoginPage.Html, "text/html; charset=utf-8"));
        app.MapPost("/auth/session", async (HttpContext context, LocalAccountBoundary account,
            LocalSessionBootstrap sessionBootstrap) =>
        {
            if (!account.IsConfigured)
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "LOCAL_ACCOUNT_NOT_CONFIGURED");
            if (!context.Request.HasFormContentType)
                return Results.BadRequest(new { code = "PAIRING_FORM_REQUIRED" });
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            if (!sessionBootstrap.TryConsume(form["code"].ToString(), DateTimeOffset.UtcNow))
                return Results.Problem(statusCode: StatusCodes.Status401Unauthorized,
                    title: "LOCAL_PAIRING_CODE_INVALID_OR_EXPIRED");
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                account.CreatePrincipal(), new AuthenticationProperties
                {
                    IsPersistent = false,
                    AllowRefresh = true,
                    ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8)
                });
            return Results.Redirect("/");
        });
        app.MapPost("/auth/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Redirect("/login");
        }).RequireAuthorization();
        app.MapGet("/health", (IFinancialEventStore financialLedger,
            SyntheticStartupReconciliation recovery) =>
        {
            return Results.Ok(new
            {
                status = offlineBcdEnabled && !recovery.Snapshot.MutationsAllowed
                    ? "local-host-degraded" : "local-host-ready",
                productMode = "local-configuration-and-synthetic-evidence-only",
                tradingConnector = "not-installed",
                orderDispatch = "disabled",
                syntheticRecovery = offlineBcdEnabled ? new
                {
                    recovery.Snapshot.State,
                    recovery.Snapshot.ReconciledAtUtc,
                    recovery.Snapshot.RecoveredCount,
                    recovery.Snapshot.CompletedCount,
                    recovery.Snapshot.HeldCount,
                    recovery.Snapshot.OperatorReviewCount,
                    recovery.Snapshot.UnknownCount,
                    recovery.Snapshot.QuarantinedCount,
                    recovery.Snapshot.MutationsAllowed
                } : null,
                riskAdmission = "not-connected; synthetic profile is never production authority",
                financialLedgerStore = financialLedger.GetType().Name,
                database = "sqlite",
                sqliteVersion,
                backup = new
                {
                    enabled = false,
                    status = "excluded_from_current_version"
                }
            });
        });
        app.MapProductApi(offlineBcdEnabled);
        app.MapGet("/offline-bcd/status", (IServiceProvider services) =>
            Results.Ok(offlineBcdEnabled
                ? services.GetRequiredService<OfflineBcdWorkflowService>().Snapshot()
                : new OfflineBcdStatus(false, "disabled", "disabled", "same-operation-same-digest-only", "not-started")))
            .RequireAuthorization();
        app.MapStaticAssets();
        app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode()
            .RequireAuthorization();

        await app.RunAsync();
    }
}

internal static class LocalLoginPage
{
    public const string Html = """
        <!doctype html>
        <html lang="en">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>4COMMAS local access</title>
        <style>
          body{margin:0;min-height:100vh;display:grid;place-items:center;background:#101923;color:#edf2f2;font:16px system-ui,sans-serif}
          main{width:min(420px,calc(100% - 40px));padding:32px;background:#182532;border:1px solid #344757;border-radius:16px}
          h1{font-size:24px;margin:0 0 8px}p{color:#b4c3cb;line-height:1.55}label{display:block;margin:22px 0 8px}
          input{box-sizing:border-box;width:100%;padding:13px;border-radius:8px;border:1px solid #526877;background:#0e1720;color:#fff}
          button{margin-top:16px;width:100%;padding:13px;border:0;border-radius:8px;background:#4fd1a1;color:#10221d;font-weight:700;cursor:pointer}
          small{display:block;margin-top:16px;color:#92a4ae}
        </style></head>
        <body><main><h1>Local session</h1><p>Enter the one-time pairing code shown in the 4COMMAS host console. The code is valid for 15 minutes.</p>
        <form method="post" action="/auth/session"><label for="code">Pairing code</label>
        <input id="code" name="code" type="password" autocomplete="one-time-code" required autofocus>
        <button type="submit">Open local workspace</button></form><small>Loopback access · one configured account · no exchange connection</small></main></body></html>
        """;
}

public static class LocalHostOptions
{
    public const int DefaultPort = 49321;
    public const int MinimumPort = 49152;
    public const int MaximumPort = 65535;

    public static int GetPort(string? configuredPort)
    {
        if (string.IsNullOrWhiteSpace(configuredPort)) return DefaultPort;
        if (!int.TryParse(configuredPort, NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < MinimumPort or > MaximumPort)
            throw new InvalidOperationException($"LocalHost:Port must be an integer between {MinimumPort} and {MaximumPort}.");
        return port;
    }
}

internal sealed class LocalInstanceLock : IDisposable
{
    private readonly FileStream lockFile;

    private LocalInstanceLock(FileStream lockFile) => this.lockFile = lockFile;

    public static LocalInstanceLock Acquire()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData) || !Path.IsPathFullyQualified(localAppData))
            throw new InvalidOperationException("The current user's LocalApplicationData path is unavailable.");

        var profileRoot = Path.GetFullPath(localAppData);
        var profileDriveRoot = Path.GetPathRoot(profileRoot);
        if (string.IsNullOrWhiteSpace(profileDriveRoot) || new DriveInfo(profileDriveRoot).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("The current user's LocalApplicationData path must be on a fixed local drive.");

        var rootAttributes = File.GetAttributes(profileRoot);
        if ((rootAttributes & FileAttributes.Directory) == 0 || (rootAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The current user's LocalApplicationData path is not a regular directory.");

        var appDirectory = Path.Combine(profileRoot, "4Commas");
        Directory.CreateDirectory(appDirectory);
        var appAttributes = File.GetAttributes(appDirectory);
        if ((appAttributes & FileAttributes.Directory) == 0 || (appAttributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("The per-user 4Commas directory is not a regular directory.");

        var lockPath = Path.Combine(appDirectory, "engine.lock");
        FileStream? stream = null;
        try
        {
            if (File.Exists(lockPath))
            {
                var existingAttributes = File.GetAttributes(lockPath);
                if ((existingAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidOperationException("The per-user engine lock path is not a regular file.");
            }

            stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (stream.Length != 0)
                throw new InvalidOperationException("The per-user engine lock file must remain empty.");

            var openedAttributes = File.GetAttributes(lockPath);
            if ((openedAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new InvalidOperationException("The per-user engine lock path is not a regular file.");

            return new LocalInstanceLock(stream);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            stream?.Dispose();
            throw new InvalidOperationException("Could not acquire the per-user 4COMMAS engine lock; startup is refused.", exception);
        }
        catch
        {
            stream?.Dispose();
            throw;
        }
    }

    public void Dispose() => lockFile.Dispose();
}
