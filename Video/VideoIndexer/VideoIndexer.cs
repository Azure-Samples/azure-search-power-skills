// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using Azure;
using Azure.Identity;
using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    public class VideoIndexer(VideoIndexerClient videoIndexer, IVideoBlobStore blobStore, ILogger<VideoIndexer> logger)
    {
        private const string SkillName = "video-indexer";

        [Function(SkillName)]
        public async Task<IActionResult> RunVideoIndexer(
            [HttpTrigger(AuthorizationLevel.Function, "post")] HttpRequest req)
        {
            IEnumerable<WebApiRequestRecord>? records;
            try
            {
                records = await WebApiSkillHelpers.GetRequestRecordsAsync(req);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                records = null;
            }
            if (records == null || records.Any(record => record == null))
            {
                logger.LogWarning("Invalid request record array.");
                return new BadRequestObjectResult($"{SkillName} - Invalid request record array.");
            }

            var response = await WebApiSkillHelpers.ProcessRequestRecordsAsync(SkillName, records, async (input, output) =>
            {
                var videoUrl = input.Data?.GetValueOrDefault("metadata_storage_path") as string;
                var videoName = input.Data?.GetValueOrDefault("metadata_storage_name") as string;
                if (string.IsNullOrWhiteSpace(videoUrl) || string.IsNullOrWhiteSpace(videoName))
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Inputs 'metadata_storage_path' and 'metadata_storage_name' are required." });
                    return output;
                }

                try
                {
                    var readUrl = await blobStore.CreateReadUrlAsync(videoUrl, req.HttpContext.RequestAborted);
                    // The original path is stored as the external ID so the callback can link insights back to the source blob.
                    var callbackToken = videoIndexer.HasCallback ? VideoSubmissionToken.Create() : null;
                    string? tokenHash = null;
                    if (callbackToken is not null && !VideoSubmissionToken.TryHash(callbackToken, out tokenHash))
                    {
                        throw new InvalidOperationException("Couldn't create a valid Video Indexer callback token.");
                    }
                    if (tokenHash is not null)
                    {
                        await blobStore.RegisterVideoSubmissionAsync(tokenHash, videoUrl, req.HttpContext.RequestAborted);
                    }

                    var videoId = await videoIndexer.UploadVideoAsync(readUrl, videoName, videoUrl, callbackToken, req.HttpContext.RequestAborted);
                    output.Data["videoId"] = videoId;
                    logger.LogInformation("Submitted video for indexing. Video Indexer ID: {VideoId}", videoId);
                    if (tokenHash is not null)
                    {
                        try
                        {
                            await blobStore.AssociateVideoIdAsync(tokenHash, videoId, req.HttpContext.RequestAborted);
                        }
                        catch (Exception error) when (error is RequestFailedException or AuthenticationFailedException)
                        {
                            // The callback can validate the accepted video against the registered source URL.
                            logger.LogWarning("Couldn't save the callback association for submitted Video Indexer ID {VideoId}.", videoId);
                            output.Warnings.Add(new WebApiErrorWarningContract
                            {
                                Message = "The video was submitted, but its Video Indexer ID couldn't be saved with the callback registration."
                            });
                        }
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = error.Message });
                }
                catch (HttpRequestException error)
                {
                    logger.LogWarning("{Message}", error.Message);
                    output.Errors.Add(new WebApiErrorWarningContract { Message = $"{error.Message} Check the identity's role assignments." });
                }
                catch (RequestFailedException error)
                {
                    logger.LogWarning("Blob Storage request failed: status {Status}, error code {ErrorCode}.", error.Status, error.ErrorCode);
                    output.Errors.Add(new WebApiErrorWarningContract
                    {
                        Message = $"A Blob Storage request failed (status {error.Status}, error code {error.ErrorCode}). Check the identity's role assignments on the video storage account and the callback state container."
                    });
                }
                catch (AuthenticationFailedException)
                {
                    logger.LogWarning("Could not authenticate with the function's identity.");
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Could not authenticate with the function's identity." });
                }
                catch (JsonException error)
                {
                    logger.LogWarning("{Message}", error.Message);
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Video Indexer returned an unexpected response." });
                }

                return output;
            });

            return new OkObjectResult(response);
        }
    }
}