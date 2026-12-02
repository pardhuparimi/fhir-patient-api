using System.Net;
using System.Text;
using System.Text.Json;
using FhirPatientApi.Stores;
using Xunit;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Tests;

/// <summary>
/// Tests for the Cosmos DB store. Everything here runs without a live
/// Cosmos account: the signing, query-building and document-prep logic is
/// pure, and the HTTP layer is exercised through a fake handler.
/// </summary>
public sealed class CosmosStoreTests
{
    // ---- Signing ------------------------------------------------------

    [Fact]
    public void BuildStringToSign_MatchesDocumentedFormat()
    {
        // Format from the Cosmos DB REST documentation: verb, resource
        // type and date lowercased, resource link as-is, two trailing
        // newlines (the empty line is part of the format).
        var actual = CosmosRestClient.BuildStringToSign(
            "GET", "dbs", "dbs/ToDoList", "Thu, 27 Apr 2017 00:51:12 GMT");
        Assert.Equal("get\ndbs\ndbs/ToDoList\nthu, 27 apr 2017 00:51:12 gmt\n\n", actual);
    }

    [Fact]
    public void BuildAuthorizationHeader_HasMasterPrefixAnd32ByteSignature()
    {
        // Any valid 32-byte master key works here; this one is just the
        // bytes 0..31, base64-encoded.
        var key = Convert.FromBase64String(
            "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=");
        var header = CosmosRestClient.BuildAuthorizationHeader(
            key, "GET", "dbs", "dbs/ToDoList", "Thu, 27 Apr 2017 00:51:12 GMT");

        Assert.StartsWith("type=master&ver=1.0&sig=", header);
        var encoded = header["type=master&ver=1.0&sig=".Length..];
        var signature = Convert.FromBase64String(Uri.UnescapeDataString(encoded));
        Assert.Equal(32, signature.Length); // HMAC-SHA256 output
    }

    [Fact]
    public void ParseConnectionString_ExtractsEndpointAndKey()
    {
        var (endpoint, key) = CosmosRestClient.ParseConnectionString(
            "AccountEndpoint=https://myaccount.documents.azure.com:443/;AccountKey=QUJDREVGR0g=;");
        Assert.Equal("https://myaccount.documents.azure.com:443/", endpoint);
        Assert.Equal("QUJDREVGR0g=", key);
    }

    [Fact]
    public void ParseConnectionString_MissingKey_Throws()
    {
        Assert.Throws<ArgumentException>(() =>
            CosmosRestClient.ParseConnectionString(
                "AccountEndpoint=https://myaccount.documents.azure.com:443/;"));
    }

    // ---- Document prep -------------------------------------------------

    [Fact]
    public void PrepareDocument_InjectsIdAndResourceType()
    {
        var prepared = CosmosFhirStore.PrepareDocument(
            "Patient", "abc123",
            """{ "resourceType": "Patient", "name": [{ "family": "Doe", "given": ["Jane"] }] }""");

        using var doc = JsonDocument.Parse(prepared);
        Assert.Equal("abc123", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("Patient", doc.RootElement.GetProperty("resourceType").GetString());
        Assert.Equal("Doe", doc.RootElement.GetProperty("name")[0].GetProperty("family").GetString());
    }

    [Fact]
    public void PrepareDocument_OverwritesStaleIdWithSaveId()
    {
        var prepared = CosmosFhirStore.PrepareDocument(
            "Observation", "new-id",
            """{ "resourceType": "Observation", "id": "old-id", "status": "final" }""");

        using var doc = JsonDocument.Parse(prepared);
        Assert.Equal("new-id", doc.RootElement.GetProperty("id").GetString());
    }

    // ---- Query builders -------------------------------------------------

    [Fact]
    public void PatientSearch_NameOnly_SubstringOnFamilyAndGiven()
    {
        var (sql, parameters) = CosmosFhirStore.BuildPatientSearchQuery("Doe", null);
        Assert.Contains("CONTAINS(LOWER(n.family), @name)", sql);
        Assert.Contains("CONTAINS(LOWER(g), @name)", sql);
        Assert.DoesNotContain("birthDate", sql);
        Assert.Equal("doe", parameters["@name"]);
    }

    [Fact]
    public void PatientSearch_NameAndBirthdate_BothClauses()
    {
        var (sql, parameters) = CosmosFhirStore.BuildPatientSearchQuery("Doe", "1985-04-12");
        Assert.Contains("c.birthDate = @birthDate", sql);
        Assert.Equal("1985-04-12", parameters["@birthDate"]);
    }

    [Fact]
    public void PatientSearch_NoFilters_BareSelect()
    {
        var (sql, parameters) = CosmosFhirStore.BuildPatientSearchQuery(null, null);
        Assert.Equal("SELECT * FROM c", sql);
        Assert.Empty(parameters);
    }

    [Fact]
    public void ObservationSearch_PatientAndCode()
    {
        var (sql, parameters) = CosmosFhirStore.BuildObservationSearchQuery("p1", "8480-6");
        Assert.Contains("c.subject.reference = @ref", sql);
        Assert.Contains("ENDSWITH(c.subject.reference, @suffix)", sql);
        Assert.Contains("c.code.coding", sql);
        Assert.Equal("Patient/p1", parameters["@ref"]);
        Assert.Equal("/p1", parameters["@suffix"]);
        Assert.Equal("8480-6", parameters["@code"]);
    }

    [Fact]
    public void MedicationRequestSearch_StatusIsHyphenNormalized()
    {
        var (sql, parameters) = CosmosFhirStore.BuildMedicationRequestSearchQuery("p1", "in-progress");
        Assert.Contains("REPLACE(LOWER(c.status), '-', '') = @status", sql);
        Assert.Equal("inprogress", parameters["@status"]);
    }

    [Fact]
    public void SupplyRequestSearch_ItemUsesItemCodeableConcept()
    {
        var (sql, parameters) = CosmosFhirStore.BuildSupplyRequestSearchQuery("active", "syringe");
        Assert.Contains("c.itemCodeableConcept.coding", sql);
        Assert.Contains("c.itemCodeableConcept.text", sql);
        Assert.Equal("syringe", parameters["@item"]);
        Assert.Equal("active", parameters["@status"]);
    }

    [Fact]
    public void EncounterSearch_PatientAndStatus()
    {
        var (sql, parameters) = CosmosFhirStore.BuildEncounterSearchQuery("p1", "in-progress");
        Assert.Contains("c.subject.reference = @ref", sql);
        Assert.Contains("REPLACE(LOWER(c.status), '-', '') = @status", sql);
        Assert.Equal("inprogress", parameters["@status"]);
    }

    // ---- HTTP layer (fake handler, no live account) ----------------------

    [Fact]
    public async Task ReadDocument_ReturnsBody_On200()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{ "resourceType": "Patient", "id": "p1" }""", Encoding.UTF8, "application/json"),
        });
        var client = NewClient(handler);

        var body = await client.ReadDocumentAsync("Patient", "p1");
        Assert.Contains("\"id\": \"p1\"", body);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Contains("/docs/p1", handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task ReadDocument_ReturnsNull_On404()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = NewClient(handler);

        Assert.Null(await client.ReadDocumentAsync("Patient", "missing"));
    }

    [Fact]
    public async Task UpsertDocument_SendsUpsertAndPartitionKeyHeaders()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));
        var client = NewClient(handler);

        await client.UpsertDocumentAsync("Patient", """{ "resourceType": "Patient", "id": "p1" }""");

        var request = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.True(request.Headers.TryGetValues("x-ms-documentdb-is-upsert", out var upsert));
        Assert.Equal("true", upsert.First());
        Assert.True(request.Headers.TryGetValues("x-ms-documentdb-partitionkey", out var pk));
        Assert.Equal("[\"Patient\"]", pk.First());
        Assert.True(request.Headers.TryGetValues("Authorization", out var auth));
        Assert.StartsWith("type=master&ver=1.0&sig=", auth.First());
        Assert.True(request.Headers.Contains("x-ms-date"));
        Assert.True(request.Headers.Contains("x-ms-version"));
    }

    [Fact]
    public async Task DeleteDocument_Ignores404()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = NewClient(handler);

        await client.DeleteDocumentAsync("Patient", "gone"); // must not throw
        Assert.Equal(HttpMethod.Delete, handler.Requests[0].Method);
    }

    [Fact]
    public async Task QueryDocuments_ReturnsDocuments_AndFollowsContinuation()
    {
        var page1 = """{ "Documents": [{ "resourceType": "Patient", "id": "p1" }], "_count": 1 }""";
        var page2 = """{ "Documents": [{ "resourceType": "Patient", "id": "p2" }], "_count": 1 }""";
        var calls = 0;
        var handler = new FakeHandler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(calls == 1 ? page1 : page2, Encoding.UTF8, "application/json"),
            };
            if (calls == 1)
            {
                response.Headers.Add("x-ms-continuation", "token-123");
            }

            return response;
        });
        var client = NewClient(handler);

        var results = await client.QueryDocumentsAsync(
            "Patient", "SELECT * FROM c", new Dictionary<string, object?>());

        Assert.Equal(2, results.Count);
        Assert.Contains("\"id\": \"p1\"", results[0]);
        Assert.Contains("\"id\": \"p2\"", results[1]);
        Assert.Equal(2, calls);
        Assert.True(handler.Requests[0].Headers.TryGetValues("x-ms-documentdb-isquery", out var isQuery));
        Assert.Equal("true", isQuery.First());
        Assert.True(handler.Requests[1].Headers.TryGetValues("x-ms-continuation", out var cont));
        Assert.Equal("token-123", cont.First());
    }

    [Fact]
    public async Task QueryDocuments_ThrowsOnServerError()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{ "message": "bad query" }""", Encoding.UTF8, "application/json"),
        });
        var client = NewClient(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.QueryDocumentsAsync("Patient", "SELECT * FROM c", new Dictionary<string, object?>()));
    }

    private static CosmosRestClient NewClient(FakeHandler handler) =>
        new(
            "https://myaccount.documents.azure.com:443",
            Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789abcdef0123456789abcdef")),
            "fhir",
            "fhir",
            new HttpClient(handler));

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }
}
