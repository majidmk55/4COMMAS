using System.Text.Json;

namespace FourCommas.Host;

public sealed record RecoveryApiResponse(bool Ok, int Status, JsonElement? Data);
public sealed record RecoveryApiProblem(string? Title, string? Detail, string? Code);
