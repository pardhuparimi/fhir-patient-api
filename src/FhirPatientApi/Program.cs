using FhirPatientApi.Services;
using FhirPatientApi.Stores;
using Hl7.Fhir.Serialization;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var host = new HostBuilder()
    .ConfigureFunctionsWorkerDefaults()
    .ConfigureServices((context, services) =>
    {
        // Store selection: set Cosmos:ConnectionString to use Cosmos DB,
        // otherwise the in-memory store runs with no Azure account needed.
        // Connection string format:
        // "AccountEndpoint=https://<account>.documents.azure.com:443/;AccountKey=<base64>"
        // Database/container default to "fhir" / "fhir" (see infra/main.bicep).
        var cosmosConnection = context.Configuration["Cosmos:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(cosmosConnection))
        {
            var database = context.Configuration["Cosmos:DatabaseName"] ?? "fhir";
            var container = context.Configuration["Cosmos:ContainerName"] ?? "fhir";
            services.AddSingleton(_ =>
                CosmosRestClient.FromConnectionString(cosmosConnection, database, container));
            services.AddSingleton<IFhirStore, CosmosFhirStore>();
        }
        else
        {
            // In-memory store: no Azure subscription or Cosmos DB account
            // needed to run locally.
            services.AddSingleton<IFhirStore, InMemoryFhirStore>();
        }

        // Hl7.Fhir parsers/serializers are thread-safe and reusable.
        // We handle FHIR JSON as strings end-to-end so the Functions host's
        // System.Text.Json settings never re-case FHIR property names
        // (e.g. "birthDate" must stay camelCase per the FHIR spec).
        services.AddSingleton<FhirJsonParser>();
        services.AddSingleton<FhirJsonSerializer>();

        services.AddSingleton<FhirService>();
    })
    .Build();

host.Run();
