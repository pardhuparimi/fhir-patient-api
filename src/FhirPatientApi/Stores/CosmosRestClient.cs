using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Stores;

/// <summary>
/// Minimal client for the Azure Cosmos DB SQL API over its REST interface,
/// using only the BCL (HttpClient + HMAC-SHA256 signing). No Cosmos SDK
/// package is referenced — the sandbox this was written in cannot restore
/// NuGet packages, and the REST API is stable and fully sufficient for a
/// five-resource store. If the project later moves to the SDK, only this
/// class changes; <see cref="CosmosFhirStore"/> talks to it, not to HTTP.
///
/// Auth follows the Cosmos DB REST documentation: the string to sign is
/// "{verb}\n{resourceType}\n{resourceLink}\n{date}\n\n" (verb, resource
/// type and date lowercased), signed with HMAC-SHA256 over the
/// base64-decoded master key, sent as
/// "type=master&ver=1.0&sig={base64}". The connection string is the
/// standard Cosmos format:
/// "AccountEndpoint=https://&lt;account&gt;.documents.azure.com:443/;AccountKey=&lt;base64&gt;".
///
/// Documents live in a single container partitioned by /resourceType, so
/// every point read/write/delete carries the resource type as its
/// partition key, and every query is scoped to one partition.
/// </summary>
public sealed class CosmosRestClient
{
    private const string ApiVersion = "2018-12-31";

    private static readonly HttpClient SharedHttpClient = new();

    private readonly HttpClient _http;
    private readonly string _endpoint;
    private readonly byte[] _masterKey;
    private readonly string _databaseName;
    private readonly string _containerName;

    public CosmosRestClient(string endpoint, string base64MasterKey, string databaseName, string containerName, HttpClient? http = null)
    {
        _endpoint = endpoint.TrimEnd('/');
        _masterKey = Convert.FromBase64String(base64MasterKey);
        _databaseName = databaseName;
        _containerName = containerName;
        _http = http ?? SharedHttpClient;
    }

    public static CosmosRestClient FromConnectionString(string connectionString, string databaseName, string containerName, HttpClient? http = null)
    {
        var (endpoint, key) = ParseConnectionString(connectionString);
        return new CosmosRestClient(endpoint, key, databaseName, containerName, http);
    }

    /// <summary>Parses a Cosmos connection string into (endpoint, base64 key).</summary>
    public static (string Endpoint, string Key) ParseConnectionString(string connectionString)
    {
        string? endpoint = null;
        string? key = null;
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var name = part[..eq].Trim();
            var value = part[(eq + 1)..].Trim();
            if (string.Equals(name, "AccountEndpoint", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = value;
            }
            else if (string.Equals(name, "AccountKey", StringComparison.OrdinalIgnoreCase))
            {
                key = value;
            }
        }

        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException(
                "Cosmos connection string must contain AccountEndpoint and AccountKey.",
                nameof(connectionString));
        }

        return (endpoint, key);
    }

    /// <summary>
    /// The exact string that gets HMAC-signed, per the Cosmos DB REST
    /// documentation. Verb, resource type and date are lowercased; the
    /// resource link keeps its case; the payload ends with two newlines
    /// (the trailing empty line is part of the format).
    /// </summary>
    public static string BuildStringToSign(string verb, string resourceType, string resourceLink, string utcDate) =>
        $"{verb.ToLowerInvariant()}\n{resourceType.ToLowerInvariant()}\n{resourceLink}\n{utcDate.ToLowerInvariant()}\n\n";

    /// <summary>Builds the "type=master&ver=1.0&sig=..." Authorization header value.</summary>
    public static string BuildAuthorizationHeader(byte[] masterKey, string verb, string resourceType, string resourceLink, string utcDate)
    {
        var stringToSign = BuildStringToSign(verb, resourceType, resourceLink, utcDate);
        using var hmac = new HMACSHA256(masterKey);
        var signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        return $"type=master&ver=1.0&sig={Uri.EscapeDataString(signature)}";
    }

    /// <summary>Reads one document. Returns null when it does not exist (404).</summary>
    public async Task<string?> ReadDocumentAsync(string resourceType, string id, CancellationToken cancellationToken = default)
    {
        var (request, _) = BuildRequest(
            HttpMethod.Get,
            DocsLink(id),
            partitionKey: resourceType);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates or replaces a document (upsert). The JSON must contain "id".</summary>
    public async Task UpsertDocumentAsync(string resourceType, string fhirJson, CancellationToken cancellationToken = default)
    {
        var (request, _) = BuildRequest(
            HttpMethod.Post,
            DocsLink(),
            partitionKey: resourceType,
            body: fhirJson,
            contentType: "application/json");
        request.Headers.Add("x-ms-documentdb-is-upsert", "true");
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    /// <summary>Deletes one document. A missing document (404) is not an error.</summary>
    public async Task DeleteDocumentAsync(string resourceType, string id, CancellationToken cancellationToken = default)
    {
        var (request, _) = BuildRequest(
            HttpMethod.Delete,
            DocsLink(id),
            partitionKey: resourceType);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a Cosmos SQL query scoped to one resource-type partition and
    /// returns each matching document as raw JSON. Follows continuation
    /// tokens until the result set is exhausted.
    /// </summary>
    public async Task<IReadOnlyList<string>> QueryDocumentsAsync(
        string resourceType,
        string sql,
        IReadOnlyDictionary<string, object?> parameters,
        CancellationToken cancellationToken = default)
    {
        var results = new List<string>();
        string? continuation = null;
        do
        {
            var body = JsonSerializer.Serialize(new
            {
                query = sql,
                parameters = parameters.Select(p => new { name = p.Key, value = p.Value }).ToArray(),
            });
            var (request, _) = BuildRequest(
                HttpMethod.Post,
                DocsLink(),
                partitionKey: resourceType,
                body: body,
                contentType: "application/query+json");
            request.Headers.Add("x-ms-documentdb-isquery", "true");
            request.Headers.Add("x-ms-max-item-count", "100");
            if (continuation is not null)
            {
                request.Headers.Add("x-ms-continuation", continuation);
            }

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            await EnsureSuccessAsync(response).ConfigureAwait(false);
            var page = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(page);
            if (doc.RootElement.TryGetProperty("Documents", out var documents))
            {
                foreach (var element in documents.EnumerateArray())
                {
                    results.Add(element.GetRawText());
                }
            }

            continuation = response.Headers.TryGetValues("x-ms-continuation", out var values)
                ? values.FirstOrDefault()
                : null;
        }
        while (continuation is not null);

        return results;
    }

    private string DocsLink(string? documentId = null) =>
        documentId is null
            ? $"dbs/{_databaseName}/colls/{_containerName}"
            : $"dbs/{_databaseName}/colls/{_containerName}/docs/{documentId}";

    private string DocsUrl(string? documentId = null) =>
        documentId is null
            ? $"{_endpoint}/dbs/{_databaseName}/colls/{_containerName}/docs"
            : $"{_endpoint}/dbs/{_databaseName}/colls/{_containerName}/docs/{Uri.EscapeDataString(documentId)}";

    private (HttpRequestMessage Request, string UtcDate) BuildRequest(
        HttpMethod method,
        string resourceLink,
        string? partitionKey,
        string? body = null,
        string? contentType = null)
    {
        // Cosmos expects the RFC1123 date in GMT; the string-to-sign uses
        // the lowercased form of the same value.
        var utcDate = DateTime.UtcNow.ToString("r", System.Globalization.CultureInfo.InvariantCulture);

        // Every link this client builds addresses the docs resource
        // (the collection for create/query, one document for read/delete),
        // so the signed resource type is always "docs".
        var documentId = resourceLink.Contains("/docs/", StringComparison.Ordinal)
            ? resourceLink.Split('/').Last()
            : null;
        var request = new HttpRequestMessage(method, DocsUrl(documentId));
        request.Headers.Add("x-ms-date", utcDate);
        request.Headers.Add("x-ms-version", ApiVersion);
        // The Cosmos Authorization value ("type=master&ver=1.0&sig=...")
        // contains '=' characters, which fail HttpHeaders' format
        // validation — add it without validation, as the Cosmos REST
        // documentation's own .NET samples do.
        request.Headers.TryAddWithoutValidation("Authorization", BuildAuthorizationHeader(_masterKey, method.Method, "docs", resourceLink, utcDate));
        if (partitionKey is not null)
        {
            request.Headers.Add("x-ms-documentdb-partitionkey", JsonSerializer.Serialize(new[] { partitionKey }));
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType ?? "application/json");
        }

        return (request, utcDate);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        throw new HttpRequestException(
            $"Cosmos DB request failed ({(int)response.StatusCode} {response.StatusCode}): {Truncate(body, 500)}");
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "…";
}
