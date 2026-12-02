using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;

namespace FhirPatientApi.Services;

/// <summary>Builds FHIR OperationOutcome resources for error responses.</summary>
public static class OperationOutcomeFactory
{
    public static OperationOutcome Create(
        OperationOutcome.IssueSeverity severity,
        OperationOutcome.IssueType code,
        string diagnostics)
    {
        return new OperationOutcome
        {
            Issue = new List<OperationOutcome.IssueComponent>
            {
                new()
                {
                    Severity = severity,
                    Code = code,
                    Diagnostics = diagnostics,
                },
            },
        };
    }

    public static string ToJson(OperationOutcome outcome) =>
        new FhirJsonSerializer().SerializeToString(outcome);
}
