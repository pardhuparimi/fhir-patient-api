using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class EncounterFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<EncounterFunctions> _logger;

    public EncounterFunctions(FhirService service, ILogger<EncounterFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreateEncounter")]
    public async Task<HttpResponseData> CreateEncounter(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "Encounter")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreateEncounterAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        if (result.StatusCode == 201 && result.ResourceId is not null)
        {
            response.Headers.Add("Location", $"/api/Encounter/{result.ResourceId}");
        }

        _logger.LogInformation("CreateEncounter -> {StatusCode}", result.StatusCode);
        return response;
    }

    [Function("GetEncounter")]
    public async Task<HttpResponseData> GetEncounter(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Encounter/{id}")] HttpRequestData req,
        string id)
    {
        var result = await _service.GetEncounterAsync(id);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }

    [Function("SearchEncounters")]
    public async Task<HttpResponseData> SearchEncounters(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Encounter")] HttpRequestData req)
    {
        var result = await _service.SearchEncountersAsync(
            QueryHelper.Get(req.Url, "patient"),
            QueryHelper.Get(req.Url, "status"));
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }
}
