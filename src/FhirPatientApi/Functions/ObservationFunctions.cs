using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class ObservationFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<ObservationFunctions> _logger;

    public ObservationFunctions(FhirService service, ILogger<ObservationFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreateObservation")]
    public async Task<HttpResponseData> CreateObservation(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "Observation")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreateObservationAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        if (result.StatusCode == 201 && result.ResourceId is not null)
        {
            response.Headers.Add("Location", $"/api/Observation/{result.ResourceId}");
        }

        _logger.LogInformation("CreateObservation -> {StatusCode}", result.StatusCode);
        return response;
    }

    [Function("GetObservation")]
    public async Task<HttpResponseData> GetObservation(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Observation/{id}")] HttpRequestData req,
        string id)
    {
        var result = await _service.GetObservationAsync(id);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }

    [Function("SearchObservations")]
    public async Task<HttpResponseData> SearchObservations(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Observation")] HttpRequestData req)
    {
        var result = await _service.SearchObservationsAsync(
            QueryHelper.Get(req.Url, "patient"),
            QueryHelper.Get(req.Url, "code"));
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }
}
