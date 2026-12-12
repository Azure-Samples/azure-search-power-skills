// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

#nullable enable

using System.Net;
using AzureCognitiveSearch.PowerSkills.Video.VideoIndexer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;

namespace AzureCognitiveSearch.PowerSkills.Tests.VideoTests
{
    [TestClass]
    public class VideoIndexerTests
    {
        private const string ResourceId = "/subscriptions/sub/resourceGroups/rg/providers/Microsoft.VideoIndexer/accounts/vi";
        private const string AccountId = "11111111-2222-3333-4444-555555555555";
        private const string VideoUrl = "https://videos.blob.core.windows.net/videos/folder/clip%201.mp4";
        private const string CallbackUrl = "https://app.azurewebsites.net/api/video-indexer-callback";

        private static FakeHttpMessageHandler CreateVideoIndexerHandler(string indexJson = "{}")
            => new FakeHttpMessageHandler(request =>
            {
                var url = request.RequestUri!.AbsoluteUri;
                if (url.StartsWith("https://management.azure.com") && url.Contains("/generateAccessToken"))
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"accessToken\":\"vi-token\"}");
                if (url.StartsWith("https://management.azure.com"))
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, $"{{\"location\":\"East US\",\"properties\":{{\"accountId\":\"{AccountId}\"}}}}");
                if (request.Method == HttpMethod.Post && url.Contains("/Videos?"))
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{\"id\":\"abc123\"}");
                if (url.EndsWith("/Videos/abc123/Index"))
                    return FakeHttpMessageHandler.Json(HttpStatusCode.OK, indexJson);
                return FakeHttpMessageHandler.Json(HttpStatusCode.NotFound, "{\"ErrorType\":\"NOT_FOUND\"}");
            });

        [TestMethod]
        public async Task UploadsVideoWithArmTokenSignedUrlAndExternalId()
        {
            var handler = CreateVideoIndexerHandler();
            var credential = new FakeTokenCredential();
            var blobStore = new FakeBlobStore();
            var skill = new VideoIndexer(new VideoIndexerClient(new HttpClient(handler), credential, ResourceId, CallbackUrl),
                blobStore, NullLogger<VideoIndexer>.Instance);

            var payload = Helpers.BuildPayload(new { metadata_storage_path = VideoUrl, metadata_storage_name = "clip 1.mp4" });
            var first = await Helpers.QueryFunction(payload, skill.RunVideoIndexer);
            await Helpers.QueryFunction(payload, skill.RunVideoIndexer);

            Assert.AreEqual("abc123", first.Values[0].Data["videoId"]);
            Assert.AreEqual(0, first.Values[0].Errors.Count);
            CollectionAssert.AreEqual(new[] { VideoUrl, VideoUrl }, blobStore.ReadUrlRequests);
            Assert.IsTrue(credential.RequestedScopes.All(scopes => scopes.Single() == "https://management.azure.com/.default"));

            // The account lookup and Video Indexer token are cached across requests.
            Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/accounts/vi")));
            Assert.AreEqual(1, handler.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/generateAccessToken")));

            var upload = handler.Requests.First(r => r.RequestUri!.Host == "api.videoindexer.ai");
            Assert.AreEqual($"/eastus/Accounts/{AccountId}/Videos", upload.RequestUri!.AbsolutePath);
            Assert.AreEqual("vi-token", upload.Headers.Authorization!.Parameter);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(upload.RequestUri.Query);
            Assert.AreEqual(VideoUrl, query["externalId"].ToString());
            Assert.AreEqual(FakeBlobStore.SignedUrl, query["videoUrl"].ToString());
            var callbackUri = new Uri(query["callbackUrl"].ToString());
            Assert.AreEqual(CallbackUrl, $"{callbackUri.Scheme}://{callbackUri.Authority}{callbackUri.AbsolutePath}");
            var callbackQuery = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(callbackUri.Query);
            Assert.IsTrue(VideoSubmissionToken.TryHash(callbackQuery[VideoSubmissionToken.QueryParameterName], out var tokenHash));
            Assert.IsTrue(blobStore.Submissions.TryGetValue(tokenHash, out var submission));
            Assert.AreEqual(VideoUrl, submission!.SourceVideoUrl);
            Assert.AreEqual("abc123", submission.VideoId);
            Assert.AreEqual("Private", query["privacy"].ToString());
            Assert.IsFalse(query.ContainsKey("accessToken"));
        }

        [TestMethod]
        public async Task ReturnsRecordErrorsForMissingInputsAndInvalidConfiguration()
        {
            var skill = new VideoIndexer(new VideoIndexerClient(new HttpClient(CreateVideoIndexerHandler()), new FakeTokenCredential(), "not-a-resource-id", null),
                new FakeBlobStore(), NullLogger<VideoIndexer>.Instance);

            var missing = await Helpers.QueryFunction(Helpers.BuildPayload(new { metadata_storage_name = "clip.mp4" }), skill.RunVideoIndexer);
            StringAssert.Contains(missing.Values[0].Errors[0].Message, "metadata_storage_path");

            var invalid = await Helpers.QueryFunction(Helpers.BuildPayload(new { metadata_storage_path = VideoUrl, metadata_storage_name = "clip.mp4" }), skill.RunVideoIndexer);
            StringAssert.Contains(invalid.Values[0].Errors[0].Message, "VIDEO_INDEXER_RESOURCE_ID");
        }

        [TestMethod]
        public void OnlySignsBlobsInTheConfiguredContainer()
        {
            var container = new Uri("https://videos.blob.core.windows.net/videos");

            Assert.IsTrue(BlobVideoStore.TryGetBlobName(container, VideoUrl, out var blobName));
            Assert.AreEqual("folder/clip 1.mp4", blobName);
            Assert.IsFalse(BlobVideoStore.TryGetBlobName(container, "https://videos.blob.core.windows.net/other/clip.mp4", out _));
            Assert.IsFalse(BlobVideoStore.TryGetBlobName(container, "https://other.blob.core.windows.net/videos/clip.mp4", out _));
            Assert.IsFalse(BlobVideoStore.TryGetBlobName(container, "https://videos.blob.core.windows.net/videos/clip.mp4?sv=1&sig=x", out _));
            Assert.IsFalse(BlobVideoStore.TryGetBlobName(container, "http://videos.blob.core.windows.net/videos/clip.mp4", out _));
            Assert.IsFalse(BlobVideoStore.TryGetBlobName(container, "https://videos.blob.core.windows.net/videos", out _));
        }

        [TestMethod]
        public void CallbackTokenIsRemovedFromRequestTelemetry()
        {
            var telemetry = new RequestTelemetry
            {
                Url = new Uri($"https://app.azurewebsites.net/api/video-indexer-callback?id=abc123&{VideoSubmissionToken.QueryParameterName}=secret&state=Processed")
            };

            new CallbackTokenTelemetryInitializer().Initialize(telemetry);

            Assert.AreEqual(
                "https://app.azurewebsites.net/api/video-indexer-callback?id=abc123&state=Processed",
                telemetry.Url!.AbsoluteUri);
        }

        [TestMethod]
        public void CallbackTokenIsRemovedFromVideoIndexerDependencyTelemetry()
        {
            var callbackUrl = $"https://app.azurewebsites.net/api/video-indexer-callback?{VideoSubmissionToken.QueryParameterName}=secret";
            var dependency = new DependencyTelemetry
            {
                Type = "Http",
                Data = $"https://api.videoindexer.ai/eastus/Accounts/account/Videos?callbackUrl={Uri.EscapeDataString(callbackUrl)}"
            };

            new CallbackTokenTelemetryInitializer().Initialize(dependency);

            Assert.IsFalse(dependency.Data!.Contains("secret", StringComparison.Ordinal));
            Assert.IsFalse(dependency.Data.Contains(VideoSubmissionToken.QueryParameterName, StringComparison.OrdinalIgnoreCase));
        }

        [TestMethod]
        public async Task CallbackWritesSimplifiedInsightsFromTheVideoIndex()
        {
            const string index = """
            {
              "id": "abc123", "name": "clip 1.mp4", "state": "Processed",
              "summarizedInsights": {
                "thumbnailId": "thumb-1",
                "faces": [ { "name": "Unknown #1" }, { "name": "Ada Lovelace" } ],
                "namedPeople": [ { "name": "Ada Lovelace" } ],
                "brands": [ { "name": "Contoso" } ],
                "namedLocations": [ { "name": "Seattle" } ],
                "keywords": [ { "name": "engine" } ],
                "labels": [ { "name": "outdoor" } ],
                "topics": [ { "name": "Engineering" } ],
                "sentiments": [ { "sentimentKey": "Positive" } ],
                "emotions": [ { "type": "Joy" } ]
              },
              "videos": [ { "externalId": "https://videos.blob.core.windows.net/videos/folder/clip%201.mp4",
                            "insights": { "transcript": [ { "text": "Hello" }, { "text": "world." } ] } } ]
            }
            """;
            var blobStore = new FakeBlobStore();
            var token = await RegisterSubmissionAsync(blobStore);
            var callback = new VideoIndexingCallback(
                new VideoIndexerClient(new HttpClient(CreateVideoIndexerHandler(index)), new FakeTokenCredential(), ResourceId, null),
                blobStore, NullLogger<VideoIndexingCallback>.Instance);

            var result = await callback.RunAsync(CreateCallbackRequest($"?id=abc123&state=Processed&{VideoSubmissionToken.QueryParameterName}={token}"));

            Assert.IsInstanceOfType<OkResult>(result);
            Assert.AreEqual("abc123", blobStore.WrittenVideoId);
            Assert.AreEqual("abc123", blobStore.Submissions.Values.Single().VideoId);
            Helpers.AssertJsonEquals("""
            {
              "content": "Hello world.",
              "keyPhrases": [ "engine", "outdoor", "Engineering", "Positive", "Joy" ],
              "organizations": [ "Contoso" ],
              "persons": [ "Ada Lovelace" ],
              "locations": [ "Seattle" ],
              "indexedVideoId": "abc123",
              "thumbnailId": "thumb-1",
              "originalVideoPath": "https://videos.blob.core.windows.net/videos/folder/clip%201.mp4",
              "originalVideoName": "clip 1.mp4"
            }
            """, blobStore.WrittenContent!.ToString());
        }

        [TestMethod]
        public async Task CallbackIgnoresUnprocessedStatesAndRejectsInvalidIds()
        {
            var handler = CreateVideoIndexerHandler("""{ "id": "abc123", "state": "Processing", "videos": [ { "externalId": "https://videos.blob.core.windows.net/videos/folder/clip%201.mp4" } ] }""");
            var blobStore = new FakeBlobStore();
            var token = await RegisterSubmissionAsync(blobStore, "abc123");
            var callback = new VideoIndexingCallback(
                new VideoIndexerClient(new HttpClient(handler), new FakeTokenCredential(), ResourceId, null),
                blobStore, NullLogger<VideoIndexingCallback>.Instance);

            Assert.IsInstanceOfType<UnauthorizedResult>(await callback.RunAsync(CreateCallbackRequest("?id=abc123&state=Processed")));
            Assert.IsInstanceOfType<UnauthorizedResult>(await callback.RunAsync(CreateCallbackRequest($"?id=../x&state=Processed&{VideoSubmissionToken.QueryParameterName}={token}")));
            Assert.IsInstanceOfType<OkResult>(await callback.RunAsync(CreateCallbackRequest($"?id=abc123&state=Failed&{VideoSubmissionToken.QueryParameterName}={token}")));
            Assert.AreEqual(0, handler.Requests.Count);

            // The callback doesn't trust the query state; it reads the state from Video Indexer.
            Assert.IsInstanceOfType<OkResult>(await callback.RunAsync(CreateCallbackRequest($"?id=abc123&state=Processed&{VideoSubmissionToken.QueryParameterName}={token}")));
            Assert.IsNull(blobStore.WrittenVideoId);
        }

        [TestMethod]
        public async Task CallbackRejectsUnknownTokenBeforeCallingVideoIndexer()
        {
            var handler = CreateVideoIndexerHandler();
            var blobStore = new FakeBlobStore();
            var callback = new VideoIndexingCallback(
                new VideoIndexerClient(new HttpClient(handler), new FakeTokenCredential(), ResourceId, null),
                blobStore, NullLogger<VideoIndexingCallback>.Instance);

            var result = await callback.RunAsync(CreateCallbackRequest($"?id=abc123&state=Processed&{VideoSubmissionToken.QueryParameterName}={VideoSubmissionToken.Create()}"));

            Assert.IsInstanceOfType<UnauthorizedResult>(result);
            Assert.AreEqual(0, handler.Requests.Count);
            Assert.IsNull(blobStore.WrittenVideoId);
        }

        [TestMethod]
        public async Task CallbackRejectsAnIdThatDoesNotMatchTheSubmission()
        {
            var handler = CreateVideoIndexerHandler();
            var blobStore = new FakeBlobStore();
            var token = await RegisterSubmissionAsync(blobStore, "abc123");
            var callback = new VideoIndexingCallback(
                new VideoIndexerClient(new HttpClient(handler), new FakeTokenCredential(), ResourceId, null),
                blobStore, NullLogger<VideoIndexingCallback>.Instance);

            var result = await callback.RunAsync(CreateCallbackRequest($"?id=other456&state=Processed&{VideoSubmissionToken.QueryParameterName}={token}"));

            Assert.IsInstanceOfType<NotFoundResult>(result);
            Assert.AreEqual(0, handler.Requests.Count);
            Assert.IsNull(blobStore.WrittenVideoId);
        }

        [TestMethod]
        public async Task CallbackRejectsAnIndexForAnotherSourceVideo()
        {
            var index = """{ "id": "abc123", "state": "Processed", "videos": [ { "externalId": "https://videos.blob.core.windows.net/videos/other.mp4" } ] }""";
            var handler = CreateVideoIndexerHandler(index);
            var blobStore = new FakeBlobStore();
            var token = await RegisterSubmissionAsync(blobStore);
            var callback = new VideoIndexingCallback(
                new VideoIndexerClient(new HttpClient(handler), new FakeTokenCredential(), ResourceId, null),
                blobStore, NullLogger<VideoIndexingCallback>.Instance);

            var result = await callback.RunAsync(CreateCallbackRequest($"?id=abc123&state=Processed&{VideoSubmissionToken.QueryParameterName}={token}"));

            Assert.IsInstanceOfType<NotFoundResult>(result);
            Assert.AreEqual(0, blobStore.InsightsWriteCount);
            Assert.IsNull(blobStore.Submissions.Values.Single().VideoId);
        }

        private static async Task<string> RegisterSubmissionAsync(FakeBlobStore blobStore, string? videoId = null)
        {
            var token = VideoSubmissionToken.Create();
            Assert.IsTrue(VideoSubmissionToken.TryHash(token, out var tokenHash));
            await blobStore.RegisterVideoSubmissionAsync(tokenHash, VideoUrl, CancellationToken.None);
            if (videoId is not null)
            {
                await blobStore.AssociateVideoIdAsync(tokenHash, videoId, CancellationToken.None);
            }
            return token;
        }

        private static HttpRequest CreateCallbackRequest(string query)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "POST";
            request.QueryString = new QueryString(query);
            return request;
        }

        private sealed class FakeBlobStore : IVideoBlobStore
        {
            public const string SignedUrl = "https://videos.blob.core.windows.net/videos/folder/clip%201.mp4?sv=fake&sig=fake";

            public List<string> ReadUrlRequests { get; } = new List<string>();
            public Dictionary<string, VideoSubmission> Submissions { get; } = new();
            public string? WrittenVideoId { get; private set; }
            public BinaryData? WrittenContent { get; private set; }
            public int InsightsWriteCount { get; private set; }

            public Task<Uri> CreateReadUrlAsync(string videoUrl, CancellationToken cancellationToken)
            {
                ReadUrlRequests.Add(videoUrl);
                return Task.FromResult(new Uri(SignedUrl));
            }

            public Task WriteInsightsAsync(string videoId, BinaryData content, CancellationToken cancellationToken)
            {
                WrittenVideoId = videoId;
                WrittenContent = content;
                InsightsWriteCount++;
                return Task.CompletedTask;
            }

            public Task RegisterVideoSubmissionAsync(string tokenHash, string sourceVideoUrl, CancellationToken cancellationToken)
            {
                Submissions.Add(tokenHash, new VideoSubmission(sourceVideoUrl, null, DateTimeOffset.UtcNow));
                return Task.CompletedTask;
            }

            public Task<VideoSubmission?> GetVideoSubmissionAsync(string tokenHash, CancellationToken cancellationToken)
                => Task.FromResult(Submissions.GetValueOrDefault(tokenHash));

            public Task AssociateVideoIdAsync(string tokenHash, string videoId, CancellationToken cancellationToken)
            {
                if (!Submissions.TryGetValue(tokenHash, out var submission))
                {
                    throw new InvalidOperationException("Submission doesn't exist.");
                }
                if (submission.VideoId is not null && submission.VideoId != videoId)
                {
                    throw new InvalidOperationException("Submission is already associated with another video.");
                }
                Submissions[tokenHash] = submission with { VideoId = videoId };
                return Task.CompletedTask;
            }
        }
    }
}