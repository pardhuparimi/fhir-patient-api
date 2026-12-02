using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class PatientFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<PatientFunctions> _logger;

    public PatientFunctions(FhirService service, ILogger<PatientFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreatePatient")]
    public async Task<HttpResponseData> CreatePatient(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "Patient")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreatePatientAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await WriteFhirAsync(response, result.Json);
        if (result.StatusCode == 201 && result.ResourceId is not null)
        {
            response.Headers.Add("Location", $"/api/Patient/{result.ResourceId}");
        }

        _logger.LogInformation("CreatePatient -> {StatusCode}", result.StatusCode);
        return response;
    }

    [Function("GetPatient")]
    public async Task<HttpResponseData> GetPatient(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Patient/{id}")] HttpRequestData req,
        string id)
    {
        var result = await _service.GetPatientAsync(id);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await WriteFhirAsync(response, result.Json);
        return response;
    }

    [Function("SearchPatients")]
    public async Task<HttpResponseData> SearchPatients(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "Patient")] HttpRequestData req)
    {
        var result = await _service.SearchPatientsAsync(
            QueryHelper.Get(req.Url, "name"),
            QueryHelper.Get(req.Url, "birthdate"));
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await WriteFhirAsync(response, result.Json);
        return response;
    }

    internal static async Task WriteFhirAsync(HttpResponseData response, string json)
    {
        response.Headers.Add("Content-Type", "application/fhir+json");
        await response.WriteStringAsync(json);
    }
}
