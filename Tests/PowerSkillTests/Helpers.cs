// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.  

using Azure.Core;
using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System.Net;
using System.Text;

namespace AzureCognitiveSearch.PowerSkills.Tests
{
    public static class Helpers
    {
        private static readonly JsonSerializerSettings _jsonSettings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver()
        };

        public static async Task<object> QuerySkill(
            Func<HttpRequest, Task<IActionResult>> skillFunction,
            object payload,
            string outputPath)
        {
            WebApiSkillResponse skillOutput = await QueryFunction(BuildPayload(payload), skillFunction);
            return skillOutput.Values[0].Data.TryGetValue(outputPath, out object output) ? output : null;
        }

        public static async Task<WebApiSkillResponse> QueryFunction(string inputText, Func<HttpRequest, Task<IActionResult>> function)
        {
            var response = (OkObjectResult)await function(CreateRequest(inputText));
            return (WebApiSkillResponse)response.Value;
        }

        public static async Task<string> QueryFunctionAndSerialize(string inputText, Func<HttpRequest, Task<IActionResult>> function)
            => JsonConvert.SerializeObject(await QueryFunction(inputText, function), _jsonSettings);

        public static HttpRequest CreateRequest(string body)
        {
            var request = new DefaultHttpContext().Request;
            request.Method = "POST";
            request.ContentType = "application/json; charset=utf-8";
            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            return request;
        }

        public static string BuildPayload(object data)
            => JsonConvert.SerializeObject(new
            {
                Values = new object[]
                {
                    new
                    {
                        RecordId = "1",
                        Data = data,
                        Errors = Array.Empty<string>(),
                        Warnings = Array.Empty<string>()
                    }
                }
            }, _jsonSettings);

        public static void AssertJsonEquals(string expectedJson, string actualJson, string message = null) =>
            AssertJsonEquals(JToken.Parse(expectedJson), JToken.Parse(actualJson), message);

        public static void AssertJsonEquals(JToken expected, JToken actual, string message = null) =>
            Assert.IsTrue(
                JToken.DeepEquals(expected, actual),
                $"Expected JSON to match. Expected: <{expected}>\nActual: <{actual}> {message}");
    }

    public sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new List<HttpRequestMessage>();

        public static HttpResponseMessage Json(HttpStatusCode status, string json)
            => new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    public sealed class FakeTokenCredential : TokenCredential
    {
        public List<string[]> RequestedScopes { get; } = new List<string[]>();

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        {
            RequestedScopes.Add(requestContext.Scopes);
            return new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
            => new ValueTask<AccessToken>(GetToken(requestContext, cancellationToken));
    }
}