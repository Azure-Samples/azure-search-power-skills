// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.

using Azure.Core;
using Azure.Identity;
using AzureCognitiveSearch.PowerSkills.Video.VideoIndexer;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
builder.ConfigureFunctionsWebApplication();

builder.Services
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();
builder.Services.AddSingleton<ITelemetryInitializer, CallbackTokenTelemetryInitializer>();

TokenCredential credential = builder.Environment.IsDevelopment()
    ? new DefaultAzureCredential()
    : new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned);

var callbackUrl = builder.Configuration["VIDEO_INDEXER_CALLBACK_URL"];
if (!builder.Environment.IsDevelopment() && string.IsNullOrWhiteSpace(callbackUrl)
    && !string.IsNullOrWhiteSpace(builder.Configuration["WEBSITE_HOSTNAME"]))
{
    callbackUrl = $"https://{builder.Configuration["WEBSITE_HOSTNAME"]}/api/{VideoIndexingCallback.FunctionName}";
}

builder.Services.AddSingleton(_ => new VideoIndexerClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(60)
    },
    credential,
    builder.Configuration["VIDEO_INDEXER_RESOURCE_ID"],
    callbackUrl));

builder.Services.AddSingleton<IVideoBlobStore>(_ => new BlobVideoStore(
    credential,
    builder.Configuration["VIDEO_CONTAINER_URL"],
    builder.Configuration["INSIGHTS_CONTAINER_URL"],
    builder.Configuration["VIDEO_INDEXER_CALLBACK_STATE_CONTAINER_URL"]));

builder.Build().Run();