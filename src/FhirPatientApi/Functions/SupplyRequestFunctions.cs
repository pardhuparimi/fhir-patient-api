using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class SupplyRequestFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<SupplyRequestFunctions> _logger;

    public SupplyRequestFunctions(FhirService service, ILogger<SupplyRequestFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreateSupplyRequest")]
    public async Task<HttpResponseData> CreateSupplyRequest(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "SupplyRequest")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreateSupplyRequestAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        if (result.StatusCode == 201 && result.ResourceId is not null)
        {
            response.Headers.Add("Location", $"/api/SupplyRequest/{result.ResourceId}");
        }

        _logger.LogInformation("CreateSupplyRequest -> {StatusCode}", result.StatusCode);
        return response;
    }

    [Function("GetSupplyRequest")]
    public async Task<HttpResponseData> GetSupplyRequest(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "SupplyRequest/{id}")] HttpRequestData req,
        string id)
    {
        var result = await _service.GetSupplyRequestAsync(id);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }

    [Function("SearchSupplyRequests")]
    public async Task<HttpResponseData> SearchSupplyRequests(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "SupplyRequest")] HttpRequestData req)
    {
        var result = await _service.SearchSupplyRequestsAsync(
            QueryHelper.Get(req.Url, "status"),
            QueryHelper.Get(req.Url, "item"));
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }
}
