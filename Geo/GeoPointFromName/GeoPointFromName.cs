// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using System.Text.Json;
using Azure.Identity;
using AzureCognitiveSearch.PowerSkills.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace AzureCognitiveSearch.PowerSkills.Geo.GeoPointFromName
{
    public class GeoPointFromName(AzureMapsGeocoder geocoder, ILogger<GeoPointFromName> logger)
    {
        private const string SkillName = "geo-point-from-name";

        [Function(SkillName)]
        public async Task<IActionResult> RunGeoPointFromName(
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
                var address = input.Data?.GetValueOrDefault("address") as string;
                if (string.IsNullOrWhiteSpace(address))
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Input 'address' is required." });
                    return output;
                }

                try
                {
                    var results = await geocoder.GeocodeAsync(address, req.HttpContext.RequestAborted);
                    if (results.Count > 0)
                    {
                        output.Data["mainGeoPoint"] = new Dictionary<string, object>
                        {
                            ["type"] = "Point",
                            ["coordinates"] = results[0].Coordinates
                        };
                    }
                    else
                    {
                        output.Warnings.Add(new WebApiErrorWarningContract { Message = "Azure Maps didn't find a location for this address." });
                    }
                    output.Data["results"] = results;
                }
                catch (InvalidOperationException error)
                {
                    output.Errors.Add(new WebApiErrorWarningContract { Message = error.Message });
                }
                catch (HttpRequestException error)
                {
                    logger.LogWarning("Azure Maps geocoding failed with status {Status}.", (int?)error.StatusCode);
                    output.Errors.Add(new WebApiErrorWarningContract
                    {
                        Message = $"Azure Maps geocoding failed (status {(int?)error.StatusCode}). Check the account client ID and the identity's role assignment."
                    });
                }
                catch (AuthenticationFailedException)
                {
                    logger.LogWarning("Could not authenticate to Azure Maps.");
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Could not authenticate to Azure Maps." });
                }
                catch (JsonException)
                {
                    logger.LogWarning("Azure Maps returned a response that isn't valid JSON.");
                    output.Errors.Add(new WebApiErrorWarningContract { Message = "Azure Maps returned an invalid response." });
                }

                return output;
            });

            return new OkObjectResult(response);
        }
    }
}
