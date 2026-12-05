using System.Text.Json;
using WhatsApp.Protocol.Binary;
using WhatsApp.Protocol.Binary.Stanzas;

namespace WhatsApp.Api;

public sealed class MexException : Exception
{
    public string OperationName { get; }
    public IReadOnlyList<MexGraphQLError> Errors { get; }
    public int? ErrorCode { get; }
    public bool? IsRetryable { get; }
    public MexGraphQLError? PrimaryError { get; }

    public MexException(
        string operationName,
        string message,
        IReadOnlyList<MexGraphQLError>? errors = null,
        int? errorCode = null,
        bool? isRetryable = null,
        MexGraphQLError? primaryError = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        OperationName = operationName;
        Errors = errors ?? Array.Empty<MexGraphQLError>();
        ErrorCode = errorCode;
        IsRetryable = isRetryable;
        PrimaryError = primaryError;
    }
}

/// <summary>
/// Executes MEX (<c>xmlns="w:mex"</c>) persisted GraphQL queries and mutations over <see cref="IqClient"/>.
/// </summary>
public sealed class MexClient
{
    private readonly IqClient _iqClient;

    public MexClient(IqClient iqClient)
    {
        _iqClient = iqClient ?? throw new ArgumentNullException(nameof(iqClient));
    }

    public async Task<MexExecutionResponse> ExecuteAsync(
        MexDoc doc,
        object variables,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(variables);

        string iqId = _iqClient.NextRequestId();
        Node iq = MexStanzas.BuildQuery(iqId, doc, variables);
        Node resp = await _iqClient.SendIqAsync(iq, timeout ?? IqClient.DefaultTimeout, ct).ConfigureAwait(false);

        MexExecutionResponse parsed;
        try
        {
            parsed = MexStanzas.ParseResponse(resp);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new MexException(
                doc.Name,
                $"MEX GraphQL '{doc.Name}' returned invalid JSON payload: {ex.Message}",
                innerException: ex);
        }

        if (parsed.HasFatalErrors)
        {
            MexGraphQLError? primary = SelectPrimaryError(parsed.Errors);
            int errorCode = primary?.Extensions?.ErrorCode ?? 500;
            bool? isRetryable = primary?.Extensions?.IsRetryable;
            string primaryMsg = !string.IsNullOrEmpty(primary?.Message)
                ? primary.Message
                : "Unknown MEX GraphQL error";

            throw new MexException(
                doc.Name,
                $"MEX GraphQL '{doc.Name}' returned error(s): {primaryMsg}",
                parsed.Errors,
                errorCode,
                isRetryable,
                primary);
        }

        if (parsed.Data is null)
        {
            throw new MexException(doc.Name, $"MEX GraphQL '{doc.Name}' response is missing 'data'.");
        }

        return parsed;
    }

    /// <summary>
    /// Selects the primary fatal GraphQL error matching <c>WAWebMexRelayEnvironment.parseFatalExtensionError</c>:
    /// first error with <c>is_summary == true</c>, else first with <c>error_code != null</c>, else first error.
    /// </summary>
    public static MexGraphQLError? SelectPrimaryError(IReadOnlyList<MexGraphQLError> errors)
    {
        if (errors is null || errors.Count == 0)
        {
            return null;
        }

        for (int i = 0; i < errors.Count; i++)
        {
            if (errors[i].Extensions?.IsSummary == true)
            {
                return errors[i];
            }
        }

        for (int i = 0; i < errors.Count; i++)
        {
            if (errors[i].Extensions?.ErrorCode is not null)
            {
                return errors[i];
            }
        }

        return errors[0];
    }

    public static string? TryGetString(JsonElement? data, string property1, string property2)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root)
        {
            return null;
        }
        if (root.TryGetProperty(property1, out JsonElement el1)
            && el1.ValueKind == JsonValueKind.Object
            && el1.TryGetProperty(property2, out JsonElement el2)
            && el2.ValueKind == JsonValueKind.String)
        {
            return el2.GetString();
        }
        return null;
    }
}
