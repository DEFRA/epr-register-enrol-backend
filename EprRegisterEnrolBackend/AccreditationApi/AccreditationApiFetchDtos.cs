namespace EprRegisterEnrolBackend.AccreditationApi;

/// <summary>
/// RA-778: one batch of a <c>/v2</c> fetch, using JSON:API's <c>data</c>, <c>links</c> and <c>meta</c> members.
/// The records are not JSON:API resource objects, so it is served as <c>application/json</c>. There are no totals.
/// </summary>
public sealed record FetchDocumentDto<T>
{
    public required IReadOnlyList<T> Data { get; init; }

    public required FetchLinksDto Links { get; init; }

    public required FetchMetaDto Meta { get; init; }
}

public sealed record FetchLinksDto
{
    /// <summary>This request, as a relative URL.</summary>
    public required string Self { get; init; }

    /// <summary>The next batch, as a relative URL to follow as given; <c>null</c> when there are no more records.</summary>
    public required string? Next { get; init; }
}

public sealed record FetchMetaDto
{
    public required FetchPageDto Page { get; init; }
}

public sealed record FetchPageDto
{
    /// <summary>The batch size applied.</summary>
    public required int Size { get; init; }
}
