// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.WebUtilities;

namespace AzureCognitiveSearch.PowerSkills.Video.VideoIndexer
{
    public sealed class CallbackTokenTelemetryInitializer : ITelemetryInitializer
    {
        public void Initialize(ITelemetry telemetry)
        {
            if (telemetry is RequestTelemetry { Url: { } url } request)
            {
                request.Url = RemoveCallbackToken(url);
            }
            else if (telemetry is DependencyTelemetry dependency
                && Uri.TryCreate(dependency.Data, UriKind.Absolute, out var dependencyUrl))
            {
                dependency.Data = RemoveCallbackToken(dependencyUrl).AbsoluteUri;
            }
        }

        private static Uri RemoveCallbackToken(Uri url)
        {
            var safeUrl = new UriBuilder(url) { Query = string.Empty }.Uri.ToString();
            foreach (var parameter in QueryHelpers.ParseQuery(url.Query))
            {
                if (string.Equals(parameter.Key, VideoSubmissionToken.QueryParameterName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var value in parameter.Value)
                {
                    var safeValue = value ?? string.Empty;
                    if (string.Equals(parameter.Key, "callbackUrl", StringComparison.OrdinalIgnoreCase)
                        && Uri.TryCreate(value, UriKind.Absolute, out var callbackUrl))
                    {
                        safeValue = RemoveCallbackToken(callbackUrl).AbsoluteUri;
                    }
                    else if (string.Equals(parameter.Key, "videoUrl", StringComparison.OrdinalIgnoreCase)
                        && Uri.TryCreate(value, UriKind.Absolute, out var videoUrl))
                    {
                        safeValue = new UriBuilder(videoUrl) { Query = string.Empty }.Uri.AbsoluteUri;
                    }
                    safeUrl = QueryHelpers.AddQueryString(safeUrl, parameter.Key, safeValue);
                }
            }
            return new Uri(safeUrl);
        }
    }
}
