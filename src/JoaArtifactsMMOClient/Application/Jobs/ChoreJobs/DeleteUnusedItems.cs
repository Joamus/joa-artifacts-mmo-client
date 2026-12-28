using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Requests;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Character;
using Application.Dtos;
using Application.Errors;
using Application.Records;
using Application.Services;
using Applicaton.Jobs.Chores;
using JoaArtifactsMMOClient.Application.Game;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class DeleteUnusedItems : CharacterJob, ICharacterChoreJob
{
    public const int DELETE_EQUIPMENT_LEVEL_THRESHOLD = 10;

    public DeleteUnusedItems(PlayerCharacter playerCharacter, GameState gameState)
        : base(playerCharacter, gameState) { }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        List<DropSchema> items = await GetItemsToDestroy();

        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] running - found {items.Count} different items to deposit"
        );

        if (items.Count == 0)
        {
            return new None();
        }

        Dictionary<string, List<DropSchema>> npcToItemsDict = [];

        await SellUnusedItems.PerformActionAfterWithdraw(
            Character,
            gameState,
            items,
            async (item) =>
            {
                // await Task.Delay(5000);
                await Character.DeleteItem(item.Code, item.Quantity);
            }
        );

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

    public async Task<List<DropSchema>> GetItemsToDestroy()
    {
        var levelRange = gameState.GetCharacterLevelRange();

        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        var potentialBankItemsToBeDeleted = bankItems.Where(item =>
            IsItemAllowedToBeDeleted(gameState, levelRange, item.Code, true)
        );

        // var itemsToRecycle = await (
        //     new RecycleUnusedItems(Character, gameState).GetItemsToRecycleFromBank()
        // );

        var itemsRelevantToTasks = GetItemsRelevantToTasks(gameState);
        var itemsUsedForPotions = GetItemsUsedForPotions(gameState);

        var relevantEquipment = RecycleUnusedItems.GetRelevantEquipment(
            gameState,
            [
                .. potentialBankItemsToBeDeleted
                    .Select(item => gameState.ItemsDict[item.Code])
                    .Where(item => item.Craft is not null),
            ]
        );

        var achievementItems = GetItemsFromUnfinishedAchievementObjectives(
            gameState.ItemsDict,
            gameState.Services.AchievementTracker
        );

        var nonCombatItems = GetRelevantNonCombatItems(
            gameState,
            [.. potentialBankItemsToBeDeleted.Select(item => gameState.ItemsDict[item.Code])]
        );

        var relevantFood = GetRelevantFood(gameState);

        HashSet<string> itemsToKeep =
        [
            // .. itemsToRecycle
            //     .Select(item => item.Code)
            .. itemsRelevantToTasks
                .Select(item => item.Code)
                .Union(itemsUsedForPotions.Select(item => item.Code))
                .Union(relevantEquipment)
                .Union(achievementItems.Select(item => item.Code))
                .Union(nonCombatItems.Select(item => item.Code))
                .Union(relevantFood.Select(item => item.Code)),
        ];

        var itemsToDestroy = potentialBankItemsToBeDeleted
            .Where(bankItem => !itemsToKeep.Contains(bankItem.Code))
            .ToList();

        return itemsToDestroy;
    }

    public static bool IsItemAllowedToBeDeleted(
        GameState gameState,
        LevelRange levelRange,
        string itemCode,
        bool isFirstStep = true
    )
    {
        if (Items.IsSellable(gameState, itemCode))
        {
            return false;
        }

        var matchingItem = gameState.ItemsDict[itemCode];

        // TODO: Disallow destroying runes for now - can be improved, since they can be superseeded
        bool disallowDeleting = (
            Items.IsUsedAsCurrency(gameState, matchingItem)
            || matchingItem.Type == "utility"
            || (matchingItem.Type == "consumable" && matchingItem.Subtype != "food")
            || matchingItem.Subtype == "task"
            || matchingItem.Subtype == "key"
            || (matchingItem.Level + DELETE_EQUIPMENT_LEVEL_THRESHOLD >= levelRange.Lowest)
        );

        if (
            disallowDeleting
            || DisallowItemIsAllowedToBeDeletedWithFirstStep(matchingItem, isFirstStep)
        )
        {
            return false;
        }

        // bool allSubItemsAllowedToBeDeleted = true;

        // if (matchingItem.Craft is not null)
        // {
        //     var relatedItems = matchingItem.Craft.Items.Select(relatedItem =>
        //         gameState.ItemsDict[relatedItem.Code]
        //     );

        //     allSubItemsAllowedToBeDeleted = relatedItems.All(relatedItem =>
        //         IsItemAllowedToBeDeleted(gameState, levelRange, relatedItem.Code)
        //     );
        // }

        bool allItemsCanBeCraftedFromAllowedToBeDeleted = true;

        var craftsInto = gameState.CraftingLookupDict.GetValueOrNull(matchingItem.Code) ?? [];

        if (craftsInto.Count > 0)
        {
            var relatedItems = craftsInto.Select(relatedItem =>
                gameState.ItemsDict[relatedItem.Code]
            );

            allItemsCanBeCraftedFromAllowedToBeDeleted = relatedItems.All(relatedItem =>
                IsItemAllowedToBeDeleted(gameState, levelRange, relatedItem.Code, false)
            );
        }

        return allItemsCanBeCraftedFromAllowedToBeDeleted;
    }

    static bool DisallowItemIsAllowedToBeDeletedWithFirstStep(ItemSchema item, bool isFirstStep)
    {
        // If first step, it means that we are deciding if we can destroy an item in our bank.
        // If that item is recycleable, we don't want to destroy it. But if it "builts into" something recycleable,
        // then we might want to

        if (isFirstStep)
        {
            return item.Recyclable
                && Equipment.AllEquipmentTypes.Exists(equipmentType =>
                    equipmentType.ItemType == item.Type
                );
        }

        return false;
    }

    public static List<ItemSchema> GetItemsRelevantToTasks(GameState gameState)
    {
        var taskItemCodes = gameState
            .Tasks.Select(task =>
            {
                if (task.Type == TaskType.items)
                {
                    return task.Code;
                }

                return null;
            })
            .OfType<string>()
            .ToHashSet();

        return
        [
            .. Items
                .AddAllItemMaterialsToList(taskItemCodes, gameState.ItemsDict)
                .Select(itemCode => gameState.ItemsDict[itemCode]),
        ];
    }

    public static List<ItemSchema> GetRelevantFood(GameState gameState)
    {
        var levelRange = gameState.GetCharacterLevelRange();

        var relevantFoodLevelCodes = gameState
            .Items.Select(item =>
            {
                if (Items.IsFoodItemWithinPreferedLevelRange(levelRange.Lowest, item))
                {
                    return item.Code;
                }

                return null;
            })
            .OfType<string>()
            .ToHashSet();

        return
        [
            .. Items
                .AddAllItemMaterialsToList(relevantFoodLevelCodes, gameState.ItemsDict)
                .Select(itemCode => gameState.ItemsDict[itemCode]),
        ];
    }

    public static List<ItemSchema> GetRelevantNonCombatItems(
        GameState gameState,
        List<ItemSchema> bankItems
    )
    {
        var levelRange = gameState.GetCharacterLevelRange();

        HashSet<string> allRelevantNonCombatItems = [];

        foreach (var character in gameState.Characters)
        {
            foreach (var effect in Effects.nonCombatEffects)
            {
                var nonCombatItems = RecycleUnusedItems.GetBestInSlotNonCombatEquipment(
                    character,
                    gameState,
                    bankItems,
                    effect
                );

                foreach (var item in nonCombatItems)
                {
                    allRelevantNonCombatItems.Add(item);
                }
            }
        }

        return
        [
            .. Items
                .AddAllItemMaterialsToList(allRelevantNonCombatItems, gameState.ItemsDict)
                .Select(itemCode => gameState.ItemsDict[itemCode]),
        ];
    }

    public static List<ItemSchema> GetItemsFromUnfinishedAchievementObjectives(
        Dictionary<string, ItemSchema> allItems,
        AchievementTracker achievementTracker
    )
    {
        HashSet<string> relevantItemCodes = [];

        foreach (var achievement in achievementTracker.Achievements)
        {
            if (achievementTracker.IsAchievementCompletedFromCode(achievement.Code))
            {
                continue;
            }

            var matchingAccountAchievement =
                achievementTracker.AccountAchievementsDict.GetValueOrNull(achievement.Code);

            var objectives = achievement.Objectives.Where(objective =>
            {
                var matchingAchievement = matchingAccountAchievement?.Objectives.FirstOrDefault(
                    accObjective => accObjective.Target == objective.Target
                );

                bool isNotCompleted =
                    matchingAchievement is null
                    || !AchievementTracker.IsObjectiveDone(matchingAchievement);

                return isNotCompleted
                    && (
                        objective.Type == AchievementObjective.Crafting
                        || objective.Type == AchievementObjective.Use
                    );
            });

            foreach (var objective in objectives)
            {
                relevantItemCodes.Add(objective.Target);
            }
        }

        return
        [
            .. Items
                .AddAllItemMaterialsToList(relevantItemCodes, allItems)
                .Select(itemCode => allItems[itemCode]),
        ];
    }

    public static List<ItemSchema> GetItemsUsedForPotions(GameState gameState)
    {
        var utiltiyItemCodes = gameState
            .UtilityItemsDict.Select(item => item.Value.Code)
            .ToHashSet();

        return
        [
            .. Items
                .AddAllItemMaterialsToList(utiltiyItemCodes, gameState.ItemsDict)
                .Select(itemCode => gameState.ItemsDict[itemCode]),
        ];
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

    public async Task<bool> NeedsToBeDone()
    {
        List<DropSchema> items = await GetItemsToDestroy();

        return items.Count > 0;
    }
}
