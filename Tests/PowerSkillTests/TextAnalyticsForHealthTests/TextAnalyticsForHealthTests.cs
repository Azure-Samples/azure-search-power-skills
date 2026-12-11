// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure.AI.TextAnalytics;
using Azure.Core.Pipeline;
using AzureCognitiveSearch.PowerSkills.Common;
using AzureCognitiveSearch.PowerSkills.Text.TextAnalyticsForHealth;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;

namespace AzureCognitiveSearch.PowerSkills.Tests.TextAnalyticsForHealthTests
{
    [TestClass]
    public class TextAnalyticsForHealthTests
    {
        private const string Endpoint = "https://contoso-language.cognitiveservices.azure.com";

        private const string JobResult = """
            {
              "jobId": "8a9d2f2e-2d3c-4f1e-9a51-3c1c2b6f7e10",
              "createdDateTime": "2026-01-01T00:00:00Z",
              "lastUpdatedDateTime": "2026-01-01T00:00:01Z",
              "expirationDateTime": "2026-01-02T00:00:00Z",
              "status": "succeeded",
              "errors": [],
              "tasks": {
                "completed": 1, "failed": 0, "inProgress": 0, "total": 1,
                "items": [
                  {
                    "kind": "HealthcareLROResults",
                    "lastUpdateDateTime": "2026-01-01T00:00:01Z",
                    "status": "succeeded",
                    "results": {
                      "documents": [
                        {
                          "id": "0",
                          "entities": [
                            { "offset": 0, "length": 5, "text": "100mg", "category": "Dosage", "confidenceScore": 1.0 },
                            {
                              "offset": 6, "length": 9, "text": "ibuprofen", "category": "MedicationName", "confidenceScore": 0.99,
                              "name": "ibuprofen", "assertion": { "certainty": "negative" },
                              "links": [ { "dataSource": "UMLS", "id": "C0020740" } ]
                            }
                          ],
                          "relations": [
                            {
                              "relationType": "DosageOfMedication",
                              "confidenceScore": 0.98,
                              "entities": [
                                { "ref": "#/results/documents/0/entities/0", "role": "Dosage" },
                                { "ref": "#/results/documents/0/entities/1", "role": "Medication" }
                              ]
                            }
                          ],
                          "warnings": []
                        }
                      ],
                      "errors": [],
                      "modelVersion": "2023-04-15"
                    }
                  }
                ]
              }
            }
            """;

        private static (TextAnalyticsForHealth skill, FakeHttpMessageHandler handler) CreateSkill(
            Func<HttpRequestMessage, HttpResponseMessage> respond, string endpoint = Endpoint)
        {
            var handler = new FakeHttpMessageHandler(respond);
            var options = new TextAnalyticsClientOptions { Transport = new HttpClientTransport(new HttpClient(handler)) };
            options.Retry.MaxRetries = 0;
            var analyzer = new HealthcareEntityAnalyzer(endpoint, new FakeTokenCredential(), options);
            return (new TextAnalyticsForHealth(analyzer, NullLogger<TextAnalyticsForHealth>.Instance), handler);
        }

        private static HttpResponseMessage RespondWithJob(HttpRequestMessage request)
        {
            if (request.Method == HttpMethod.Post)
            {
                var accepted = new HttpResponseMessage(HttpStatusCode.Accepted);
                accepted.Headers.Add("Operation-Location", $"{Endpoint}/language/analyze-text/jobs/8a9d2f2e-2d3c-4f1e-9a51-3c1c2b6f7e10?api-version=2023-04-01");
                return accepted;
            }
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, JobResult);
        }

        private static async Task<WebApiResponseRecord> Run(TextAnalyticsForHealth skill, object data)
            => (await Helpers.QueryFunction(Helpers.BuildPayload(data), skill.Run)).Values.Single();

        [TestMethod]
        public async Task ReturnsEntitiesAndRelationsWithStringRelationType()
        {
            var (skill, handler) = CreateSkill(RespondWithJob);

            var record = await Run(skill, new { text = "100mg ibuprofen", languageCode = "en" });

            Assert.IsEmpty(record.Errors);
            Assert.AreEqual("succeeded", record.Data["status"]);
            var entities = (IReadOnlyList<HealthcareEntityResult>)record.Data["entities"];
            Assert.HasCount(2, entities);
            Assert.AreEqual("Dosage", entities[0].Category);
            Assert.AreEqual("negative", entities[1].Assertion.Certainty);
            Assert.AreEqual("C0020740", entities[1].DataSources.Single().EntityId);

            var relation = ((IReadOnlyList<HealthcareRelationResult>)record.Data["relations"]).Single();
            Assert.AreEqual("DosageOfMedication", relation.RelationType);
            CollectionAssert.AreEqual(new[] { "Dosage", "Medication" }, relation.Roles.Select(role => role.Name).ToArray());
            Assert.AreEqual("ibuprofen", relation.Roles[1].Entity.Text);

            Assert.AreEqual("Bearer fake-token", handler.Requests[0].Headers.Authorization.ToString());
            Assert.IsFalse(handler.Requests.Any(request => request.Headers.Contains("Ocp-Apim-Subscription-Key")));
        }

        [TestMethod]
        public async Task ServiceFailureReturnsRecordError()
        {
            var (skill, _) = CreateSkill(_ => FakeHttpMessageHandler.Json(HttpStatusCode.Forbidden,
                """{ "error": { "code": "PermissionDenied", "message": "Principal does not have access." } }"""));

            var record = await Run(skill, new { text = "100mg ibuprofen" });

            StringAssert.Contains(record.Errors.Single().Message, "403");
            Assert.IsEmpty(record.Data);
        }

        [TestMethod]
        public async Task MissingEndpointOrTextReturnsRecordErrorsWithoutCallingService()
        {
            var (unconfigured, unconfiguredHandler) = CreateSkill(RespondWithJob, endpoint: "");
            var (configured, configuredHandler) = CreateSkill(RespondWithJob);

            var noEndpoint = await Run(unconfigured, new { text = "100mg ibuprofen" });
            var noText = await Run(configured, new { languageCode = "en" });

            StringAssert.Contains(noEndpoint.Errors.Single().Message, "TEXT_ANALYTICS_API_ENDPOINT");
            StringAssert.Contains(noText.Errors.Single().Message, "text");
            Assert.IsEmpty(unconfiguredHandler.Requests);
            Assert.IsEmpty(configuredHandler.Requests);
        }
    }
}
