namespace Application.ArtifactsApi.Schemas.Responses;

public record MoveResponse : PaginatedResult
{
    public required MoveResponseData Data { get; set; }
}

public record MoveResponseData : GenericCharacterSchema
{
    public required MapSchema Destination { get; set; }
}
