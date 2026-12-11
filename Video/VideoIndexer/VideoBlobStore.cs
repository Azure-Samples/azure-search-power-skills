// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    public interface IVideoBlobStore
    {
        /// <summary>Returns a short-lived, read-only URL that Video Indexer can download the video from.</summary>
        Task<Uri> CreateReadUrlAsync(string videoUrl, CancellationToken cancellationToken);

        Task WriteInsightsAsync(string videoId, BinaryData content, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Uses the function's Microsoft Entra identity for Blob Storage. Read URLs are signed with a
    /// user delegation key instead of an account key, and only for blobs in the configured video container.
    /// </summary>
    public class BlobVideoStore : IVideoBlobStore
    {
        public static readonly TimeSpan ReadUrlLifetime = TimeSpan.FromHours(1);

        private readonly TokenCredential credential;
        private readonly Uri? videoContainerUrl;
        private readonly Uri? insightsContainerUrl;
        private readonly SemaphoreSlim keyLock = new(1, 1);
        private UserDelegationKey? delegationKey;

        public BlobVideoStore(TokenCredential credential, string? videoContainerUrl, string? insightsContainerUrl)
        {
            this.credential = credential;
            this.videoContainerUrl = ParseContainerUrl(videoContainerUrl);
            this.insightsContainerUrl = ParseContainerUrl(insightsContainerUrl);
        }

        public async Task<Uri> CreateReadUrlAsync(string videoUrl, CancellationToken cancellationToken)
        {
            if (videoContainerUrl == null)
            {
                throw new InvalidOperationException("VIDEO_CONTAINER_URL must be the HTTPS URL of the blob container that holds the videos.");
            }
            if (!TryGetBlobName(videoContainerUrl, videoUrl, out var blobName))
            {
                throw new ArgumentException("The video URL must point to a blob in the container set by VIDEO_CONTAINER_URL, without a query string.");
            }

            var container = new BlobContainerClient(videoContainerUrl, credential);
            var blob = container.GetBlobClient(blobName);
            var key = await GetDelegationKeyAsync(container.GetParentBlobServiceClient(), cancellationToken);
            var sas = new BlobSasBuilder
            {
                BlobContainerName = container.Name,
                BlobName = blobName,
                Resource = "b",
                StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5),
                ExpiresOn = DateTimeOffset.UtcNow.Add(ReadUrlLifetime),
                Protocol = SasProtocol.Https
            };
            sas.SetPermissions(BlobSasPermissions.Read);
            return new BlobUriBuilder(blob.Uri) { Sas = sas.ToSasQueryParameters(key, container.AccountName) }.ToUri();
        }

        public async Task WriteInsightsAsync(string videoId, BinaryData content, CancellationToken cancellationToken)
        {
            if (insightsContainerUrl == null)
            {
                throw new InvalidOperationException("INSIGHTS_CONTAINER_URL must be the HTTPS URL of the blob container for the simplified insights.");
            }
            var blob = new BlobContainerClient(insightsContainerUrl, credential).GetBlobClient($"{videoId}.json");
            await blob.UploadAsync(content, new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
            }, cancellationToken);
        }

        /// <summary>Accepts only HTTPS blob URLs in the same account and container as <paramref name="containerUrl"/>.</summary>
        public static bool TryGetBlobName(Uri containerUrl, string? videoUrl, out string blobName)
        {
            blobName = string.Empty;
            if (!Uri.TryCreate(videoUrl, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || !string.IsNullOrEmpty(uri.Query)
                || !string.IsNullOrEmpty(uri.Fragment)
                || !string.Equals(uri.Host, containerUrl.Host, StringComparison.OrdinalIgnoreCase)
                || uri.Port != containerUrl.Port)
            {
                return false;
            }
            var container = new BlobUriBuilder(containerUrl);
            var candidate = new BlobUriBuilder(uri);
            if (!string.Equals(candidate.AccountName, container.AccountName, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(candidate.BlobContainerName, container.BlobContainerName, StringComparison.Ordinal)
                || string.IsNullOrEmpty(candidate.BlobName))
            {
                return false;
            }
            blobName = candidate.BlobName;
            return true;
        }

        private static Uri? ParseContainerUrl(string? value)
            => Uri.TryCreate(value?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && string.IsNullOrEmpty(uri.Query)
                && !string.IsNullOrEmpty(new BlobUriBuilder(uri).BlobContainerName)
                ? uri
                : null;

        private async Task<UserDelegationKey> GetDelegationKeyAsync(BlobServiceClient service, CancellationToken cancellationToken)
        {
            await keyLock.WaitAsync(cancellationToken);
            try
            {
                // A delegation key can be valid for up to seven days; reuse one key for a day.
                if (delegationKey == null || delegationKey.SignedExpiresOn <= DateTimeOffset.UtcNow.Add(ReadUrlLifetime).AddMinutes(5))
                {
                    delegationKey = (await service.GetUserDelegationKeyAsync(
                        DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), cancellationToken)).Value;
                }
                return delegationKey;
            }
            finally
            {
                keyLock.Release();
            }
        }
    }
}