using System.Text.Json;
using System.Text.RegularExpressions;
using System.Globalization;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace FourCommas.Host;

public sealed record BotConfigurationRequest(string Name, string Symbol, string InitialPrice,
    string BaseQuoteAmount, int AveragingOrderCount, string AveragingMode, string SizingMethod,
    string? PriceDeviationPercent, string? PriceDeviationMultiplier, string? VolumeMultiplier,
    string Side = "Long");

public sealed record PlannedOrderView(int Index, bool IsBase, string Price, string? PriceGapPercent,
    string CoinQuantity, string QuoteNotional);

public sealed record DcaPlanView(IReadOnlyList<PlannedOrderView> Orders, string RequiredQuoteNotional,
    string TheoreticalAveragePrice, int TotalOrderCount, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? Currency = null);

public sealed record BotConfigurationView(Guid Id, string Name, string Symbol, int ConfigurationVersion,
    DateTimeOffset CreatedAtUtc, string State, string ProfileStatus, BotConfigurationRequest Configuration,
    DcaPlanView Plan);

public sealed record DealView(Guid Id, Guid BotId, string BotName, Guid AccountId, string Symbol,
    string State, int ConfigurationVersion, long Version, DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record WorkspaceOverview(int BotCount, int DealCount, int ActiveDealCount,
    int IntentCount, int UnknownOperationCount, int UnboundPreparedOperationCount,
    int FinancialEventCount, int SettlementReceiptCount, string ProductMode,
    string OrderDispatch, string RiskAdmission, DateTimeOffset ObservedAtUtc);

public sealed record FinancialEventView(Guid Id, string Source, string Category, string EventIdentity,
    Guid DealId, string Environment, string Dimension, string AmountNumerator,
    string AmountDenominator, string Currency, DateTimeOffset OccurredAtUtc,
    string PayloadDigest, bool EvidenceComplete, string Attribution);

public sealed record SettlementView(Guid Id, string SettlementIdentity, int Revision, Guid DealId,
    string Environment, string ReceiptDigest, string InputEventDigest, string CoverageDigest,
    string TotalsJson, DateTimeOffset CreatedAtUtc);

public sealed record HistoryCursor(DateTimeOffset TimestampUtc, Guid Id);
public sealed record HistoryPage<T>(IReadOnlyList<T> Items, HistoryCursor? NextCursor);

public sealed record RecoveryOperationView(Guid IntentId, Guid OperationId, string State,
    long IntentVersion, string RequestDigest, string AccountScope, string ExecutionScope,
    bool HasBoundReceipt, string? RecoveryState, DateTimeOffset PreparedAtUtc);

public sealed class ProductInputException(string field, string code, string message) : Exception(message)
{
    public string Field { get; } = field;
    public string Code { get; } = code;
}

public sealed class ProductWorkspaceService(IDbContextFactory<TradingDbContext> contextFactory,
    LocalAccountBoundary accountBoundary)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex SymbolPattern = new("^[A-Z0-9]{2,30}$", RegexOptions.CultureInvariant);

    public async Task<BotConfigurationView> CreateBotAsync(BotConfigurationRequest request,
        CancellationToken cancellationToken = default)
    {
        var (normalized, plan) = ValidateAndCalculate(request);
        RequireConfiguredAccount();
        var now = DateTimeOffset.UtcNow;
        var row = new BotRow
        {
            Id = Guid.NewGuid(),
            AccountId = accountBoundary.AccountId,
            Environment = accountBoundary.Environment,
            Name = normalized.Name,
            ConfigurationJson = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(normalized, JsonOptions)),
            ConfigurationVersion = 1,
            CreatedAtUtc = now
        };

        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Bots.Add(row);
        db.DomainEvents.Add(new DomainEventRow
        {
            EventId = Guid.NewGuid(), EventType = "BotConfigurationCreated", AggregateType = "Bot",
            AggregateId = row.Id, PayloadJson = JsonSerializer.Serialize(new
            {
                row.Name, row.ConfigurationVersion, Symbol = normalized.Symbol,
                ConfigurationDigest = FinancialCanonicalJson.Digest(row.ConfigurationJson)
            }, JsonOptions), OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return ToView(row, normalized, plan);
    }

    public async Task<BotConfigurationView> UpdateBotAsync(Guid id, int expectedVersion,
        BotConfigurationRequest request, CancellationToken cancellationToken = default)
    {
        if (id == Guid.Empty || expectedVersion < 1)
            throw new ProductInputException("configurationVersion", "BOT_VERSION_INVALID", "Bot identity and expected version are required.");
        RequireConfiguredAccount();
        var (normalized, plan) = ValidateAndCalculate(request);
        var json = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(normalized, JsonOptions));
        var now = DateTimeOffset.UtcNow;
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var updated = await db.Bots.Where(x => x.Id == id && x.AccountId == accountBoundary.AccountId &&
                x.Environment == accountBoundary.Environment && x.ConfigurationVersion == expectedVersion)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Name, normalized.Name)
                .SetProperty(x => x.ConfigurationJson, json)
                .SetProperty(x => x.ConfigurationVersion, x => x.ConfigurationVersion + 1), cancellationToken);
        if (updated != 1)
        {
            var exists = await db.Bots.AsNoTracking().AnyAsync(x => x.Id == id &&
                x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment, cancellationToken);
            throw new ProductInputException("configurationVersion", exists ? "BOT_VERSION_CONFLICT" : "BOT_NOT_FOUND",
                exists ? "Bot configuration changed. Reload it before saving." : "Bot does not exist.");
        }
        var createdAtUtc = await db.Bots.AsNoTracking().Where(x => x.Id == id)
            .Select(x => x.CreatedAtUtc).SingleAsync(cancellationToken);
        db.DomainEvents.Add(new DomainEventRow
        {
            EventId = Guid.NewGuid(), EventType = "BotConfigurationUpdated", AggregateType = "Bot",
            AggregateId = id, PayloadJson = JsonSerializer.Serialize(new
            {
                ExpectedVersion = expectedVersion, NewVersion = expectedVersion + 1,
                ConfigurationDigest = FinancialCanonicalJson.Digest(json)
            }, JsonOptions), OccurredAtUtc = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new BotConfigurationView(id, normalized.Name, normalized.Symbol, expectedVersion + 1,
            createdAtUtc, "Configured · inactive", "Production symbol profile unverified; exchange activation unavailable", normalized,
            ToPlanView(plan));
    }

    public async Task<IReadOnlyList<BotConfigurationView>> ListBotsAsync(CancellationToken cancellationToken = default)
    {
        if (!accountBoundary.IsConfigured) return [];
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Bots.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId &&
            x.Environment == accountBoundary.Environment).ToListAsync(cancellationToken);
        rows = rows.OrderByDescending(x => x.CreatedAtUtc).ToList();
        var views = new List<BotConfigurationView>(rows.Count);
        foreach (var row in rows)
        {
            try
            {
                var request = JsonSerializer.Deserialize<BotConfigurationRequest>(row.ConfigurationJson, JsonOptions)
                    ?? throw new JsonException("Configuration is empty.");
                var (normalized, plan) = ValidateAndCalculate(request);
                views.Add(ToView(row, normalized, plan));
            }
            catch (Exception ex) when (ex is JsonException or ProductInputException or DcaCalculationException)
            {
                views.Add(new BotConfigurationView(row.Id, row.Name, "—", row.ConfigurationVersion,
                    row.CreatedAtUtc, "Degraded · invalid stored configuration", "Needs review",
                    new BotConfigurationRequest(row.Name, string.Empty, string.Empty, string.Empty,
                        0, string.Empty, string.Empty, null, null, null),
                    new DcaPlanView([], "—", "—", 0)));
            }
        }
        return views;
    }

    public async Task<IReadOnlyList<DealView>> ListDealsAsync(CancellationToken cancellationToken = default)
    {
        if (!accountBoundary.IsConfigured) return [];
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await (from deal in db.Deals.AsNoTracking()
                          where deal.AccountId == accountBoundary.AccountId && deal.Environment == accountBoundary.Environment
                          join bot in db.Bots.AsNoTracking().Where(x => x.AccountId == accountBoundary.AccountId &&
                              x.Environment == accountBoundary.Environment) on deal.BotId equals bot.Id into bots
                          from bot in bots.DefaultIfEmpty()
                          select new DealView(deal.Id, deal.BotId, bot == null ? "Unknown bot" : bot.Name,
                              deal.AccountId, deal.Symbol, deal.State, deal.ConfigurationVersion, deal.Version,
                              deal.CreatedAtUtc, deal.UpdatedAtUtc))
            .ToListAsync(cancellationToken);
        return rows.OrderByDescending(x => x.UpdatedAtUtc).ToArray();
    }

    public async Task<WorkspaceOverview> GetOverviewAsync(CancellationToken cancellationToken = default)
    {
        if (!accountBoundary.IsConfigured)
            return new WorkspaceOverview(0, 0, 0, 0, 0, 0, 0, 0,
                "local account is not configured", "disabled", "not connected", DateTimeOffset.UtcNow);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var bots = await db.Bots.CountAsync(x => x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment, cancellationToken);
        var deals = await db.Deals.CountAsync(x => x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment, cancellationToken);
        var activeDeals = await db.Deals.CountAsync(x => x.AccountId == accountBoundary.AccountId && x.Environment == accountBoundary.Environment && x.State != "Completed" && x.State != "Cancelled", cancellationToken);
        var intents = await (from intent in db.OrderIntents.AsNoTracking()
                             join deal in db.Deals.AsNoTracking() on intent.DealId equals deal.Id
                             where intent.AccountId == accountBoundary.AccountId &&
                                   deal.AccountId == accountBoundary.AccountId && deal.Environment == accountBoundary.Environment
                             select intent.Id).CountAsync(cancellationToken);
        var unknown = await db.IntentOperations.CountAsync(x => x.AccountScope == accountBoundary.AccountScope && x.ExecutionScope == accountBoundary.Environment && x.State == "Unknown", cancellationToken);
        var prepared = await db.IntentOperations.CountAsync(x => x.AccountScope == accountBoundary.AccountScope && x.ExecutionScope == accountBoundary.Environment && x.State == "Prepared", cancellationToken);
        var financialEvents = await db.FinancialEvents.CountAsync(x => x.AccountScope == accountBoundary.AccountScope && x.Environment == accountBoundary.Environment, cancellationToken);
        var receipts = await db.FinancialSettlementReceipts.CountAsync(x => x.AccountScope == accountBoundary.AccountScope && x.Environment == accountBoundary.Environment, cancellationToken);
        return new WorkspaceOverview(bots, deals, activeDeals, intents, unknown, prepared,
            financialEvents, receipts, "local configuration and synthetic evidence only",
            "disabled", "not connected; synthetic profile is never production authority", DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<FinancialEventView>> ListFinancialEventsAsync(Guid? dealId = null,
        CancellationToken cancellationToken = default)
    {
        if (!accountBoundary.IsConfigured) return [];
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // The converter stores event timestamps as fixed-width UTC round-trip strings.
        // SQLite orders those strings chronologically; Id provides deterministic ties.
        var id = dealId is { } value && value != Guid.Empty ? value : (Guid?)null;
        var events = await db.FinancialEvents.FromSqlInterpolated($@"
            SELECT * FROM financial_events
            WHERE AccountScope = {accountBoundary.AccountScope} AND Environment = {accountBoundary.Environment}
              AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = financial_events.DealId
                          AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
              AND ({id} IS NULL OR DealId = {id})
            ORDER BY OccurredAtUtc DESC, Id DESC LIMIT 250")
            .AsNoTracking()
            .Select(x => new FinancialEventView(x.Id, x.Source, x.Category, x.EventIdentity, x.DealId,
                x.Environment, x.Dimension, x.AmountNumerator, x.AmountDenominator, x.Currency,
                x.OccurredAtUtc, x.PayloadDigest, x.EvidenceComplete, x.Attribution))
            .ToListAsync(cancellationToken);
        return events;
    }

    public async Task<IReadOnlyList<SettlementView>> ListSettlementsAsync(CancellationToken cancellationToken = default)
    {
        if (!accountBoundary.IsConfigured) return [];
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        // Settlement requests enforce UTC, whose persisted strings sort chronologically.
        var settlements = await db.FinancialSettlementReceipts.FromSqlInterpolated($@"
            SELECT * FROM financial_settlement_receipts s
            WHERE s.AccountScope = {accountBoundary.AccountScope} AND s.Environment = {accountBoundary.Environment}
              AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = s.DealId
                          AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
            ORDER BY s.CreatedAtUtc DESC, s.Id DESC LIMIT 100").AsNoTracking()
            .Select(x => new SettlementView(x.Id, x.SettlementIdentity, x.Revision, x.DealId,
                x.Environment, x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest,
                x.TotalsJson, x.CreatedAtUtc))
            .ToListAsync(cancellationToken);
        return settlements;
    }

    // Keyset traversal avoids offset shifts. For a complete, repeatable traversal callers
    // must use a stable database snapshot: rows inserted behind a cursor can otherwise
    // appear later, and rows inserted ahead of it will not appear in that traversal.
    public async Task<HistoryPage<FinancialEventView>> ListFinancialEventPageAsync(
        string accountScope, string environment, Guid dealId, int limit, HistoryCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ValidateHistoryScope(accountScope, environment, dealId, limit, 250, cursor);
        EnsureRequestScope(accountScope, environment);
        var timestamp = cursor?.TimestampUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var id = cursor?.Id.ToString("D").ToUpperInvariant();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = cursor is null
            ? db.FinancialEvents.FromSqlInterpolated($@"
                SELECT * FROM financial_events
                WHERE AccountScope = {accountBoundary.AccountScope} AND Environment = {accountBoundary.Environment} AND DealId = {dealId}
                  AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = financial_events.DealId
                              AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
                ORDER BY OccurredAtUtc DESC, Id DESC LIMIT {limit}")
            : db.FinancialEvents.FromSqlInterpolated($@"
                SELECT * FROM financial_events
                WHERE AccountScope = {accountBoundary.AccountScope} AND Environment = {accountBoundary.Environment} AND DealId = {dealId}
                  AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = financial_events.DealId
                              AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
                  AND (OccurredAtUtc, Id) < ({timestamp}, {id})
                ORDER BY OccurredAtUtc DESC, Id DESC LIMIT {limit}");
        var rows = await query.AsNoTracking().ToListAsync(cancellationToken);
        var items = rows.Select(x => new FinancialEventView(x.Id, x.Source, x.Category, x.EventIdentity,
            x.DealId, x.Environment, x.Dimension, x.AmountNumerator, x.AmountDenominator, x.Currency,
            x.OccurredAtUtc, x.PayloadDigest, x.EvidenceComplete, x.Attribution)).ToArray();
        var last = rows.LastOrDefault();
        return new HistoryPage<FinancialEventView>(items, last is null || rows.Count < limit ? null :
            new HistoryCursor(last.OccurredAtUtc.ToUniversalTime(), last.Id));
    }

    public async Task<HistoryPage<SettlementView>> ListSettlementPageAsync(
        string accountScope, string environment, Guid dealId, int limit, HistoryCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ValidateHistoryScope(accountScope, environment, dealId, limit, 100, cursor);
        EnsureRequestScope(accountScope, environment);
        // Microsoft.Data.Sqlite persists DateTimeOffset as UTC with a space separator
        // and optional fractional digits. Reproduce that representation for the cursor.
        var timestamp = cursor?.TimestampUtc.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
        var id = cursor?.Id.ToString("D").ToUpperInvariant();
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var query = cursor is null
            ? db.FinancialSettlementReceipts.FromSqlInterpolated($@"
                SELECT * FROM financial_settlement_receipts
                WHERE AccountScope = {accountBoundary.AccountScope} AND Environment = {accountBoundary.Environment} AND DealId = {dealId}
                  AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = financial_settlement_receipts.DealId
                              AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
                ORDER BY CreatedAtUtc DESC, Id DESC LIMIT {limit}")
            : db.FinancialSettlementReceipts.FromSqlInterpolated($@"
                SELECT * FROM financial_settlement_receipts
                WHERE AccountScope = {accountBoundary.AccountScope} AND Environment = {accountBoundary.Environment} AND DealId = {dealId}
                  AND EXISTS (SELECT 1 FROM deals d WHERE d.Id = financial_settlement_receipts.DealId
                              AND d.AccountId = {accountBoundary.AccountId} AND d.Environment = {accountBoundary.Environment})
                  AND (CreatedAtUtc, Id) < ({timestamp}, {id})
                ORDER BY CreatedAtUtc DESC, Id DESC LIMIT {limit}");
        var rows = await query.AsNoTracking().ToListAsync(cancellationToken);
        var items = rows.Select(x => new SettlementView(x.Id, x.SettlementIdentity, x.Revision,
            x.DealId, x.Environment, x.ReceiptDigest, x.InputEventDigest, x.CoverageDigest,
            x.TotalsJson, x.CreatedAtUtc)).ToArray();
        var last = rows.LastOrDefault();
        return new HistoryPage<SettlementView>(items, last is null || rows.Count < limit ? null :
            new HistoryCursor(last.CreatedAtUtc.ToUniversalTime(), last.Id));
    }

    private static void ValidateHistoryScope(string accountScope, string environment, Guid dealId,
        int limit, int maximum, HistoryCursor? cursor)
    {
        if (string.IsNullOrWhiteSpace(accountScope) || string.IsNullOrWhiteSpace(environment) || dealId == Guid.Empty)
            throw new ArgumentException("Account, environment and deal scope are required.");
        if (limit < 1 || limit > maximum) throw new ArgumentOutOfRangeException(nameof(limit));
        if (cursor is not null && cursor.Id == Guid.Empty) throw new ArgumentException("Cursor identity is required.", nameof(cursor));
    }

    private void EnsureRequestScope(string accountScope, string environment)
    {
        RequireConfiguredAccount();
        if (!string.Equals(accountScope, accountBoundary.AccountScope, StringComparison.Ordinal) ||
            !string.Equals(environment, accountBoundary.Environment, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The requested financial scope is outside this Host's configured account boundary.");
    }

    private void RequireConfiguredAccount()
    {
        if (!accountBoundary.IsConfigured)
            throw new ProductInputException("account", "LOCAL_ACCOUNT_NOT_CONFIGURED",
                "Configure one local account boundary before accessing account-owned product data.");
    }

    public async Task<IReadOnlyList<RecoveryOperationView>> ListRecoveryOperationsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var operations = await (from operation in db.IntentOperations.AsNoTracking()
                      join intent in db.OrderIntents.AsNoTracking() on operation.IntentId equals intent.Id
                      join binding in db.IntentReceiptBindings.AsNoTracking() on operation.IntentId equals binding.IntentId into bindings
                      from binding in bindings.DefaultIfEmpty()
                      where operation.State != "Reconciled" &&
                            operation.AccountScope == accountBoundary.AccountScope &&
                            operation.ExecutionScope == accountBoundary.Environment &&
                            intent.AccountId == accountBoundary.AccountId &&
                            db.Deals.Any(deal => deal.Id == intent.DealId &&
                                deal.AccountId == accountBoundary.AccountId && deal.Environment == accountBoundary.Environment)
                      select new RecoveryOperationView(operation.IntentId, operation.OperationId,
                          operation.State, operation.IntentVersion, operation.RequestDigest,
                          operation.AccountScope, operation.ExecutionScope, binding != null,
                          binding == null ? null : binding.RecoveryState, operation.PreparedAtUtc))
            .ToListAsync(cancellationToken);
        return operations.OrderByDescending(x => x.PreparedAtUtc).ToArray();
    }

    public async Task<BotConfigurationView?> GetBotAsync(Guid id, CancellationToken cancellationToken = default) =>
        (await ListBotsAsync(cancellationToken)).SingleOrDefault(x => x.Id == id);

    public static (BotConfigurationRequest Normalized, DcaPlan Plan) ValidateAndCalculate(BotConfigurationRequest? request)
    {
        if (request is null) throw new ProductInputException("request", "REQUEST_REQUIRED", "Configuration is required.");
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length is < 2 or > 120 || name.Any(char.IsControl))
            throw new ProductInputException("name", "BOT_NAME_INVALID", "Name must contain 2 to 120 visible characters.");
        var symbol = request.Symbol?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!SymbolPattern.IsMatch(symbol))
            throw new ProductInputException("symbol", "SYMBOL_INVALID", "Use a symbol code made of 2 to 30 letters or digits.");
        if (!Enum.TryParse<PositionSide>(request.Side, true, out var side) || !Enum.IsDefined(side) || side != PositionSide.Long)
            throw new ProductInputException("side", "SIDE_UNVERIFIED", "Only Long is currently supported by the verified V1 calculation contract.");
        if (!Enum.TryParse<DcaAveragingMode>(request.AveragingMode, true, out var averagingMode) || !Enum.IsDefined(averagingMode))
            throw new ProductInputException("averagingMode", "AVERAGING_MODE_INVALID", "Choose Position or Order averaging.");
        if (!Enum.TryParse<DcaSizingMethod>(request.SizingMethod, true, out var sizingMethod) || !Enum.IsDefined(sizingMethod))
            throw new ProductInputException("sizingMethod", "SIZING_METHOD_INVALID", "Choose FixedCoin or FixedOrderValue sizing.");

        var normalized = request with { Name = name, Symbol = symbol, Side = side.ToString(),
            AveragingMode = averagingMode.ToString(), SizingMethod = sizingMethod.ToString() };
        DcaPlan plan;
        try
        {
            plan = DcaPlanCalculator.Calculate(new DcaPlanRequest(normalized.InitialPrice, side,
                averagingMode, sizingMethod, normalized.BaseQuoteAmount, normalized.PriceDeviationPercent,
                normalized.PriceDeviationMultiplier, normalized.AveragingOrderCount,
                normalized.VolumeMultiplier, normalized.Symbol));
        }
        catch (DcaCalculationException ex)
        {
            throw new ProductInputException("configuration", ex.Code, ex.Message);
        }
        return (normalized, plan);
    }

    private static BotConfigurationView ToView(BotRow row, BotConfigurationRequest request, DcaPlan plan) =>
        new(row.Id, row.Name, request.Symbol, row.ConfigurationVersion, row.CreatedAtUtc,
            "Configured · inactive", "Production symbol profile unverified; exchange activation unavailable", request, ToPlanView(plan));

    private static DcaPlanView ToPlanView(DcaPlan plan) => new(
        plan.Orders.Select(x => new PlannedOrderView(x.Index, x.IsBase,
            FormatExact(x.Price), x.PriceGapPercent is { } gap ? FormatExact(gap) : null,
            FormatExact(x.CoinQuantity), FormatExact(x.QuoteNotional))).ToArray(),
        FormatExact(plan.RequiredQuoteNotional), FormatExact(plan.TheoreticalAveragePrice),
        plan.TotalOrderCount);

    public static string FormatExact(ExactRational value) => value.Denominator.IsOne
        ? value.Numerator.ToString(CultureInfo.InvariantCulture)
        : $"{value.Numerator.ToString(CultureInfo.InvariantCulture)}/{value.Denominator.ToString(CultureInfo.InvariantCulture)}";
}
