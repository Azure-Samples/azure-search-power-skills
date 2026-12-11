// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure.Core;
using Microsoft.AspNetCore.WebUtilities;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    /// <summary>
    /// Calls an ARM-based Video Indexer account. Video Indexer access tokens are generated through
    /// Azure Resource Manager with the function's Microsoft Entra identity, so no account key is needed.
    /// </summary>
    public partial class VideoIndexerClient
    {
        public const string ArmApiVersion = "2025-04-01";
        public const string VideoIndexerEndpoint = "https://api.videoindexer.ai";
        public bool HasCallback => callbackUrl != null;
        private const string ArmEndpoint = "https://management.azure.com";
        private static readonly string[] ArmScopes = ["https://management.azure.com/.default"];

        private readonly HttpClient httpClient;
        private readonly TokenCredential credential;
        private readonly string? resourceId;
        private readonly string? callbackUrl;
        private readonly SemaphoreSlim tokenLock = new(1, 1);
        private (string Location, string AccountId)? account;
        private (string Token, DateTimeOffset ExpiresOn)? accessToken;

        public VideoIndexerClient(HttpClient httpClient, TokenCredential credential, string? resourceId, string? callbackUrl)
        {
            this.httpClient = httpClient;
            this.credential = credential;
            this.resourceId = resourceId?.Trim().TrimEnd('/');
            this.callbackUrl = string.IsNullOrWhiteSpace(callbackUrl) ? null : callbackUrl.Trim();
        }

        [GeneratedRegex(@"^/subscriptions/[^/]+/resourceGroups/[^/]+/providers/Microsoft\.VideoIndexer/accounts/[^/]+$", RegexOptions.IgnoreCase)]
        private static partial Regex ResourceIdPattern();

        [GeneratedRegex("^[A-Za-z0-9]{1,64}$")]
        private static partial Regex VideoIdPattern();

        public static bool IsValidVideoId(string? videoId) => videoId != null && VideoIdPattern().IsMatch(videoId);

        public async Task<string> UploadVideoAsync(Uri videoUrl, string videoName, string externalId, string? callbackToken, CancellationToken cancellationToken)
        {
            var (location, accountId, token) = await GetAccessAsync(cancellationToken);
            var query = new List<string>
            {
                $"name={Uri.EscapeDataString(videoName)}",
                $"videoUrl={Uri.EscapeDataString(videoUrl.AbsoluteUri)}",
                $"externalId={Uri.EscapeDataString(externalId)}",
                "privacy=Private"
            };
            if (callbackUrl != null)
            {
                if (!VideoSubmissionToken.TryHash(callbackToken, out _))
                {
                    throw new ArgumentException("A valid per-upload callback token is required when callbacks are enabled.", nameof(callbackToken));
                }
                var signedCallbackUrl = QueryHelpers.AddQueryString(callbackUrl, VideoSubmissionToken.QueryParameterName, callbackToken!);
                query.Add($"callbackUrl={Uri.EscapeDataString(signedCallbackUrl)}");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{VideoIndexerEndpoint}/{Uri.EscapeDataString(location)}/Accounts/{Uri.EscapeDataString(accountId)}/Videos?{string.Join("&", query)}")
            {
                Content = new MultipartFormDataContent()
            };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, "Video Indexer upload", cancellationToken);

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return body.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } videoId
                ? videoId
                : throw new JsonException("The Video Indexer upload response doesn't contain an id.");
        }

        public async Task<VideoIndex> GetVideoIndexAsync(string videoId, CancellationToken cancellationToken)
        {
            if (!IsValidVideoId(videoId))
            {
                throw new ArgumentException("The video ID isn't valid.", nameof(videoId));
            }
            var (location, accountId, token) = await GetAccessAsync(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"{VideoIndexerEndpoint}/{Uri.EscapeDataString(location)}/Accounts/{Uri.EscapeDataString(accountId)}/Videos/{videoId}/Index");
            request.Headers.Authorization = new("Bearer", token);
            using var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, "Video Indexer Get Video Index", cancellationToken);
            return await response.Content.ReadFromJsonAsync<VideoIndex>(JsonSerializerOptions.Web, cancellationToken)
                ?? throw new JsonException("The Video Indexer index response is empty.");
        }

        private async Task<(string Location, string AccountId, string Token)> GetAccessAsync(CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(resourceId) || !ResourceIdPattern().IsMatch(resourceId))
            {
                throw new InvalidOperationException(
                    "VIDEO_INDEXER_RESOURCE_ID must be the Azure resource ID of an ARM-based Video Indexer account.");
            }

            await tokenLock.WaitAsync(cancellationToken);
            try
            {
                account ??= await GetAccountAsync(cancellationToken);
                // Video Indexer access tokens are valid for one hour; refresh them early.
                if (accessToken is not { } cached || cached.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(5))
                {
                    var armToken = await GetArmTokenAsync(cancellationToken);
                    using var request = new HttpRequestMessage(HttpMethod.Post,
                        $"{ArmEndpoint}{resourceId}/generateAccessToken?api-version={ArmApiVersion}")
                    {
                        Content = JsonContent.Create(new { permissionType = "Contributor", scope = "Account" })
                    };
                    request.Headers.Authorization = new("Bearer", armToken);
                    using var response = await httpClient.SendAsync(request, cancellationToken);
                    await EnsureSuccessAsync(response, "Video Indexer generateAccessToken", cancellationToken);
                    using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    var token = body.RootElement.TryGetProperty("accessToken", out var value) ? value.GetString() : null;
                    if (string.IsNullOrEmpty(token))
                    {
                        throw new JsonException("The generateAccessToken response doesn't contain an access token.");
                    }
                    accessToken = (token, DateTimeOffset.UtcNow.AddMinutes(55));
                }
                return (account.Value.Location, account.Value.AccountId, accessToken.Value.Token);
            }
            finally
            {
                tokenLock.Release();
            }
        }

        private async Task<(string Location, string AccountId)> GetAccountAsync(CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{ArmEndpoint}{resourceId}?api-version={ArmApiVersion}");
            request.Headers.Authorization = new("Bearer", await GetArmTokenAsync(cancellationToken));
            using var response = await httpClient.SendAsync(request, cancellationToken);
            await EnsureSuccessAsync(response, "Video Indexer account lookup", cancellationToken);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var location = body.RootElement.TryGetProperty("location", out var loc) ? loc.GetString() : null;
            var accountId = body.RootElement.TryGetProperty("properties", out var properties)
                && properties.TryGetProperty("accountId", out var id) ? id.GetString() : null;
            if (string.IsNullOrEmpty(location) || string.IsNullOrEmpty(accountId))
            {
                throw new JsonException("The Video Indexer account response doesn't contain a location and account ID.");
            }
            // ARM returns display-style locations for some resources, such as "East US"; Video Indexer expects "eastus".
            return (location.Replace(" ", string.Empty).ToLowerInvariant(), accountId);
        }

        private async Task<string> GetArmTokenAsync(CancellationToken cancellationToken)
            => (await credential.GetTokenAsync(new TokenRequestContext(ArmScopes), cancellationToken)).Token;

        private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, CancellationToken cancellationToken)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }
            // Only surface the service's error code, never the response body, which can echo request URLs.
            string? errorType = null;
            try
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (body.RootElement.ValueKind == JsonValueKind.Object)
                {
                    errorType = body.RootElement.TryGetProperty("ErrorType", out var type) ? type.GetString()
                        : body.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                            && error.TryGetProperty("code", out var code) ? code.GetString()
                        : null;
                }
            }
            catch (JsonException)
            {
            }
            var suffix = string.IsNullOrEmpty(errorType) ? string.Empty : $", error {errorType}";
            throw new HttpRequestException($"{operation} failed (status {(int)response.StatusCode}{suffix}).", null, response.StatusCode);
        }
    }
}