using Application.Character;
using Application.Errors;
using Application.Services;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class ObtainOrFindItem : CharacterJob
{
    public bool AllowUsingMaterialsFromBank { get; set; } = true;

    public bool AllowUsingMaterialsFromInventory { get; set; } = true;

    public bool CanTriggerTraining { get; set; } = true;
    public List<string> IgnoreContentCodes { get; set; } = [];

    public ObtainOrFindItem(
        PlayerCharacter playerCharacter,
        GameState gameState,
        string code,
        int amount,
        List<string>? ignoreContentCodes = null
    )
        : base(playerCharacter, gameState)
    {
        Code = code;
        Amount = amount;
        IgnoreContentCodes = ignoreContentCodes ?? [];
    }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] run started - progress {Code} ({Amount})"
        );

        var jobs = await GetJobs(Character, gameState, Code, Amount);

        /**
        * The onSuccessEndHook is a bit funky for ObtainItems (which this kinda is), because actually don't want it to run when the ObtainItem job ends,
        * because the job doesn't do anything, but just queues other jobs. So we want it to run, when the last job in the list is done,
        * usually when the last item is crafted
        */

        // Noop jobs ensure that we still run the hooks afterward
        if (jobs.Count == 0)
        {
            jobs.Add(new NoopJob(Character, gameState));
        }

        if (jobs.Count > 0)
        {
            jobs.Last().onSuccessEndHook = onSuccessEndHook;
            jobs.Last().onAfterSuccessEndHook = onAfterSuccessEndHook;

            foreach (var job in jobs)
            {
                job.SetParent<CharacterJob>(this);
            }

            await Character.QueueJobsAfter(Id, jobs);
        }

        // Reset it
        onSuccessEndHook = null;
        onAfterSuccessEndHook = null;

        return new None();
    }

    public static async Task<List<CharacterJob>> GetJobs(
        PlayerCharacter character,
        GameState gameState,
        string code,
        int amount
    )
    {
        List<CharacterJob> jobs = [];

        int amountLeft = Math.Max(
            amount - (character.GetItemFromInventory(code)?.Quantity ?? 0),
            0
        );

        var itemsInBank = await gameState.Services.BankItemCache.GetBankItems(character);

        var matchInBank = itemsInBank.FirstOrDefault(item => item.Code == code);

        if (matchInBank is not null)
        {
            int amountToTake = Math.Min(matchInBank.Quantity, amountLeft);

            jobs.Add(new WithdrawItem(character, gameState, code, amountToTake));

            amountLeft -= amountToTake;
        }

        if (amountLeft > 0)
        {
            jobs.Add(
                ItemService.GetObtainOrCraftForJob(
                    character,
                    gameState,
                    gameState.ItemsDict.GetValueOrNull(code)!,
                    amountLeft
                )
            );
        }

        /**
        * The onSuccessEndHook is a bit funky for ObtainItems (which this kinda is), because actually don't want it to run when the ObtainItem job ends,
        * because the job doesn't do anything, but just queues other jobs. So we want it to run, when the last job in the list is done,
        * usually when the last item is crafted
        */

        return jobs;

        // if (jobs.Count > 0)
        // {
        //     jobs.Last().onSuccessEndHook = onSuccessEndHook;
        //     jobs.Last().onAfterSuccessEndHook = onAfterSuccessEndHook;

        //     foreach (var job in jobs)
        //     {
        //         job.SetParent<CharacterJob>(this);
        //     }

        //     await character.QueueJobsAfter(Id, jobs);
        // }
    }
}
