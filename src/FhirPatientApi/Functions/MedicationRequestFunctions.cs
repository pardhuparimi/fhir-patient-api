using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class MedicationRequestFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<MedicationRequestFunctions> _logger;

    public MedicationRequestFunctions(FhirService service, ILogger<MedicationRequestFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreateMedicationRequest")]
    public async Task<HttpResponseData> CreateMedicationRequest(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "MedicationRequest")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreateMedicationRequestAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        if (result.StatusCode == 201 && result.ResourceId is not null)
        {
            response.Headers.Add("Location", $"/api/MedicationRequest/{result.ResourceId}");
        }

        _logger.LogInformation("CreateMedicationRequest -> {StatusCode}", result.StatusCode);
        return response;
    }

    [Function("GetMedicationRequest")]
    public async Task<HttpResponseData> GetMedicationRequest(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "MedicationRequest/{id}")] HttpRequestData req,
        string id)
    {
        var result = await _service.GetMedicationRequestAsync(id);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }

    [Function("SearchMedicationRequests")]
    public async Task<HttpResponseData> SearchMedicationRequests(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "MedicationRequest")] HttpRequestData req)
    {
        var result = await _service.SearchMedicationRequestsAsync(
            QueryHelper.Get(req.Url, "patient"),
            QueryHelper.Get(req.Url, "status"));
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }
}
