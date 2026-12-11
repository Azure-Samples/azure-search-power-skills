// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using System.Text.Json;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    public interface IVideoBlobStore
    {
        /// <summary>Returns a short-lived, read-only URL that Video Indexer can download the video from.</summary>
        Task<Uri> CreateReadUrlAsync(string videoUrl, CancellationToken cancellationToken);

        Task RegisterVideoSubmissionAsync(string tokenHash, string sourceVideoUrl, CancellationToken cancellationToken);

        Task<VideoSubmission?> GetVideoSubmissionAsync(string tokenHash, CancellationToken cancellationToken);

        Task AssociateVideoIdAsync(string tokenHash, string videoId, CancellationToken cancellationToken);

        Task WriteInsightsAsync(string videoId, BinaryData content, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Uses the function's Microsoft Entra identity for Blob Storage. Read URLs are signed with a
    /// user delegation key instead of an account key, and only for blobs in the configured video container.
    /// </summary>
    public class BlobVideoStore : IVideoBlobStore
    {
        public static readonly TimeSpan ReadUrlLifetime = TimeSpan.FromHours(1);
        public static readonly TimeSpan SubmissionLifetime = TimeSpan.FromDays(14);

        private readonly TokenCredential credential;
        private readonly Uri? videoContainerUrl;
        private readonly Uri? insightsContainerUrl;
        private readonly Uri? callbackStateContainerUrl;
        private readonly SemaphoreSlim keyLock = new(1, 1);
        private UserDelegationKey? delegationKey;

        public BlobVideoStore(TokenCredential credential, string? videoContainerUrl, string? insightsContainerUrl, string? callbackStateContainerUrl)
        {
            this.credential = credential;
            this.videoContainerUrl = ParseContainerUrl(videoContainerUrl);
            this.insightsContainerUrl = ParseContainerUrl(insightsContainerUrl);
            this.callbackStateContainerUrl = ParseContainerUrl(callbackStateContainerUrl);
            if (this.insightsContainerUrl != null && this.insightsContainerUrl == this.callbackStateContainerUrl)
            {
                throw new InvalidOperationException("VIDEO_INDEXER_CALLBACK_STATE_CONTAINER_URL must be separate from INSIGHTS_CONTAINER_URL.");
            }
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

        public async Task RegisterVideoSubmissionAsync(string tokenHash, string sourceVideoUrl, CancellationToken cancellationToken)
        {
            var blob = GetSubmissionBlob(tokenHash);
            var submission = new VideoSubmission(sourceVideoUrl, null, DateTimeOffset.UtcNow);
            await blob.UploadAsync(BinaryData.FromObjectAsJson(submission, JsonSerializerOptions.Web), new BlobUploadOptions
            {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
                HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
            }, cancellationToken);
        }

        public async Task<VideoSubmission?> GetVideoSubmissionAsync(string tokenHash, CancellationToken cancellationToken)
        {
            try
            {
                var response = await GetSubmissionBlob(tokenHash).DownloadContentAsync(cancellationToken);
                var submission = response.Value.Content.ToObjectFromJson<VideoSubmission>(JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("The stored Video Indexer submission is invalid.");
                return submission.CreatedOn >= DateTimeOffset.UtcNow.Subtract(SubmissionLifetime) ? submission : null;
            }
            catch (RequestFailedException error) when (error.Status == 404)
            {
                return null;
            }
        }

        public async Task AssociateVideoIdAsync(string tokenHash, string videoId, CancellationToken cancellationToken)
        {
            var blob = GetSubmissionBlob(tokenHash);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var response = await blob.DownloadContentAsync(cancellationToken);
                var submission = response.Value.Content.ToObjectFromJson<VideoSubmission>(JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("The stored Video Indexer submission is invalid.");
                if (submission.CreatedOn < DateTimeOffset.UtcNow.Subtract(SubmissionLifetime))
                {
                    throw new InvalidOperationException("The Video Indexer callback registration has expired.");
                }
                if (submission.VideoId is { } existingVideoId)
                {
                    if (string.Equals(existingVideoId, videoId, StringComparison.Ordinal))
                    {
                        return;
                    }
                    throw new InvalidOperationException("The callback token is already associated with a different video.");
                }

                try
                {
                    await blob.UploadAsync(BinaryData.FromObjectAsJson(submission with { VideoId = videoId }, JsonSerializerOptions.Web), new BlobUploadOptions
                    {
                        Conditions = new BlobRequestConditions { IfMatch = response.Value.Details.ETag },
                        HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" }
                    }, cancellationToken);
                    return;
                }
                catch (RequestFailedException error) when (error.Status == 412 && attempt < 2)
                {
                }
            }

            throw new RequestFailedException(412, "Could not associate the video ID because the callback registration changed concurrently.");
        }

        private BlobClient GetSubmissionBlob(string tokenHash)
        {
            if (callbackStateContainerUrl == null)
            {
                throw new InvalidOperationException("VIDEO_INDEXER_CALLBACK_STATE_CONTAINER_URL must be the HTTPS URL of a dedicated blob container for callback registrations.");
            }
            if (tokenHash.Length != 64 || tokenHash.Any(character => !Uri.IsHexDigit(character)))
            {
                throw new ArgumentException("The callback token hash is invalid.", nameof(tokenHash));
            }
            return new BlobContainerClient(callbackStateContainerUrl, credential).GetBlobClient($"{tokenHash}.json");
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