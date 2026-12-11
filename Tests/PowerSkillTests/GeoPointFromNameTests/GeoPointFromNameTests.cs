// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using AzureCognitiveSearch.PowerSkills.Common;
using AzureCognitiveSearch.PowerSkills.Geo.GeoPointFromName;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;

namespace AzureCognitiveSearch.PowerSkills.Tests.GeoPointFromNameTests
{
    [TestClass]
    public class GeoPointFromNameTests
    {
        private const string GeocodeResponse = """
            {
              "type": "FeatureCollection",
              "features": [
                {
                  "type": "Feature",
                  "properties": {
                    "address": { "formattedAddress": "15127 NE 24th St, Redmond, WA 98052" },
                    "type": "Address",
                    "confidence": "High"
                  },
                  "geometry": { "type": "Point", "coordinates": [ -122.138681, 47.630358 ] }
                },
                {
                  "type": "Feature",
                  "properties": { "type": "PopulatedPlace", "confidence": "Low" },
                  "geometry": { "type": "Point", "coordinates": [ -122.12, 47.67 ] }
                }
              ]
            }
            """;

        private static (GeoPointFromName skill, FakeHttpMessageHandler handler, FakeTokenCredential credential) CreateSkill(
            HttpStatusCode status, string body, string clientId = "maps-client-id")
        {
            var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(status, body));
            var credential = new FakeTokenCredential();
            var geocoder = new AzureMapsGeocoder(new HttpClient(handler), credential, clientId, null);
            return (new GeoPointFromName(geocoder, NullLogger<GeoPointFromName>.Instance), handler, credential);
        }

        private static async Task<WebApiResponseRecord> Run(GeoPointFromName skill, object data)
            => (await Helpers.QueryFunction(Helpers.BuildPayload(data), skill.RunGeoPointFromName)).Values.Single();

        [TestMethod]
        public async Task ReturnsGeoJsonPointInLongitudeLatitudeOrder()
        {
            var (skill, handler, credential) = CreateSkill(HttpStatusCode.OK, GeocodeResponse);

            var record = await Run(skill, new { address = "15127 NE 24th Street, Redmond & WA" });

            Assert.IsEmpty(record.Errors);
            var mainGeoPoint = (Dictionary<string, object>)record.Data["mainGeoPoint"];
            Assert.AreEqual("Point", mainGeoPoint["type"]);
            CollectionAssert.AreEqual(new[] { -122.138681, 47.630358 }, (double[])mainGeoPoint["coordinates"]);

            var results = (IReadOnlyList<GeocodingResult>)record.Data["results"];
            Assert.HasCount(2, results);
            Assert.AreEqual("15127 NE 24th St, Redmond, WA 98052", results[0].FormattedAddress);
            Assert.AreEqual("PopulatedPlace", results[1].Type);
            Assert.IsNull(results[1].FormattedAddress);

            var request = handler.Requests.Single();
            Assert.AreEqual(
                "https://atlas.microsoft.com/geocode?api-version=2026-01-01&query=15127%20NE%2024th%20Street%2C%20Redmond%20%26%20WA",
                request.RequestUri.AbsoluteUri);
            Assert.AreEqual("Bearer fake-token", request.Headers.Authorization.ToString());
            Assert.AreEqual("maps-client-id", request.Headers.GetValues("x-ms-client-id").Single());
            CollectionAssert.AreEqual(new[] { "https://atlas.microsoft.com/.default" }, credential.RequestedScopes.Single());
        }

        [TestMethod]
        public async Task NoMatchReturnsWarningWithoutGeoPoint()
        {
            var (skill, _, _) = CreateSkill(HttpStatusCode.OK, """{ "type": "FeatureCollection", "features": [] }""");

            var record = await Run(skill, new { address = "nowhere" });

            Assert.IsEmpty(record.Errors);
            Assert.HasCount(1, record.Warnings);
            Assert.IsFalse(record.Data.ContainsKey("mainGeoPoint"));
            Assert.IsEmpty((IReadOnlyList<GeocodingResult>)record.Data["results"]);
        }

        [TestMethod]
        public async Task ServiceFailureReturnsSanitizedRecordError()
        {
            var (skill, _, _) = CreateSkill(HttpStatusCode.Forbidden, """{ "error": { "message": "secret details" } }""");

            var record = await Run(skill, new { address = "Seattle" });

            Assert.HasCount(1, record.Errors);
            StringAssert.Contains(record.Errors[0].Message, "403");
            Assert.DoesNotContain("secret details", record.Errors[0].Message);
            Assert.IsEmpty(record.Data);
        }

        [TestMethod]
        public async Task InvalidInputDoesNotCallAzureMaps()
        {
            var (missingClientId, missingClientIdHandler, _) = CreateSkill(HttpStatusCode.OK, GeocodeResponse, clientId: "");
            var (valid, validHandler, _) = CreateSkill(HttpStatusCode.OK, GeocodeResponse);

            var noClientId = await Run(missingClientId, new { address = "Seattle" });
            var noAddress = await Run(valid, new { address = " " });

            StringAssert.Contains(noClientId.Errors.Single().Message, "AZURE_MAPS_CLIENT_ID");
            StringAssert.Contains(noAddress.Errors.Single().Message, "address");
            Assert.IsEmpty(missingClientIdHandler.Requests);
            Assert.IsEmpty(validHandler.Requests);
        }

        [TestMethod]
        public async Task InvalidRequestBodyReturnsBadRequest()
        {
            var (skill, _, _) = CreateSkill(HttpStatusCode.OK, GeocodeResponse);

            var result = await skill.RunGeoPointFromName(Helpers.CreateRequest("{ not json"));

            Assert.IsInstanceOfType<BadRequestObjectResult>(result);
        }
    }
}
