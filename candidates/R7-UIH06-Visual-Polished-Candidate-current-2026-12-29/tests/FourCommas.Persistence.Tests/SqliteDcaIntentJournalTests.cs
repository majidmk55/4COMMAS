using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;

namespace FourCommas.Persistence.Tests;

public sealed class SqliteDcaIntentJournalTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private const string ChildDatabaseVariable = "FOURCOMMAS_DCA_JOURNAL_CHILD_DATABASE";

    [Fact]
    public void Intent_and_unknown_claim_are_durable_and_scope_isolated()
    {
        using var temp = new TemporaryDatabase();
        var scope = MakeScope();
        var otherScope = MakeScope(botId: Guid.NewGuid());
        var journal = new SqliteDcaIntentJournal(temp.Path);
        Assert.NotNull(journal.LoadRecovery(scope.Key));
        Assert.NotNull(journal.LoadRecovery(otherScope.Key));

        var intent = MakeIntent(scope);
        Assert.True(journal.PersistIntent(intent).Written);
        var claim = journal.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, expectedAggregateVersion: 1);
        Assert.True(claim.Written);

        var reopened = new SqliteDcaIntentJournal(temp.Path);
        var recovered = Assert.IsType<DcaRecoverySnapshot>(reopened.LoadRecovery(scope.Key));
        Assert.True(recovered.Complete);
        Assert.Equal(2, recovered.Version);
        var recoveredIntent = Assert.Single(recovered.Intents);
        Assert.Equal(DcaCoordinatedOrderState.Unknown, recoveredIntent.State);
        Assert.Equal(intent.Intent.Id, recoveredIntent.Intent.Id);
        Assert.Equal(intent.Intent.IdempotencyKey, recoveredIntent.Intent.IdempotencyKey);
        Assert.Empty(reopened.LoadScope(otherScope.Key));
        Assert.Equal(0, reopened.LoadRecovery(otherScope.Key)!.Version);
    }

    [Fact]
    public async Task Competing_journal_instances_claim_unknown_once_by_aggregate_cas()
    {
        using var temp = new TemporaryDatabase();
        var scope = MakeScope();
        var first = new SqliteDcaIntentJournal(temp.Path);
        Assert.NotNull(first.LoadRecovery(scope.Key));
        var intent = MakeIntent(scope);
        Assert.True(first.PersistIntent(intent).Written);
        var second = new SqliteDcaIntentJournal(temp.Path);

        var results = await Task.WhenAll(
            Task.Run(() => first.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, 1)),
            Task.Run(() => second.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, 1)));

        Assert.Single(results, x => x.Written);
        var recovered = new SqliteDcaIntentJournal(temp.Path).LoadRecovery(scope.Key)!;
        Assert.Equal(2, recovered.Version);
        Assert.Equal(DcaCoordinatedOrderState.Unknown, Assert.Single(recovered.Intents).State);
    }

    [Fact]
    public void Stale_unknown_claim_does_not_mutate_the_durable_snapshot()
    {
        using var temp = new TemporaryDatabase();
        var scope = MakeScope();
        var journal = new SqliteDcaIntentJournal(temp.Path);
        Assert.NotNull(journal.LoadRecovery(scope.Key));
        var intent = MakeIntent(scope);
        Assert.True(journal.PersistIntent(intent).Written);

        Assert.False(journal.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, expectedAggregateVersion: 0).Written);
        var recovered = new SqliteDcaIntentJournal(temp.Path).LoadRecovery(scope.Key)!;
        Assert.Equal(1, recovered.Version);
        Assert.Equal(DcaCoordinatedOrderState.Durable, Assert.Single(recovered.Intents).State);
    }

    [Fact]
    public async Task Child_process_reopens_unknown_claim_and_coordinator_does_not_dispatch_again()
    {
        using var temp = new TemporaryDatabase();
        var scope = MakeScope();
        var journal = new SqliteDcaIntentJournal(temp.Path);
        Assert.NotNull(journal.LoadRecovery(scope.Key));
        var intent = MakeIntent(scope);
        Assert.True(journal.PersistIntent(intent).Written);
        Assert.True(journal.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, 1).Written);

        var project = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../FourCommas.Persistence.Tests.csproj"));
        Assert.True(File.Exists(project), $"Could not locate test project: {project}");
        var dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrWhiteSpace(dotnetHost) || !File.Exists(dotnetHost))
            dotnetHost = Environment.ProcessPath;
        var start = new ProcessStartInfo(string.IsNullOrWhiteSpace(dotnetHost) ? "dotnet" : dotnetHost)
        {
            WorkingDirectory = Path.GetDirectoryName(project)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("test");
        start.ArgumentList.Add(project);
        // The child must use the same build configuration as the parent test assembly.
        // Otherwise --no-build can silently execute a stale Debug assembly during a Release run.
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name;
        Assert.False(string.IsNullOrWhiteSpace(configuration));
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add(configuration!);
        start.ArgumentList.Add("--no-build");
        start.ArgumentList.Add("--no-restore");
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add("FullyQualifiedName=FourCommas.Persistence.Tests.SqliteDcaIntentJournalTests.Child_process_probe_reopens_unknown_without_retry");
        start.ArgumentList.Add("--verbosity");
        start.ArgumentList.Add("quiet");
        start.Environment[ChildDatabaseVariable] = temp.Path;

        using var process = Process.Start(start);
        Assert.NotNull(process);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await stdout + Environment.NewLine + await stderr;
        Assert.True(process.ExitCode == 0, $"Child test process exited {process.ExitCode}.{Environment.NewLine}{output}");
    }

    [Fact]
    public void Child_process_probe_reopens_unknown_without_retry()
    {
        var path = Environment.GetEnvironmentVariable(ChildDatabaseVariable);
        if (string.IsNullOrWhiteSpace(path))
            return;

        var scope = MakeScope();
        var journal = new SqliteDcaIntentJournal(path);
        var sink = new CountingSink();
        var coordinator = new DcaOrderCoordinator(scope, journal, sink, new RejectSettlementValidator(), () => Now);

        Assert.False(coordinator.IsRecoveryBlocked);
        Assert.Equal(DcaCoordinatedOrderState.Unknown, Assert.Single(coordinator.Intents).State);
        var result = coordinator.ClaimDispatch(coordinator.Intents.Single().Intent.Id, coordinator.Version);
        Assert.Equal(DcaCoordinatorDecision.Blocked, result.Decision);
        Assert.Equal("MUTATION_RETRY_PROHIBITED", result.Code);
        Assert.Equal(0, sink.Calls);
    }

    [Fact]
    public void Fill_observation_is_atomically_recoverable_from_sqlite_snapshot()
    {
        using var temp = new TemporaryDatabase();
        var scope = MakeScope();
        var journal = new SqliteDcaIntentJournal(temp.Path);
        Assert.NotNull(journal.LoadRecovery(scope.Key));
        var intent = MakeIntent(scope);
        Assert.True(journal.PersistIntent(intent).Written);
        Assert.True(journal.MarkUnknownBeforeEffect(intent.Intent.Id, scope.Key, 1).Written);
        var unknown = new SqliteDcaIntentJournal(temp.Path).LoadRecovery(scope.Key)!;
        var fill = new DcaFillObservation(scope, DcaObservationSource.LocalSynthetic, "synthetic-fill", Now,
            Guid.Parse("e2000000-0000-0000-0000-000000000001"), 2, 2, intent.Intent.Id, "fill-1", .25m,
            RequestedAmountUnit.VerifiedBaseQuantity, 100m, Now, false);
        var fingerprint = Fingerprint(fill);
        var updated = unknown.Intents.Single() with
        {
            State = DcaCoordinatedOrderState.PartiallyFilled,
            AggregateVersion = 3,
            Sequence = 2,
            ExecutedQuantity = 0.25m
        };
        var events = new Dictionary<Guid, string>(unknown.EventFingerprints) { [fill.EventId] = fingerprint };
        var candidate = unknown with
        {
            Version = 3,
            Sequence = 2,
            Intents = [updated],
            EventFingerprints = events,
            Fills = [fill],
            ExposureQuantity = .25m
        };
        Assert.True(journal.PersistObservation(candidate, fill.EventId, fingerprint, 2).Written);

        var reopened = new SqliteDcaIntentJournal(temp.Path);
        var coordinator = new DcaOrderCoordinator(scope, reopened, new CountingSink(), new RejectSettlementValidator(), () => Now);
        Assert.False(coordinator.IsRecoveryBlocked);
        Assert.False(coordinator.IsQuarantined);
        Assert.Equal(.25m, coordinator.ExposureQuantity);
    }

    private static DcaExecutionScope MakeScope(Guid? botId = null) => DcaExecutionScope.Create(
        Guid.Parse("a1000000-0000-0000-0000-000000000001"), "Synthetic", "BTCUSDT",
        botId ?? Guid.Parse("b1000000-0000-0000-0000-000000000001"),
        Guid.Parse("c1000000-0000-0000-0000-000000000001"), 1,
        StrategyVersion.Create(Guid.Parse("d1000000-0000-0000-0000-000000000001"), 1, "{}", Now),
        PositionSide.Long);

    private static DcaScopedIntent MakeIntent(DcaExecutionScope scope)
    {
        var order = OrderIntent.Create(scope.BotId, scope.DealId, scope.AccountId, scope.Symbol,
            OrderIntentKind.Entry, 1m, RequestedAmountUnit.VerifiedBaseQuantity, Now, "client-process-test")
            .TransitionTo(OrderIntentState.Durable);
        return new DcaScopedIntent(scope, order, 0, 3, 1, 1,
            Guid.Parse("e1000000-0000-0000-0000-000000000001"), DcaCoordinatedOrderState.Durable,
            "ORDER|synthetic-process-test", new DcaDispatchBinding(scope, 1m,
                RequestedAmountUnit.VerifiedBaseQuantity,
                new DcaNumericEvidence(true, true, 1m, Now, "numeric-process-test"),
                new DcaRiskEvidence(true, true, 200m, Now, "risk-process-test", scope.Key),
                1m, 3, 0));
    }

    private static string Fingerprint(DcaFillObservation fill) => "FILL|" + Convert.ToHexString(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fill)));

    private sealed class TemporaryDatabase : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            $"4commas-dca-journal-{Guid.NewGuid():N}.sqlite3");

        public void Dispose()
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                try { File.Delete(Path + suffix); } catch (IOException) { }
        }
    }

    private sealed class CountingSink : IDcaSyntheticOrderSink
    {
        public int Calls { get; private set; }
        public void Dispatch(DcaScopedIntent intent) => Calls++;
    }

    private sealed class RejectSettlementValidator : IDcaSettlementReceiptValidator
    {
        public bool IsValid(DcaExecutionScope scope, DcaSettlementReceipt receipt) => false;
    }
}
