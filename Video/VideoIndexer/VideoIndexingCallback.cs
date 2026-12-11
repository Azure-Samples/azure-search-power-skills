// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using Azure;
using Azure.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    /// <summary>
    /// Receives Video Indexer state notifications authenticated by a per-upload bearer token.
    /// </summary>
    public class VideoIndexingCallback(VideoIndexerClient videoIndexer, IVideoBlobStore blobStore, ILogger<VideoIndexingCallback> logger)
    {
        public const string FunctionName = "video-indexer-callback";

        [Function(FunctionName)]
        public async Task<IActionResult> RunAsync(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequest req)
        {
            var videoId = req.Query["id"].ToString();
            var state = req.Query["state"].ToString();
            if (!VideoIndexerClient.IsValidVideoId(videoId)
                || !VideoSubmissionToken.TryHash(req.Query[VideoSubmissionToken.QueryParameterName].ToString(), out var tokenHash))
            {
                return new UnauthorizedResult();
            }

            try
            {
                var submission = await blobStore.GetVideoSubmissionAsync(tokenHash, req.HttpContext.RequestAborted);
                if (submission is null)
                {
                    return new UnauthorizedResult();
                }
                if (submission.VideoId is { } submittedVideoId
                    && !string.Equals(submittedVideoId, videoId, StringComparison.Ordinal))
                {
                    return new NotFoundResult();
                }
                if (!string.Equals(state, "Processed", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("Authenticated Video Indexer callback for {VideoId} with state {State}.", videoId, state);
                    return new OkResult();
                }

                var index = await videoIndexer.GetVideoIndexAsync(videoId, req.HttpContext.RequestAborted);
                if (!string.Equals(index.Id, videoId, StringComparison.Ordinal)
                    || !(index.Videos ?? []).Any(video => string.Equals(video.ExternalId, submission.SourceVideoUrl, StringComparison.Ordinal)))
                {
                    logger.LogWarning("Ignoring Video Indexer callback for {VideoId}: it doesn't match the submitted video.", videoId);
                    return new NotFoundResult();
                }
                if (!string.Equals(index.State, "Processed", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("Ignoring callback for {VideoId}: the video state is {State}.", videoId, index.State);
                    return new OkResult();
                }

                await blobStore.AssociateVideoIdAsync(tokenHash, videoId, req.HttpContext.RequestAborted);
                var insights = SimplifiedVideoInsights.FromIndex(index) with { OriginalVideoPath = submission.SourceVideoUrl };
                await blobStore.WriteInsightsAsync(videoId, BinaryData.FromObjectAsJson(insights, JsonSerializerOptions.Web), req.HttpContext.RequestAborted);
                logger.LogInformation("Wrote simplified insights for {VideoId}.", videoId);
                return new OkResult();
            }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                logger.LogWarning("Video {VideoId} wasn't found in the Video Indexer account.", videoId);
                return new NotFoundResult();
            }
            catch (Exception error) when (error is HttpRequestException or RequestFailedException or AuthenticationFailedException
                or InvalidOperationException or JsonException)
            {
                logger.LogError("Couldn't process the Video Indexer callback for {VideoId}: {Message}", videoId, error.Message);
                return new StatusCodeResult(StatusCodes.Status502BadGateway);
            }
        }
    }
}