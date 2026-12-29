using System.Text.Json;
using FourCommas.Domain.Trading;
using FourCommas.Persistence;
using FourCommas.Persistence.Entities;

namespace FourCommas.Host;

internal static class SyntheticDealConfigurationSnapshot
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    internal static (BotConfigurationRequest Configuration, DcaPlan Plan) Read(DealRow deal)
    {
        if (deal.ConfigurationVersion < 1 || string.IsNullOrWhiteSpace(deal.ConfigurationSnapshotJson))
            throw new InvalidDataException("Deal configuration snapshot is missing.");

        BotConfigurationRequest normalized;
        DcaPlan plan;
        try
        {
            var request = JsonSerializer.Deserialize<BotConfigurationRequest>(deal.ConfigurationSnapshotJson, WebJson);
            (normalized, plan) = ProductWorkspaceService.ValidateAndCalculate(request);
        }
        catch (Exception ex) when (ex is JsonException or ProductInputException)
        {
            throw new InvalidDataException("Deal configuration snapshot is invalid.", ex);
        }

        var canonical = FinancialCanonicalJson.Canonicalize(JsonSerializer.Serialize(normalized, WebJson));
        if (canonical != deal.ConfigurationSnapshotJson || normalized.Symbol != deal.Symbol ||
            normalized.Side != "Long" || ExactRational.Parse(normalized.InitialPrice) != ExactRational.Parse("100"))
            throw new InvalidDataException(
                "Deal configuration snapshot does not match the stored symbol, LONG scope and controlled synthetic price profile.");

        return (normalized, plan);
    }
}
