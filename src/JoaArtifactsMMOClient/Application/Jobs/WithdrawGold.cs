using Application.Character;
using Application.Errors;
using JoaArtifactsMMOClient.Application.Game;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

/*
 * Looks in the bank, or possibly has another player deliver item to bank maybe?
*/
public class WithdrawGold : CharacterJob
{
    public WithdrawGold(PlayerCharacter character, GameState gameState, int amount)
        : base(character, gameState)
    {
        Amount = amount;
    }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        // var result = await gameState.Services.BankItemCache.GetBankDetails();

        // int goldInBank = result.Gold;

        // if (goldInBank >= Amount)
        // {

        if (Amount > 0)
        {
            await Character.NavigateTo(ContentCode.Bank);
            await Character.WithdrawBankGold(Amount);
        }
        // }

        // TODO: Allow grinding for gold?
        return new None();

        // if (_canTriggerObtain)
        // {
        //     Character.QueueJobsAfter(Id, [new ObtainItem(Character, gameState, Code, _amount)]);
        //     return new None();
        // }
        // else
        // {
        //     return new AppError("No items found", ErrorStatus.NotFound);
        // }
    }
}
