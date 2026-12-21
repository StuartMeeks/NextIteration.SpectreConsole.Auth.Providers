using System.Text.Json.Serialization;

namespace NextIteration.SpectreConsole.Auth.Providers.SoftwareOne
{
    /// <summary>
    /// Wire-format DTO for the SoftwareOne Marketplace
    /// <c>GET /v1/accounts/api-tokens/{id}</c> response: a single API token
    /// record. Only the fields the credential stores are mapped. Kept
    /// internal — implementation detail of
    /// <see cref="SoftwareOneCredentialCollector"/>.
    /// </summary>
    internal sealed class SoftwareOneTokenDto
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("account")]
        public required SoftwareOneAccountDto Account { get; init; }
    }

    internal sealed class SoftwareOneAccountDto
    {
        [JsonPropertyName("id")]
        public required string Id { get; init; }

        [JsonPropertyName("name")]
        public required string Name { get; init; }

        [JsonPropertyName("type")]
        public required string Type { get; init; }
    }
}
