using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Requests;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Character;
using Application.Errors;
using Application.Records;
using Application.Services;
using Applicaton.Jobs.Chores;
using JoaArtifactsMMOClient.Application.Game;
using JoaArtifactsMMOClient.Infrastructure;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class SellUnusedItems : CharacterJob, ICharacterChoreJob
{
    public const int SELL_LEVEL_DIFF = RecycleUnusedItems.RECYCLE_LEVEL_DIFF;

    public const bool SELL_SMALL_PEARLS_IF_FULL_PERFECT_PEARLS = true;

    public static readonly List<string> SellableEquipmentItemTypes =
    [
        .. Items.EquipmentItemTypes.Where(itemType => itemType != "utility"),
    ];

    public SellUnusedItems(PlayerCharacter playerCharacter, GameState gameState)
        : base(playerCharacter, gameState) { }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        List<DropSchema> items = await GetItemsToSell();

        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] running - found {items.Count} different items to deposit"
        );

        if (items.Count == 0)
        {
            return new None();
        }

        Dictionary<string, List<DropSchema>> npcToItemsDict = [];

        foreach (var item in items)
        {
            var matchingItem = (
                gameState.NpcItemsDict.GetValueOrNull(item.Code) ?? []
            ).FirstOrDefault(npcItem => npcItem.SellPrice is not null);

            if (matchingItem is not null)
            {
                string npc = matchingItem.Npc;

                if (npcToItemsDict.GetValueOrDefault(npc) is null)
                {
                    npcToItemsDict.Add(npc, []);
                }

                npcToItemsDict.GetValueOrDefault(npc)!.Add(item);
            }
        }

        foreach (var npc in npcToItemsDict)
        {
            await PerformActionAfterWithdraw(
                Character,
                gameState,
                npc.Value,
                async (item) => await SellItemToNpc(npc.Key, item)
            );

            // foreach (var item in npc.Value)
            // {
            //     bool isDone = false;

            //     while (!isDone)
            //     {
            //         var bankResponse = await gameState.Services.BankItemCache.GetBankItems(
            //             Character,
            //             true
            //         );

            //         int amountInBank =
            //             bankResponse
            //                 .FirstOrDefault(bankItem => bankItem.Code == item.Code)
            //                 ?.Quantity ?? 0;

            //         int amountToWithdraw = Math.Min(
            //             Character.GetAvailableInventorySpace(),
            //             amountInBank
            //         );

            //         int amountInInventory =
            //             Character.GetItemFromInventory(item.Code)?.Quantity ?? 0;

            //         if (amountToWithdraw > 0)
            //         {
            //             await Character.NavigateTo(ContentCode.Bank);

            //             await Character.WithdrawBankItem(
            //                 [
            //                     new WithdrawOrDepositItemRequest
            //                     {
            //                         Code = item.Code,
            //                         Quantity = amountToWithdraw,
            //                     },
            //                 ]
            //             );

            //             item.Quantity -= amountToWithdraw;
            //             amountInInventory += amountToWithdraw;
            //         }

            //         if (amountInInventory + amountToWithdraw == 0)
            //         {
            //             isDone = true;
            //             break;
            //         }

            //         if (amountInInventory > 0)
            //         {
            //             await SellItemToNpc(npc.Key, item);
            //         }
            //     }
            // }
        }

        return new None();
    }

    public async Task SellItemToNpc(string npcCode, DropSchema item)
    {
        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] selling item {item.Quantity} x \"{item.Code}\""
        );

        await Character.NavigateTo(npcCode);

        await Character.NpcSellItem(item.Code, item.Quantity);
    }

    public async Task<List<DropSchema>> GetItemsToSell()
    {
        List<DropSchema> itemsToSell = [];

        var activeNpcs = gameState.GetActiveNpcs();

        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        int lowestCharacterLevel = RecycleUnusedItems.GetLowestCharacterLevel(gameState, true);

        int amountOfCharacters = gameState.Characters.Count;

        Dictionary<string, List<ItemSchema>> toolsByEffect = [];

        var relevantEquipmentFromBank = RecycleUnusedItems.GetRelevantEquipment(
            gameState,
            [
                .. bankItems
                    .Select(item => gameState.ItemsDict[item.Code])
                    .Where(item => item.Craft is null),
            ]
        );

        foreach (var item in bankItems)
        {
            // For now, we just want to sell "trash" items like golden_shrimp, holey_boot etc., so only items that have no value apart
            // Incorporate evaluating whether a "fight item" is still relevant (look at RecycleUnusedItems), else we can sell them, e.g forest_ring.
            var matchingNpcItems = gameState.NpcItemsDict.GetValueOrNull(item.Code);

            if (
                matchingNpcItems is null
                || !Items.IsSellable(gameState, item.Code)
                || !matchingNpcItems.Exists(npcItem => activeNpcs.ContainsKey(npcItem.Npc))
            )
            {
                continue;
            }

            var matchingItem = gameState.ItemsDict.GetValueOrNull(item.Code)!;

            // Sell all the unneeded small pearls - they currently don't have any other use than buying perfect peals.
            if (
                item.Code == "small_pearls"
                && SELL_SMALL_PEARLS_IF_FULL_PERFECT_PEARLS
                && await gameState.GetAmountOfItemFromAll("perfect_pearl")
                    >= gameState.Characters.Count
            )
            {
                itemsToSell.Add(new DropSchema { Code = item.Code, Quantity = item.Quantity });
                continue;
            }

            if (!IsItemLowEnoughLevelToSell(lowestCharacterLevel, matchingItem))
            {
                continue;
            }

            bool isEquipment = SellableEquipmentItemTypes.Contains(matchingItem.Type);

            bool isEquipmentThatShouldBeSold =
                matchingItem.Craft is not null
                && isEquipment
                && matchingItem.Type != "utility"
                && !relevantEquipmentFromBank.Contains(item.Code);

            // E.g. we have 50 wolf ears, but they are still an item we want to keep - we can sell everything off apart from 5
            if (isEquipment && !isEquipmentThatShouldBeSold)
            {
                int amountToKeep =
                    Equipment.GetAllowedItemAmount(matchingItem) * gameState.Characters.Count;

                int amountToSell = item.Quantity - amountToKeep;

                if (amountToSell > 0)
                {
                    itemsToSell.Add(new DropSchema { Code = item.Code, Quantity = amountToSell });
                }
            }
            else if (isEquipmentThatShouldBeSold || IsSellableTrashItem(matchingItem, gameState))
            {
                itemsToSell.Add(new DropSchema { Code = item.Code, Quantity = item.Quantity });
            }
        }

        return itemsToSell;
    }

    public static async Task<List<ItemInInventory>> GetUnusableItems(
        HashSet<string> relevantEquipmentCodes,
        Dictionary<string, ItemSchema> itemsLookup,
        Dictionary<string, NpcItemSchema> npcItemsLookup
    )
    {
        return [];
    }

    public static bool IsUsedForTask(
        ItemSchema item,
        Dictionary<string, ItemSchema> itemsLookup,
        Dictionary<string, List<ItemSchema>> craftingLookupDict,
        List<TasksFullSchema> allTasks
    )
    {
        var itemTasks = allTasks.Where(task => task.Type == Dtos.TaskType.items);

        return true;
    }

    public static bool IsItemLowEnoughLevelToSell(int lowestCharacterLevel, ItemSchema item)
    {
        return lowestCharacterLevel
            > Math.Min(item.Level + SELL_LEVEL_DIFF, PlayerCharacter.MAX_LEVEL);
        ;
    }

    public static bool IsSellableTrashItem(ItemSchema item, GameState gameState)
    {
        // It's used for the iron knife, but it's too valuable to keep hoarding
        if (item.Code == "shell")
        {
            return true;
        }

        if (item.Craft is not null)
        {
            return false;
        }

        bool canBeSold = (gameState.NpcItemsDict.GetValueOrNull(item.Code) ?? []).Exists(npcItem =>
            npcItem.SellPrice > 0
        );

        if (!canBeSold)
        {
            return false;
        }

        if (gameState.CraftingLookupDict.GetValueOrNull(item.Code) is not null)
        {
            return false;
        }

        var isUsedAsCurrency = Items.IsUsedAsCurrency(gameState, item);

        return !isUsedAsCurrency;
    }

    public async Task<bool> NeedsToBeDone()
    {
        List<DropSchema> items = await GetItemsToSell();

        return items.Count > 0;
    }

    /*
    * Function for withdrawing x amount of an item, and doing something with all of them, until they are all gone.
    * Can be used for recycling, selling, or deleting an item
    */
    public static async Task PerformActionAfterWithdraw(
        PlayerCharacter character,
        GameState gameState,
        List<DropSchema> items,
        Func<DropSchema, Task> handler
    )
    {
        foreach (var item in items)
        {
            var isDone = false;

            while (!isDone)
            {
                var bankResponse = await gameState.Services.BankItemCache.GetBankItems(
                    character,
                    true
                );

                int amountInBank =
                    bankResponse.FirstOrDefault(bankItem => bankItem.Code == item.Code)?.Quantity
                    ?? 0;

                int amountToWithdraw = Math.Min(
                    character.GetAvailableInventorySpace(),
                    amountInBank
                );

                int amountInInventory = character.GetItemFromInventory(item.Code)?.Quantity ?? 0;

                if (amountToWithdraw > 0)
                {
                    await character.NavigateTo(ContentCode.Bank);

                    await character.WithdrawBankItem(
                        [
                            new WithdrawOrDepositItemRequest
                            {
                                Code = item.Code,
                                Quantity = amountToWithdraw,
                            },
                        ]
                    );

                    item.Quantity -= amountToWithdraw;
                    amountInInventory += amountToWithdraw;
                }

                if (amountInInventory + amountToWithdraw == 0)
                {
                    isDone = true;
                    break;
                }

                if (amountInInventory > 0)
                {
                    await handler(item with { Quantity = amountInInventory });
                }
            }
        }
    }
}
