using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FourCommas.Domain.Trading;

public sealed record SyntheticSettlementScope(string AccountScope, Guid DealId, string Environment,
    string PositionGeneration, string QuoteCurrency);
public sealed record SyntheticSettlementIdentity(string DealScope, string SourceSystemId, string NativeSourceId,
    string EventIdentity, string PayloadDigest);
public sealed record SyntheticSettlementEvidence(SyntheticSettlementScope Scope, SyntheticSettlementIdentity Identity,
    long Sequence, SyntheticSettlementEvent Event, string? CorrectionOfEventIdentity = null,
    string? CorrectionAuthorization = null);
public sealed record SyntheticSettlementManifest(int Version, SyntheticSettlementScope Scope,
    IReadOnlyList<string> RequiredDealScopes, IReadOnlyList<SyntheticSettlementIdentity> ExpectedEvents,
    bool FundingCoverageComplete, bool CoverageComplete);
public sealed record SyntheticSettlementCorrectionAuthorization(SyntheticSettlementIdentity Parent,
    SyntheticSettlementIdentity Replacement, string AuthorizationReference);
public sealed record SyntheticSettlementValidated(SyntheticSettlementCalculation Calculation,
    IReadOnlyList<SyntheticSettlementIdentity> EffectiveIdentities);

/// <summary>Validates an explicitly supplied local synthetic manifest. The persistence caller must
/// independently establish its exhaustiveness against durable rows and verify authorization provenance.</summary>
public static class SyntheticSettlementEvidenceValidator
{
    private static string Rational(ExactRational value)
    {
        if (value.Denominator.Sign <= 0) throw new ArgumentException("Invalid exact rational.");
        return value.Numerator.ToString(CultureInfo.InvariantCulture) + "/" +
            value.Denominator.ToString(CultureInfo.InvariantCulture);
    }

    public static string CanonicalPayload(SyntheticSettlementScope scope, SyntheticSettlementIdentity identity,
        long sequence, SyntheticSettlementEvent item, string? correctionOfEventIdentity = null,
        string? correctionAuthorization = null)
    {
        string?[] fields = item switch
        {
            SyntheticSettlementFill f => ["fill", f.IntentId, f.IsExit ? "exit" : "open",
                Rational(f.Quantity), Rational(f.Price), f.SignedQuoteFee is { } fee ? Rational(fee) : null],
            SyntheticSettlementFunding f => ["funding", Rational(f.SignedQuotePaid)],
            _ => throw new ArgumentException("Unsupported synthetic event.")
        };
        return JsonSerializer.Serialize(new object?[] { "synthetic-settlement-v1", scope.AccountScope,
            scope.DealId.ToString("N"), scope.Environment, scope.PositionGeneration, scope.QuoteCurrency,
            identity.DealScope, identity.SourceSystemId, identity.NativeSourceId, identity.EventIdentity,
            sequence.ToString(CultureInfo.InvariantCulture), correctionOfEventIdentity, correctionAuthorization, fields });
    }

    public static string PayloadDigest(SyntheticSettlementScope scope, SyntheticSettlementIdentity identity,
        long sequence, SyntheticSettlementEvent item, string? correctionOfEventIdentity = null,
        string? correctionAuthorization = null) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalPayload(scope, identity,
            sequence, item, correctionOfEventIdentity, correctionAuthorization)))).ToLowerInvariant();

    public static SyntheticSettlementValidated Validate(SyntheticSettlementManifest manifest,
        IReadOnlyList<SyntheticSettlementEvidence> evidence,
        IReadOnlyList<SyntheticSettlementCorrectionAuthorization>? authorizations = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(evidence);
        var scope = manifest.Scope;
        if (manifest.Version != 1 || scope is null || scope.DealId == Guid.Empty ||
            scope.Environment != "SYNTHETIC" || string.IsNullOrWhiteSpace(scope.AccountScope) ||
            string.IsNullOrWhiteSpace(scope.PositionGeneration) || string.IsNullOrWhiteSpace(scope.QuoteCurrency) ||
            !manifest.CoverageComplete || !manifest.FundingCoverageComplete ||
            manifest.RequiredDealScopes is null || manifest.ExpectedEvents is null ||
            manifest.RequiredDealScopes.Count == 0 || manifest.ExpectedEvents.Count == 0 ||
            manifest.RequiredDealScopes.Any(string.IsNullOrWhiteSpace) ||
            manifest.RequiredDealScopes.Distinct(StringComparer.Ordinal).Count() != manifest.RequiredDealScopes.Count)
            throw new ArgumentException("Incomplete synthetic settlement manifest.");

        static bool ValidIdentity(SyntheticSettlementIdentity? i) => i is not null &&
            !string.IsNullOrWhiteSpace(i.DealScope) && !string.IsNullOrWhiteSpace(i.SourceSystemId) &&
            !string.IsNullOrWhiteSpace(i.NativeSourceId) && !string.IsNullOrWhiteSpace(i.EventIdentity) &&
            i.PayloadDigest is { Length: 64 } && i.PayloadDigest.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
        if (manifest.ExpectedEvents.Any(i => !ValidIdentity(i)) ||
            manifest.ExpectedEvents.Select(i => i.EventIdentity).Distinct(StringComparer.Ordinal).Count() != manifest.ExpectedEvents.Count ||
            manifest.ExpectedEvents.Select(i => (i.DealScope, i.SourceSystemId, i.NativeSourceId)).Distinct().Count() != manifest.ExpectedEvents.Count)
            throw new ArgumentException("Conflicting manifest identities.");
        var scopes = manifest.RequiredDealScopes.ToHashSet(StringComparer.Ordinal);
        if (!scopes.SetEquals(manifest.ExpectedEvents.Select(i => i.DealScope)))
            throw new ArgumentException("Manifest scope coverage mismatch.");

        var observed = new Dictionary<string, SyntheticSettlementEvidence>(StringComparer.Ordinal);
        foreach (var e in evidence)
        {
            if (e is null || e.Scope != scope || !ValidIdentity(e.Identity) || e.Sequence < 0 ||
                e.Event is null || e.Identity.PayloadDigest != PayloadDigest(scope, e.Identity, e.Sequence, e.Event,
                    e.CorrectionOfEventIdentity, e.CorrectionAuthorization))
                throw new ArgumentException("Invalid scoped settlement payload.");
            if (observed.TryGetValue(e.Identity.EventIdentity, out var previous))
            {
                if (previous != e) throw new ArgumentException("Conflicting settlement replay.");
                continue;
            }
            observed.Add(e.Identity.EventIdentity, e);
        }
        if (observed.Count != manifest.ExpectedEvents.Count ||
            manifest.ExpectedEvents.Any(i => !observed.TryGetValue(i.EventIdentity, out var e) || e.Identity != i))
            throw new ArgumentException("Settlement evidence does not match the exhaustive manifest.");
        if (observed.Values.Select(e => e.Sequence).Distinct().Count() != observed.Count)
            throw new ArgumentException("Ambiguous settlement ordering.");

        var approvals = authorizations ?? [];
        if (approvals.Any(a => a is null || !ValidIdentity(a.Parent) || !ValidIdentity(a.Replacement) ||
                string.IsNullOrWhiteSpace(a.AuthorizationReference)) ||
            approvals.Select(a => a.Replacement.EventIdentity).Distinct(StringComparer.Ordinal).Count() != approvals.Count)
            throw new ArgumentException("Invalid correction authorization.");
        var replacements = new Dictionary<string, SyntheticSettlementEvidence>(StringComparer.Ordinal);
        var usedApprovals = new HashSet<SyntheticSettlementCorrectionAuthorization>();
        foreach (var e in observed.Values)
        {
            if (e.CorrectionOfEventIdentity is null)
            {
                if (e.CorrectionAuthorization is not null) throw new ArgumentException("Unexpected correction authorization.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(e.CorrectionAuthorization) ||
                !observed.TryGetValue(e.CorrectionOfEventIdentity, out var parent) || parent.Sequence >= e.Sequence ||
                parent.Identity.DealScope != e.Identity.DealScope || parent.Identity.SourceSystemId != e.Identity.SourceSystemId ||
                !SameEconomicRole(parent.Event, e.Event) ||
                !replacements.TryAdd(parent.Identity.EventIdentity, e))
                throw new ArgumentException("Invalid or branching correction lineage.");
            var approval = approvals.SingleOrDefault(a => a.Parent == parent.Identity && a.Replacement == e.Identity &&
                a.AuthorizationReference == e.CorrectionAuthorization);
            if (approval is null) throw new ArgumentException("Correction is not authorized.");
            usedApprovals.Add(approval);
        }
        if (usedApprovals.Count != approvals.Count) throw new ArgumentException("Unbound correction authorization.");

        var effective = new List<SyntheticSettlementEvidence>();
        foreach (var root in observed.Values.Where(e => e.CorrectionOfEventIdentity is null).OrderBy(e => e.Sequence))
        {
            var current = root;
            while (replacements.TryGetValue(current.Identity.EventIdentity, out var next)) current = next;
            effective.Add(current);
        }
        if (!effective.Any(e => e.Event is SyntheticSettlementFill { IsExit: true }) ||
            effective.Any(e => e.Event is SyntheticSettlementFill { SignedQuoteFee: null }))
            throw new ArgumentException("Settlement requires an exit and complete explicit fill fees.");
        foreach (var group in effective.Where(e => e.Event is SyntheticSettlementFill)
                     .GroupBy(e => ((SyntheticSettlementFill)e.Event).IntentId, StringComparer.Ordinal))
        {
            if (group.Select(e => e.Identity.DealScope).Distinct(StringComparer.Ordinal).Count() != 1 ||
                group.Select(e => ((SyntheticSettlementFill)e.Event).IsExit).Distinct().Count() != 1)
                throw new ArgumentException("An intent must have one original scope and economic role.");
        }
        var calculation = SyntheticSettlement.CalculateVerifiedEvents(effective.Select(e => e.Event).ToArray(), true);
        return new(calculation, effective.Select(e => e.Identity).ToArray());
    }

    private static bool SameEconomicRole(SyntheticSettlementEvent a, SyntheticSettlementEvent b) =>
        (a, b) switch
        {
            (SyntheticSettlementFill x, SyntheticSettlementFill y) => x.IntentId == y.IntentId && x.IsExit == y.IsExit,
            (SyntheticSettlementFunding, SyntheticSettlementFunding) => true,
            _ => false
        };
}
