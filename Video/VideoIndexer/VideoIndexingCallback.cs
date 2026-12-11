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
    /// Receives Video Indexer state notifications. The endpoint is anonymous so that no function key has to be
    /// stored in Video Indexer or in app settings. It treats the request only as a hint: the video state, name,
    /// and original path are always read back from the function's own Video Indexer account.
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
            if (!VideoIndexerClient.IsValidVideoId(videoId))
            {
                return new BadRequestResult();
            }
            if (!string.Equals(state, "Processed", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation("Video Indexer callback for {VideoId} with state {State}.", videoId, state);
                return new OkResult();
            }

            try
            {
                var index = await videoIndexer.GetVideoIndexAsync(videoId, req.HttpContext.RequestAborted);
                if (!string.Equals(index.State, "Processed", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("Ignoring callback for {VideoId}: the video state is {State}.", videoId, index.State);
                    return new OkResult();
                }

                var insights = SimplifiedVideoInsights.FromIndex(index);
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