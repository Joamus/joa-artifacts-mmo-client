using Application.ArtifactsApi.Schemas.Requests;
using Application.Character;
using Application.Errors;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class NoopJob : CharacterJob
{
    public NoopJob(PlayerCharacter character, GameState gameState)
        : base(character, gameState) { }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        return new None();
    }
}
