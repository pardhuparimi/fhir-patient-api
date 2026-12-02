using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace FhirPatientApi.Functions;

public sealed class MetadataFunction
{
    private readonly FhirService _service;

    public MetadataFunction(FhirService service)
    {
        _service = service;
    }

    [Function("GetMetadata")]
    public async Task<HttpResponseData> GetMetadata(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "metadata")] HttpRequestData req)
    {
        var result = _service.GetMetadata();
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        return response;
    }
}
