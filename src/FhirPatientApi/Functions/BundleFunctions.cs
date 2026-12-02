using System.Net;
using FhirPatientApi.Services;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;

namespace FhirPatientApi.Functions;

public sealed class BundleFunctions
{
    private readonly FhirService _service;
    private readonly ILogger<BundleFunctions> _logger;

    public BundleFunctions(FhirService service, ILogger<BundleFunctions> logger)
    {
        _service = service;
        _logger = logger;
    }

    [Function("CreateBundle")]
    public async Task<HttpResponseData> CreateBundle(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "Bundle")] HttpRequestData req)
    {
        var body = await req.ReadAsStringAsync() ?? string.Empty;
        var result = await _service.CreateBundleAsync(body);
        var response = req.CreateResponse((HttpStatusCode)result.StatusCode);
        await PatientFunctions.WriteFhirAsync(response, result.Json);
        _logger.LogInformation("CreateBundle -> {StatusCode}", result.StatusCode);
        return response;
    }
}
