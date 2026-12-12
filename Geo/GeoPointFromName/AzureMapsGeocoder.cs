// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;

namespace AzureCognitiveSearch.PowerSkills.Geo.GeoPointFromName
{
    public sealed record GeocodingResult(string? Type, string? Confidence, string? FormattedAddress, double[] Coordinates);

    public sealed class AzureMapsGeocoder(HttpClient httpClient, TokenCredential credential, string? clientId, string? endpoint)
    {
        public const string ApiVersion = "2026-01-01";
        public const string DefaultEndpoint = "https://atlas.microsoft.com";
        private static readonly TokenRequestContext TokenContext = new(["https://atlas.microsoft.com/.default"]);

        public async Task<IReadOnlyList<GeocodingResult>> GeocodeAsync(string query, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(clientId))
            {
                throw new InvalidOperationException("Set the AZURE_MAPS_CLIENT_ID app setting to the client ID of your Azure Maps account.");
            }
            var baseUrl = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.TrimEnd('/');
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("AZURE_MAPS_ENDPOINT must be an absolute HTTPS URL.");
            }

            var token = await credential.GetTokenAsync(TokenContext, cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{baseUrl}/geocode?api-version={ApiVersion}&query={Uri.EscapeDataString(query)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            request.Headers.Add("x-ms-client-id", clientId);

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Azure Maps returned status {(int)response.StatusCode}.", null, response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            var results = new List<GeocodingResult>();
            if (TryGetProperty(document.RootElement, "features", out var features) && features.ValueKind == JsonValueKind.Array)
            {
                foreach (var feature in features.EnumerateArray())
                {
                    if (!TryGetCoordinates(feature, out var coordinates))
                    {
                        continue;
                    }
                    TryGetProperty(feature, "properties", out var properties);
                    TryGetProperty(properties, "address", out var address);
                    results.Add(new GeocodingResult(
                        GetString(properties, "type"),
                        GetString(properties, "confidence"),
                        GetString(address, "formattedAddress"),
                        coordinates));
                }
            }
            return results;
        }

        // Azure Maps returns GeoJSON, so coordinates are already in [longitude, latitude] order.
        private static bool TryGetCoordinates(JsonElement feature, out double[] coordinates)
        {
            coordinates = [];
            if (!TryGetProperty(feature, "geometry", out var geometry)
                || !TryGetProperty(geometry, "coordinates", out var values)
                || values.ValueKind != JsonValueKind.Array
                || values.GetArrayLength() < 2
                || !values[0].TryGetDouble(out var longitude)
                || !values[1].TryGetDouble(out var latitude))
            {
                return false;
            }
            coordinates = [longitude, latitude];
            return true;
        }

        private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
        {
            value = default;
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out value);
        }

        private static string? GetString(JsonElement element, string name)
            => TryGetProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
