using FourCommas.OfflineIntegration;
using FourCommas.Persistence;
using FourCommas.Domain.Trading;
using System.Security.Claims;
using System.Globalization;

namespace FourCommas.Host;

public static class ProductApiEndpoints
{
    public static void MapProductApi(this WebApplication app, bool offlineBcdEnabled)
    {
        var api = app.MapGroup("/api/v1");
        api.RequireAuthorization();
        api.MapGet("/overview", async (ProductWorkspaceService workspace, CancellationToken cancellationToken) =>
            Results.Ok(await workspace.GetOverviewAsync(cancellationToken)));
        api.MapGet("/bots", async (ProductWorkspaceService workspace, CancellationToken cancellationToken) =>
            Results.Ok(await workspace.ListBotsAsync(cancellationToken)));
        api.MapGet("/bots/{id:guid}", async (Guid id, ProductWorkspaceService workspace,
            CancellationToken cancellationToken) =>
        {
            var bot = await workspace.GetBotAsync(id, cancellationToken);
            return bot is null ? Results.NotFound(new { code = "BOT_NOT_FOUND" }) : Results.Ok(bot);
        });
        api.MapPost("/bots", async (BotConfigurationRequest request, ProductWorkspaceService workspace,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var created = await workspace.CreateBotAsync(request, cancellationToken);
                return Results.Created($"/api/v1/bots/{created.Id:D}", created);
            }
            catch (ProductInputException ex) { return InputError(ex); }
        });
        api.MapPut("/bots/{id:guid}", async (Guid id, int expectedVersion,
            BotConfigurationRequest request, ProductWorkspaceService workspace,
            CancellationToken cancellationToken) =>
        {
            try { return Results.Ok(await workspace.UpdateBotAsync(id, expectedVersion, request, cancellationToken)); }
            catch (ProductInputException ex) { return InputError(ex); }
        });
        api.MapGet("/deals", async (ProductWorkspaceService workspace, CancellationToken cancellationToken) =>
            Results.Ok(await workspace.ListDealsAsync(cancellationToken)));
        api.MapGet("/financial/events", async (Guid? dealId, ProductWorkspaceService workspace,
            CancellationToken cancellationToken) =>
        {
            if (dealId == Guid.Empty) return Results.BadRequest(new { code = "DEAL_ID_INVALID" });
            return Results.Ok(await workspace.ListFinancialEventsAsync(dealId, cancellationToken));
        });
        api.MapGet("/financial/settlements", async (ProductWorkspaceService workspace,
            CancellationToken cancellationToken) =>
            Results.Ok(await workspace.ListSettlementsAsync(cancellationToken)));
        api.MapGet("/financial/events/page", async (string? accountScope, string? environment, Guid? dealId,
            int? limit, string? beforeUtc, Guid? beforeId, ProductWorkspaceService workspace,
            ClaimsPrincipal user, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(accountScope) || string.IsNullOrWhiteSpace(environment) ||
                dealId is null || dealId == Guid.Empty || (beforeUtc is null) != (beforeId is null) ||
                beforeUtc is not null && !TryParseUtcCursor(beforeUtc, out _) || beforeId == Guid.Empty ||
                limit is < 1 or > 250)
                return Results.BadRequest(new { code = "FINANCIAL_PAGE_SCOPE_OR_CURSOR_INVALID" });
            if (!RequestScopeMatches(user, accountScope, environment))
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                    title: "ACCOUNT_SCOPE_FORBIDDEN",
                    extensions: new Dictionary<string, object?> { ["code"] = "ACCOUNT_SCOPE_FORBIDDEN" });
            var cursor = beforeUtc is not null && beforeId is { } id && TryParseUtcCursor(beforeUtc, out var time)
                ? new HistoryCursor(time, id) : null;
            return Results.Ok(await workspace.ListFinancialEventPageAsync(accountScope, environment,
                dealId.Value, limit ?? 100, cursor, cancellationToken));
        });
        api.MapGet("/financial/settlements/page", async (string? accountScope, string? environment, Guid? dealId,
            int? limit, string? beforeUtc, Guid? beforeId, ProductWorkspaceService workspace,
            ClaimsPrincipal user, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(accountScope) || string.IsNullOrWhiteSpace(environment) ||
                dealId is null || dealId == Guid.Empty || (beforeUtc is null) != (beforeId is null) ||
                beforeUtc is not null && !TryParseUtcCursor(beforeUtc, out _) || beforeId == Guid.Empty ||
                limit is < 1 or > 100)
                return Results.BadRequest(new { code = "FINANCIAL_PAGE_SCOPE_OR_CURSOR_INVALID" });
            if (!RequestScopeMatches(user, accountScope, environment))
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                    title: "ACCOUNT_SCOPE_FORBIDDEN",
                    extensions: new Dictionary<string, object?> { ["code"] = "ACCOUNT_SCOPE_FORBIDDEN" });
            var cursor = beforeUtc is not null && beforeId is { } id && TryParseUtcCursor(beforeUtc, out var time)
                ? new HistoryCursor(time, id) : null;
            return Results.Ok(await workspace.ListSettlementPageAsync(accountScope, environment,
                dealId.Value, limit ?? 100, cursor, cancellationToken));
        });
        api.MapGet("/recovery/operations", async (ProductWorkspaceService workspace, CancellationToken cancellationToken) =>
            Results.Ok(await workspace.ListRecoveryOperationsAsync(cancellationToken)));
        api.MapGet("/recovery/status", (SyntheticStartupReconciliation recovery) => Results.Ok(recovery.Snapshot));

        if (offlineBcdEnabled)
        {
            api.MapGet("/deals/{id:guid}/synthetic-averaging", (Guid id,
                SyntheticExecutionService execution, CancellationToken cancellationToken) =>
                execution.GetAveragingProgressAsync(id, cancellationToken));
            api.MapGet("/deals/{id:guid}/synthetic-exit", async (Guid id,
                SyntheticExecutionService execution, CancellationToken cancellationToken) =>
                Results.Ok(await execution.ReadSyntheticExitAsync(id, cancellationToken)));
            api.MapPost("/deals/{id:guid}/synthetic-exit/execute", async (Guid id,
                SyntheticExitFixtureRequest request, SyntheticExecutionService execution,
                CancellationToken cancellationToken) =>
            {
                try
                {
                    var result = await execution.ExecuteSyntheticExitAsync(id, request.Bid, request.Ask,
                        request.ObservedAtUtc, request.Sequence, request.PreviousSequence,
                        DateTimeOffset.UtcNow, request.MaxAge, request.TakeProfit, request.StopLoss,
                        request.FillQuantity, cancellationToken);
                    return Results.Ok(result);
                }
                catch (InvalidDataException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_EXIT_BLOCKED", detail: ex.Message);
                }
                catch (DurableIntentConcurrencyException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_EXIT_CONCURRENCY", detail: ex.Message);
                }
            });
            api.MapPost("/deals/{id:guid}/synthetic-averaging/{ladderIndex:int}", async (Guid id, int ladderIndex,
                SyntheticExecutionService execution, CancellationToken cancellationToken) =>
            {
                try { return Results.Ok(await execution.ExecuteAveragingOrderAsync(id, ladderIndex, cancellationToken)); }
                catch (ProductInputException ex) { return InputError(ex); }
                catch (InvalidDataException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_AVERAGING_BLOCKED", detail: ex.Message);
                }
                catch (DurableIntentConcurrencyException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_AVERAGING_CONCURRENCY", detail: ex.Message);
                }
                catch (DurableOperationConflictException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_AVERAGING_CONFLICT", detail: ex.Message);
                }
            });
            api.MapPost("/recovery/reconcile", async (SyntheticRecoveryEngine recovery,
                SyntheticStartupReconciliation status,
                CancellationToken cancellationToken) =>
            {
                await recovery.ReconcileAsync(cancellationToken);
                return Results.Ok(status.Snapshot);
            });
            api.MapPost("/bots/{id:guid}/synthetic-activate", async (Guid id,
                SyntheticExecutionService execution, CancellationToken cancellationToken) =>
            {
                try { return Results.Ok(await execution.ActivateEntryAsync(id, cancellationToken)); }
                catch (ProductInputException ex) { return InputError(ex); }
                catch (InvalidDataException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_EXECUTION_BLOCKED", detail: ex.Message);
                }
                catch (DurableIntentConcurrencyException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_EXECUTION_CONCURRENCY", detail: ex.Message);
                }
                catch (DurableOperationConflictException ex)
                {
                    return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                        title: "SYNTHETIC_EXECUTION_CONFLICT", detail: ex.Message);
                }
            });

        }
    }

    private static IResult InputError(ProductInputException ex)
    {
        var statusCode = ex.Code switch
        {
            "BOT_NOT_FOUND" => StatusCodes.Status404NotFound,
            "BOT_VERSION_CONFLICT" => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest
        };
        return Results.Problem(statusCode: statusCode, title: ex.Code, detail: ex.Message,
            extensions: new Dictionary<string, object?> { ["field"] = ex.Field, ["code"] = ex.Code });
    }

    private static bool TryParseUtcCursor(string value, out DateTimeOffset timestamp)
    {
        timestamp = default;
        if (!(value.EndsWith('Z') || value.EndsWith("+00:00", StringComparison.Ordinal))) return false;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp)
            && timestamp.Offset == TimeSpan.Zero;
    }

    private static bool RequestScopeMatches(ClaimsPrincipal user, string? accountScope, string? environment) =>
        user.FindFirstValue("4commas:account_scope") is { } allowedScope &&
        user.FindFirstValue("4commas:environment") is { } allowedEnvironment &&
        string.Equals(allowedScope, accountScope, StringComparison.Ordinal) &&
        string.Equals(allowedEnvironment, environment, StringComparison.Ordinal);
}
