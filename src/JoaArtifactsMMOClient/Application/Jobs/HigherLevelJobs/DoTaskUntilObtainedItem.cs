using Application.ArtifactsApi.Schemas.Requests;
using Application.Character;
using Application.Dtos;
using Application.Errors;
using Application.Services;
using JoaArtifactsMMOClient.Application.Game;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class DoTaskUntilObtainedItem : CharacterJob
{
    public TaskType Type { get; private set; }

    public DoTaskUntilObtainedItem(
        PlayerCharacter playerCharacter,
        GameState gameState,
        TaskType type,
        string itemCode,
        int amount
    )
        : base(playerCharacter, gameState)
    {
        Type = type;
        Code = itemCode;
        Amount = amount;
    }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        logger.LogInformation($"{JobName}: [{Character.Schema.Name}] run started");

        // This job essentially just keeps queueing Monster/Item task jobs before it self, and then checking to see if the character has obtained the goal or not.

        int amountInInventory = Character.GetItemFromInventory(Code)?.Quantity ?? 0;

        var bankResponse = await gameState.Services.BankItemCache.GetBankItems(Character);

        int amountInBank = bankResponse.FirstOrDefault(item => item.Code == Code)?.Quantity ?? 0;

        int availableInventorySpace = Character.GetAvailableInventorySpace();

        int amountToWithdraw = Math.Min(Math.Min(amountInBank, availableInventorySpace), Amount);

        if (amountToWithdraw > 0)
        {
            await Character.QueueJobsBefore(
                Id,
                [new WithdrawItem(Character, gameState, Code, amountToWithdraw)]
            );
            Status = JobStatus.Suspend;
            return new None();
        }

        if (Code != Items.TasksCoin)
        {
            int tasksCoinsInInventory =
                Character.GetItemFromInventory(Items.TasksCoin)?.Quantity ?? 0;

            int tasksCoinsInBank =
                bankResponse.FirstOrDefault(item => item.Code == Items.TasksCoin)?.Quantity ?? 0;

            int priceToBuyItem =
                (int)
                    gameState
                        .NpcItemsDict.GetValueOrNull(Code)
                        ?.First(npcItem => npcItem.Currency == Items.TasksCoin)!
                        .BuyPrice! * Amount;

            if (tasksCoinsInInventory + tasksCoinsInBank >= priceToBuyItem)
            {
                if (tasksCoinsInInventory < priceToBuyItem)
                {
                    int amountNeededFromBank = priceToBuyItem - tasksCoinsInInventory;
                    await Character.NavigateTo(ContentCode.Bank);

                    // Just to be careful
                    gameState.Services.BankItemCache.ReserveItem(
                        Character,
                        Items.TasksCoin,
                        amountNeededFromBank
                    );

                    await Character.WithdrawBankItem(
                        [
                            new WithdrawOrDepositItemRequest
                            {
                                Code = Items.TasksCoin,
                                Quantity = amountNeededFromBank,
                            },
                        ]
                    );

                    gameState.Services.BankItemCache.RemoveReservation(
                        Character,
                        Items.TasksCoin,
                        amountNeededFromBank
                    );

                    await Character.NavigateTo("tasks_trader");
                    await Character.NpcBuyItem(Code, Amount);
                    logger.LogInformation(
                        $"{JobName}: [{Character.Schema.Name}] completed - found all of the tasks coins in inventory ({tasksCoinsInInventory}) and bank ({tasksCoinsInBank}), and bought {Amount} x {Code}"
                    );

                    return new None();
                }
            }
        }

        if (amountInInventory < Amount)
        {
            CharacterJob task =
                Code == TaskType.monsters.ToString()
                || Character.Schema.TaskType == TaskType.monsters.ToString()
                    ? new MonsterTask(Character, gameState, Code, Amount)
                    : new ItemTask(Character, gameState, Code, Amount);

            logger.LogInformation(
                $"{JobName}: [{Character.Schema.Name}] queueing another task - have {amountInInventory}/{Amount} currently"
            );
            await Character.QueueJobsBefore(Id, [task]);
            Status = JobStatus.Suspend;
            return new None();
        }

        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] completed - progress {Code} ({amountInInventory}/{Amount})"
        );

        return new None();
    }
}
