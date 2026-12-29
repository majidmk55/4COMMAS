using FourCommas.R4.Synthetic.Tests.Models;

namespace FourCommas.R4.Synthetic.Tests.Fixtures;

public static class FiveTestFixtures
{
    public const string SyntheticSymbol = "SYNTH-USD";
    public const string SyntheticEnvironment = "ISOLATED_TEST";

    public static SymbolProfileInput MissingProfile() =>
        new(false, false, null, null, false, null, null);

    public static SymbolProfileInput EmptyProfile() =>
        new(true, false, "", "", false, null, null);

    public static SymbolProfileInput ValidProfileWithoutStep() =>
        new(true, true, SyntheticSymbol, SyntheticEnvironment, false, 3, null);

    public static SymbolProfileInput ValidProfileWithExplicitSyntheticStep() =>
        new(true, true, SyntheticSymbol, SyntheticEnvironment, true, 3, 0.01m);

    public static SymbolProfileInput MismatchedProfile() =>
        new(true, true, "OTHER-USD", SyntheticEnvironment, true, 3, 0.01m);
}
