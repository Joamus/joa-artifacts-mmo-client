using System.Collections.Immutable;
using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Character;
using Application.Dtos;
using Application.Errors;
using Application.Jobs.Orchestrators;
using Application.Records;
using Application.Services;
using Applicaton.Jobs;
using Applicaton.Services.FightSimulator;
using JoaArtifactsMMOClient.Application.Game;
using OneOf;
using OneOf.Types;

namespace Application.Jobs;

public class ObtainItem : CharacterJob
{
    static readonly List<string> ALLOWED_LOW_LEVEL_TASK_ITEMS = ["satchel"];
    const int ALLOWED_BUDGET_BEFORE_CAN_SPEND_GOLD_ON_MISC_ITEMS = 1_000_000;

    const int MIN_ALLOWED_LEVEL_TO_USE_TASK_ITEMS = 25;

    public bool AllowUsingMaterialsFromBank { get; set; } = true;

    public bool AllowUsingMaterialsFromInventory { get; set; } = true;

    public bool CanTriggerTraining { get; set; } = true;

    protected int ProgressAmount { get; set; } = 0;
    public IImmutableList<string> IgnoreContentCodes { get; set; } = [];

    public ObtainItem(
        PlayerCharacter playerCharacter,
        GameState gameState,
        string code,
        int amount,
        IImmutableList<string>? ignoreContentCodes = null
    )
        : base(playerCharacter, gameState)
    {
        Code = code;
        Amount = amount;
        IgnoreContentCodes = ignoreContentCodes ?? [];
    }

    public void ForCharacter(PlayerCharacter recipient)
    {
        if (recipient.Schema.Name == Character.Schema.Name)
        {
            recipient.RemoveFromWishlist(Code, Amount);
            // it's a-me, no reason to deposit etc.
            return;
        }

        onSuccessEndHook = async () =>
        {
            logger.LogInformation(
                $"{JobName}: [{Character.Schema.Name}] onSuccessEndHook: for character {recipient.Schema.Name} - queueing job to deposit {Amount} x {Code} to the bank"
            );

            var depositItemJob = new DepositItem(
                Character,
                gameState,
                Code,
                Amount
            ).SetParent<DepositItem>(this);

            depositItemJob.onSuccessEndHook = async () =>
            {
                logger.LogInformation(
                    $"{JobName}: [{Character.Schema.Name}] onSuccessEndHook: for character {recipient.Schema.Name} - queueing job to withdraw {Amount} x {Code} from the bank"
                );
                recipient.RemoveFromWishlist(Code, Amount);

                _ = recipient.QueueJob(
                    new WithdrawItem(recipient, gameState, Code, Amount, false),
                    true
                );
            };

            await Character.QueueJob(depositItemJob, true);
        };
    }

    public void ForBank()
    {
        onSuccessEndHook = async () =>
        {
            logger.LogInformation(
                $"{JobName}: [{Character.Schema.Name}] onSuccessEndHook: queueing job to deposit {Amount} x {Code} to the bank"
            );

            var depositItemJob = new DepositItem(Character, gameState, Code, Amount);
            await Character.QueueJob(depositItemJob, true);
        };
    }

    protected override async Task<OneOf<AppError, None>> ExecuteAsync()
    {
        // // It's not very elegant that this job is pasted in multiple places, but a lot of jobs want to have their inventory be clean before they start, or in their InnerJob.
        if (DepositUnneededItems.ShouldInitDepositItems(Character, true))
        {
            await Character.QueueJobsBefore(
                Id,
                [new DepositUnneededItems(Character, gameState, null, true)]
            );
            Status = JobStatus.Suspend;
            return new None();
        }

        List<CharacterJob> jobs = [];
        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] run started - progress {Code} ({ProgressAmount}/{Amount})"
        );

        // useItemIfInInventory is set to the job's value at first, so we can allow obtaining an item we already have.
        // But if we have the ingredients in our inventory, then we should always use them (for now).
        // Having this variable will allow us to e.g craft multiple copper daggers, else we could only have 1 in our inventory

        var result = await GetJobsRequired(
            new ObtainItemGetJobsParams
            {
                Character = Character,
                GameState = gameState,
                AllowUsingItemFromBank = AllowUsingMaterialsFromBank,
                Code = Code,
                Amount = Amount,
                AllowUsingItemFromInventory = AllowUsingMaterialsFromInventory,
                CanTriggerTraining = CanTriggerTraining,
                IgnoreInventoryFull = false,
                IgnoreContentCodes = IgnoreContentCodes,
            }
        );

        switch (result.Value)
        {
            case AppError jobError:
                return jobError;
            case List<CharacterJob> resultJobs:
                jobs = resultJobs;
                break;
        }
        logger.LogInformation(
            $"{JobName}: [{Character.Schema.Name}] found {jobs.Count} jobs to run, to obtain item {Code}"
        );

        /**
        * The onSuccessEndHook is a bit funky for ObtainItems, because actually don't want it to run when the ObtainItem job ends,
        * because the job doesn't do anything, but just queues other jobs. So we want it to run, when the last job in the list is done,
        * usually when the last item is crafted
        */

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

    /**
     * Get all the jobs required to obtain an item
     * We mutate a list to recursively add all the required jobs to the list
    */
    public static async Task<OneOf<AppError, List<CharacterJob>>> GetJobsRequired(
        ObtainItemGetJobsParams getJobsParams
    )
    {
        var bankItems = await getJobsParams.GameState.Services.BankItemCache.GetBankItems(
            getJobsParams.Character,
            false
        );

        List<CharacterJob> jobs = [];

        var result = await InnerGetJobsRequired(
            new InnerGetJobsParams
            {
                Character = getJobsParams.Character,
                ItemsInInventory = getJobsParams
                    .Character.Schema.Inventory.Select(item => new DropSchema
                    {
                        Code = item.Code,
                        Quantity = item.Quantity,
                    })
                    .ToList(),
                GameState = getJobsParams.GameState,
                AllowUsingItemFromBank = getJobsParams.AllowUsingItemFromBank,
                ItemsInBank = bankItems
                    .Select(item => new DropSchema { Code = item.Code, Quantity = item.Quantity })
                    .ToList(),
                Jobs = jobs,
                Code = getJobsParams.Code,
                Amount = getJobsParams.Amount,
                AllowUsingItemFromInventory = getJobsParams.AllowUsingItemFromInventory,
                CanTriggerTraining = getJobsParams.CanTriggerTraining,
                FirstIteration = true,
                IgnoreInventoryFull = getJobsParams.IgnoreInventoryFull,
                IgnoreContentCodes = getJobsParams.IgnoreContentCodes,
            }
        );

        return result.Value switch
        {
            AppError appError => (OneOf<AppError, List<CharacterJob>>)appError,
            _ => (OneOf<AppError, List<CharacterJob>>)jobs,
        };
    }

    /**
     * Get all the jobs required to obtain an item
     * We mutate a list to recursively add all the required jobs to the list
    */
    static async Task<OneOf<AppError, None>> InnerGetJobsRequired(InnerGetJobsParams jobParams)
    {
        var character = jobParams.Character;
        var itemsInInventory = jobParams.ItemsInInventory;
        var gameState = jobParams.GameState;
        var allowUsingItemFromBank = jobParams.AllowUsingItemFromBank;
        var itemsInBankClone = jobParams.ItemsInBank;
        var jobs = jobParams.Jobs;
        var code = jobParams.Code;
        var amount = jobParams.Amount;
        var allowUsingItemFromInventory = jobParams.AllowUsingItemFromInventory;
        var canTriggerTraining = jobParams.CanTriggerTraining;
        var firstIteration = jobParams.FirstIteration;
        var ignoreInventoryFull = jobParams.IgnoreInventoryFull;
        var ignoreContentCodes = jobParams.IgnoreContentCodes;

        var matchingItem = gameState.ItemsDict.GetValueOrNull(code);

        if (matchingItem is null)
        {
            return new AppError($"Could not find item with code {code} - could not gather it");
        }

        if (firstIteration && !IsItemAllowedToBeCrafted(matchingItem, gameState.ItemsDict))
        {
            return new AppError(
                $"Item {matchingItem.Code} is not qualified to spend task items on - it's too low level"
            );
        }

        // We have the item already, no need to get it again

        DropSchema? itemFromInventory =
            !firstIteration && allowUsingItemFromInventory
                ? itemsInInventory.FirstOrDefault(item => item.Code == code)
                : null;

        if (!firstIteration && allowUsingItemFromInventory && itemFromInventory?.Quantity >= amount)
        {
            return new None();
        }

        if (!firstIteration && allowUsingItemFromBank)
        {
            var matchingItemInBank = itemsInBankClone.FirstOrDefault(item => item.Code == code);
            int amountInBank = matchingItemInBank?.Quantity ?? 0;

            int amountToTakeFromBank = Math.Min(amountInBank, amount);

            if (amountToTakeFromBank > 0)
            {
                jobs.Add(new WithdrawItem(character, gameState, code, amountToTakeFromBank, false));
                matchingItemInBank!.Quantity -= amountToTakeFromBank;

                amount -= amountToTakeFromBank;
            }
        }

        int requiredAmount = amount - (itemFromInventory?.Quantity ?? 0);

        if (requiredAmount <= 0)
        {
            return new None();
        }

        /**
        ** If we can buy an item, we should prioritize it, as long as the characters are allowed to spend the money on it.
        ** E.g. if we have the money to buy algae, it might be worth doing, instead of gathering it.
        */

        var matchingNpcItems = gameState.NpcItemsDict.GetValueOrNull(matchingItem.Code) ?? [];

        var resourceResult = await ObtainResourceRelatedJob(
            gameState,
            character,
            itemsInBankClone,
            code,
            requiredAmount,
            canTriggerTraining
        );

        if (resourceResult is not null)
        {
            return resourceResult.Value.Match<OneOf<AppError, None>>(
                error =>
                {
                    return error;
                },
                resourceJobs =>
                {
                    foreach (var job in resourceJobs)
                    {
                        jobs.Add(job);
                    }

                    return new None();
                }
            );
        }

        var craftItemResult = await ObtainCraftItemRelatedJob(
            character,
            gameState,
            matchingItem,
            itemsInInventory,
            allowUsingItemFromBank,
            itemsInBankClone,
            code,
            requiredAmount,
            canTriggerTraining,
            ignoreInventoryFull
        );

        if (craftItemResult is not null)
        {
            return craftItemResult.Value.Match<OneOf<AppError, None>>(
                error =>
                {
                    return error;
                },
                craftJobs =>
                {
                    foreach (var job in craftJobs)
                    {
                        jobs.Add(job);
                    }

                    return new None();
                }
            );
        }

        var tasksCoinsNpcItem = matchingNpcItems.FirstOrDefault(npcItem =>
            npcItem.Currency == Items.TasksCoin
        );

        var taskCoinsResult =
            tasksCoinsNpcItem is not null || matchingItem.Code == Items.TasksCoin
                ? await ObtainTaskCoinsRelatedJob(
                    character,
                    gameState,
                    matchingItem,
                    tasksCoinsNpcItem,
                    itemsInInventory,
                    itemsInBankClone,
                    code,
                    requiredAmount
                )
                : null;

        if (taskCoinsResult is not null)
        {
            return taskCoinsResult.Value.Match<OneOf<AppError, None>>(
                error =>
                {
                    return error;
                },
                taskCoinsJobs =>
                {
                    foreach (var job in taskCoinsJobs)
                    {
                        jobs.Add(job);
                    }

                    return new None();
                }
            );
        }

        foreach (var matchingNpcItem in matchingNpcItems)
        {
            var npcItemsResult = matchingNpcItem is not null
                ? await ObtainNpcItemRelatedJob(
                    character,
                    gameState,
                    matchingItem,
                    matchingNpcItem,
                    itemsInBankClone,
                    code,
                    requiredAmount,
                    ignoreContentCodes
                )
                : null;

            // Fall through, allow to check alternatives
            if (npcItemsResult is not null && npcItemsResult.Value.IsT1)
            {
                return npcItemsResult.Value.Match<OneOf<AppError, None>>(
                    error =>
                    {
                        // noop
                        return new None();
                    },
                    npcItemJobs =>
                    {
                        foreach (var job in npcItemJobs)
                        {
                            jobs.Add(job);
                        }

                        return new None();
                    }
                );
            }
        }

        var monsterDropsResult = await ObtainMonsterDropsRelatedJob(
            character,
            gameState,
            itemsInBankClone,
            code,
            requiredAmount,
            !firstIteration,
            ignoreContentCodes
        );

        if (monsterDropsResult is not null)
        {
            return monsterDropsResult.Value.Match<OneOf<AppError, None>>(
                error =>
                {
                    return error;
                },
                job =>
                {
                    jobs.Add(job);

                    return new None();
                }
            );
        }

        return new AppError(
            $"Cannot find any way to obtain item {code} for {character.Schema.Name}",
            ErrorStatus.InsufficientSkill
        );
    }

    // TODO: Make the iterations into something like "craftPerIteration", so it returns a list of tuples or something,
    // e.g if you have to create 10 iron bars, it might be, 3, 3, 3, 1 or something
    public static List<int> CalculateObtainItemIterations(
        ItemSchema item,
        int freeInventorySpace,
        int totalItemsWantedAmount,
        int freeInventorySpaceLeeway = 2
    )
    {
        int totalInventorySpaceNeeded;

        int spaceNeededPerItem;

        if (item.Craft is not null)
        {
            int materialsNeeded = 0;

            foreach (var material in item.Craft.Items)
            {
                materialsNeeded += material.Quantity;
            }

            spaceNeededPerItem = materialsNeeded;

            totalInventorySpaceNeeded = materialsNeeded * totalItemsWantedAmount;
        }
        else
        {
            spaceNeededPerItem = 1;
            totalInventorySpaceNeeded = totalItemsWantedAmount;
        }

        int totalItemsWantedAmountRemaining = totalItemsWantedAmount;

        List<int> iterations = [];

        // Adding leeway with - 10. We use max items, because we assume that the character will deposit stuff
        int availableInventorySpace = freeInventorySpace - freeInventorySpaceLeeway;

        if (availableInventorySpace <= 0)
        {
            return [];
        }

        int iterationAmount = (int)
            Math.Ceiling((double)totalInventorySpaceNeeded / availableInventorySpace);

        for (int i = 0; i < iterationAmount; i++)
        {
            int amountObtainedInIteration = Math.Min(
                (int)Math.Floor((double)availableInventorySpace / spaceNeededPerItem),
                totalItemsWantedAmountRemaining
            );

            totalItemsWantedAmountRemaining -= amountObtainedInIteration;

            // Should always be true
            if (amountObtainedInIteration > 0)
            {
                iterations.Add(amountObtainedInIteration);
            }
        }

        return iterations;
    }

    public static async Task<List<DefeatableMonsterDetails>> GetDefeatableMonstersFromList(
        PlayerCharacter character,
        List<PlayerCharacter> otherCharacters,
        GameState gameState,
        List<MonsterSchema> monsters,
        List<DropSchema> bankItems,
        IImmutableList<string> ignoreContentCodes
    )
    {
        List<DefeatableMonsterDetails> monstersThatCanBeDefeated = [];

        // var obtainablePotions = await character.PlayerActionService.GetObtainablePotions(
        //     character,
        //     gameState,
        //     ignoreContentCodes.AddRange(monsters.Select(monster => monster.Code))
        // );

        // var obtainablePotions = gameState.UtilityItemsDict.Select(item => new ItemInInventory
        // {
        //     Item = item.Value,
        //     Quantity = 100,
        // });
        //     character,
        //     gameState
        // );
        var obtainablePotions = GetBudgetObtainablePotions(character, gameState);

        var availableItems = Items.MergeItemEntries(
            Items
                .DropSchemaListToItemInInventoryList(bankItems, gameState.ItemsDict)
                .Union(obtainablePotions)
                .ToList()
        );

        foreach (var monster in monsters)
        {
            if (ignoreContentCodes.Contains(monster.Code))
            {
                continue;
            }

            int monsterLevelToCompareTo = Calculations.GetCappedLevel(monster.Level);

            // For now, we assume that we cannot fight monsters a few levels above us.
            if (monsterLevelToCompareTo > character.Schema.Level)
            {
                continue;
            }

            var monsterIsFromEvent = gameState.Services.EventTracker.IsEntityFromEvent(
                monster.Code
            );

            if (
                monsterIsFromEvent
                && gameState.Services.EventTracker.WhereIsEntityActive(monster.Code) is null
            )
            {
                continue;
            }

            var fightSim = FightSim
                .FindBestFightEquipmentIncludingInventory(
                    character,
                    gameState,
                    monster,
                    availableItems
                )
                .SimResult;

            var jobsNeededForNavigationResult =
                await character.PlayerActionService.Navigator.GetJobsNeededForNavigation(
                    monster.Code
                );

            if (jobsNeededForNavigationResult.Value is AppError)
            {
                continue;
            }

            if (fightSim.Outcome.ShouldFight)
            {
                monstersThatCanBeDefeated.Add(
                    new DefeatableMonsterDetails
                    {
                        Monster = monster,
                        RequiredOtherCharactersIfBoss = null,
                    }
                );
            }
            else if (monster.Type == MonsterType.Boss)
            {
                bool canFightBoss = (
                    await FightBossOrchestrator.CanFulfillRequirementsForFightingBoss(
                        character,
                        otherCharacters,
                        gameState,
                        monster
                    )
                ).ShouldFight;

                if (canFightBoss)
                {
                    monstersThatCanBeDefeated.Add(
                        new DefeatableMonsterDetails
                        {
                            Monster = monster,
                            RequiredOtherCharactersIfBoss = otherCharacters,
                        }
                    );
                }
            }
        }

        return monstersThatCanBeDefeated;
    }

    static async Task<OneOf<AppError, List<CharacterJob>>?> ObtainResourceRelatedJob(
        GameState gameState,
        PlayerCharacter character,
        List<DropSchema> itemsInBank,
        string code,
        int requiredAmount,
        bool canTriggerTraining
    )
    {
        List<ResourceSchema> initialResources = gameState.Resources.FindAll(resource =>
            resource.Drops.Find(drop => drop.Code == code && drop.Rate > 0) != null
        );
        List<ResourceSchema> resources = [];

        foreach (var resource in gameState.Resources)
        {
            bool isRelevantResource =
                resource.Drops.Find(drop => drop.Code == code && drop.Rate > 0) != null;

            if (
                isRelevantResource
                && await character.PlayerActionService.Navigator.CanNavigateTo(resource.Code)
            )
            {
                resources.Add(resource);
            }
        }

        if (resources.Count == 0)
        {
            return null;
        }

        List<CharacterJob> jobs = [];

        /** A bit ugly, but allows us to buy some/all of a required source if we can */
        var matchingNpcItems = gameState.NpcItemsDict.GetValueOrNull(code) ?? [];
        var matchingItem = gameState.ItemsDict[code];

        int allowedBudget = await character.GetAllowedBudget();

        foreach (var matchingNpcItem in matchingNpcItems)
        {
            if (
                matchingNpcItem is not null
                && matchingNpcItem.BuyPrice is not null
                && matchingNpcItem.Currency == "gold"
                && EventTracker.IsNpcActive(gameState, matchingNpcItem.Npc)
                && IsItemWorthBuying(matchingItem, matchingNpcItem.Currency, allowedBudget)
            )
            {
                int buyPrice = matchingNpcItem.BuyPrice.Value;

                int priceForAllRequiredItems = buyPrice * requiredAmount;

                if (priceForAllRequiredItems >= allowedBudget)
                {
                    int allowedAmountToWithdraw = await character.GetAllowedWithdrawAmount();

                    int totalAllowedAmount = allowedBudget + allowedAmountToWithdraw;

                    int amountOfGoldToWithdraw =
                        totalAllowedAmount > priceForAllRequiredItems
                            ? totalAllowedAmount - priceForAllRequiredItems
                            : allowedAmountToWithdraw;

                    jobs.Add(
                        new WithdrawGold(
                            character,
                            gameState,
                            Math.Min(allowedAmountToWithdraw, amountOfGoldToWithdraw)
                        )
                    );

                    int amountThatCanBeBought = Math.Min(
                        requiredAmount,
                        (amountOfGoldToWithdraw + allowedBudget) / buyPrice
                    );

                    if (amountThatCanBeBought > 0)
                    {
                        jobs.Add(
                            new BuyItemNpc(
                                character,
                                gameState,
                                code,
                                amountThatCanBeBought,
                                matchingNpcItem.Npc,
                                false,
                                true,
                                true
                            )
                        );
                        requiredAmount -= amountThatCanBeBought;
                    }
                }
                else if (requiredAmount > 0)
                {
                    jobs.Add(
                        new BuyItemNpc(
                            character,
                            gameState,
                            code,
                            requiredAmount,
                            matchingNpcItem.Npc,
                            false,
                            true,
                            true
                        )
                    );

                    requiredAmount = 0;
                }

                if (requiredAmount <= 0)
                {
                    return jobs;
                }
            }
        }

        var viableResource = Items.FindBestResourceToGatherItem(
            character,
            gameState,
            code,
            canTriggerTraining
        );

        if (viableResource is null)
        {
            return new AppError(
                $"Cannot gather item \"{code}\" - no available resources for it",
                ErrorStatus.InsufficientSkill
            );
        }
        var gatherJob = new GatherResourceItem(character, gameState, code, requiredAmount)
        {
            CanTriggerTraining = canTriggerTraining,
        };

        jobs.Add(gatherJob);
        // jobs.Add(gatherJob);
        // return new None();
        //

        return jobs;
    }

    static async Task<OneOf<AppError, List<CharacterJob>>?> ObtainCraftItemRelatedJob(
        PlayerCharacter character,
        GameState gameState,
        ItemSchema matchingItem,
        List<DropSchema> itemsInInventory,
        bool allowUsingItemFromBank,
        List<DropSchema> itemsInBank,
        string code,
        int requiredAmount,
        bool canTriggerTraining = false,
        bool ignoreInventoryFull = false
    )
    {
        List<CharacterJob> jobs = [];

        if (matchingItem.Craft is null)
        {
            return null;
        }

        // if the total ingredients of the items is higher than 60

        int totalIngredientsForCrafting = 0;

        if (
            !canTriggerTraining
            && character.GetSkillLevel(matchingItem.Craft.Skill) < matchingItem.Craft.Level
        )
        {
            return new AppError(
                "Could not craft skill, because skill level is below character's skill level, and triggering training is not allowed"
            );
        }

        /**
        ** E.g. if we are trying to craft 10 potions, requiredAmount would be 10,
        ** but if we item.Craft.Quantity is 2, then we only need to craft 5 times to get 10 potions.
        */
        requiredAmount = (int)Math.Ceiling((double)requiredAmount / matchingItem.Craft.Quantity);

        foreach (var item in matchingItem.Craft.Items)
        {
            totalIngredientsForCrafting += item.Quantity * requiredAmount;
        }

        /*
            We want to split the crafting, if we need a lot of ingredients, e.g. if we need 80 copper ore,
            then it's safer to split it in 2, if we our character's max inventory space is only 100
        */

        List<int> iterations = CalculateObtainItemIterations(
            matchingItem,
            ignoreInventoryFull
                ? character.Schema.InventoryMaxItems
                : character.GetAvailableInventorySpace(),
            requiredAmount
        );

        if (iterations.Count == 0)
        {
            return new AppError("Inventory does not have enough space", ErrorStatus.InventoryFull);
        }

        foreach (var iterationAmount in iterations)
        {
            foreach (var item in matchingItem.Craft.Items)
            {
                int itemAmount = item.Quantity * iterationAmount;

                var result = await InnerGetJobsRequired(
                    new InnerGetJobsParams
                    {
                        Character = character,
                        ItemsInInventory = itemsInInventory,
                        GameState = gameState,
                        AllowUsingItemFromBank = allowUsingItemFromBank,
                        ItemsInBank = itemsInBank,
                        Jobs = jobs,
                        Code = item.Code,
                        Amount = itemAmount,
                        AllowUsingItemFromInventory = true,
                        CanTriggerTraining = canTriggerTraining,
                        FirstIteration = false,
                    }
                );

                switch (result.Value)
                {
                    case AppError jobError:
                        return jobError;
                }
            }
            var craftItemJob = new CraftItem(character, gameState, code, iterationAmount)
            {
                CanTriggerTraining = canTriggerTraining,
            };

            jobs.Add(craftItemJob);
        }

        return jobs;
    }

    static async Task<OneOf<AppError, List<CharacterJob>>?> ObtainTaskCoinsRelatedJob(
        PlayerCharacter character,
        GameState gameState,
        ItemSchema matchingItem,
        NpcItemSchema? matchingNpcItem,
        List<DropSchema> itemsInInventory,
        List<DropSchema> itemsInBank,
        string code,
        int requiredAmount
    )
    {
        if (!gameState.Services.AchievementTracker.HasDoneItemTask)
        {
            return new AppError(
                $"Cannot obtain task items - tasks_farmer achievement is not completed"
            );
        }

        List<CharacterJob> jobs = [];

        if (matchingItem.Code == Items.TasksCoin)
        {
            jobs.Add(
                new DoTaskUntilObtainedItem(
                    character,
                    gameState,
                    TaskType.items,
                    matchingItem.Code,
                    requiredAmount
                )
            );

            return jobs;
        }

        if (matchingItem.Subtype != "task")
        {
            return null;
        }

        // BuyPrice should not be null here - this is how you obtain task items.
        int taskCoinsNeeded = (matchingNpcItem!.BuyPrice ?? 0) * requiredAmount;
        int taskCoinsNeededFromInventory = taskCoinsNeeded;

        var taskCoinsInInventory = itemsInInventory.FirstOrDefault(item =>
            item.Code == Items.TasksCoin
        );

        var taskCoinsInBank = itemsInBank.FirstOrDefault(item => item.Code == Items.TasksCoin);

        taskCoinsNeeded -= Math.Min(taskCoinsInInventory?.Quantity ?? 0, taskCoinsNeeded);

        // For now we only care if the bank has all we need - else the CompleteTask job will withdraw needed coins
        if (
            (taskCoinsInInventory?.Quantity ?? 0) < taskCoinsNeeded
            && (taskCoinsInBank?.Quantity ?? 0) >= taskCoinsNeeded
        )
        {
            int amountToWithdraw = Math.Min(taskCoinsNeeded, taskCoinsInBank?.Quantity ?? 0);

            jobs.Add(
                new WithdrawItem(character, gameState, Items.TasksCoin, amountToWithdraw, true)
            );

            taskCoinsInBank!.Quantity -= amountToWithdraw;
            taskCoinsNeeded = 0;
            taskCoinsNeededFromInventory -= amountToWithdraw;
        }
        if (
            taskCoinsInInventory is not null
            && taskCoinsInInventory.Quantity >= taskCoinsNeededFromInventory
        )
        {
            taskCoinsInInventory.Quantity -= taskCoinsNeededFromInventory;
        }

        if (taskCoinsNeeded == 0 && requiredAmount > 0)
        {
            jobs.Add(
                new BuyItemNpc(
                    character,
                    gameState,
                    code,
                    requiredAmount,
                    matchingNpcItem.Npc,
                    true,
                    true,
                    true
                )
            );
            return jobs;
        }

        // Pick up a task, or complete one you have
        if (character.Schema.TaskType == "monsters")
        {
            var monster = gameState.AvailableMonstersDict.GetValueOrDefault(character.Schema.Task);

            if (monster is null)
            {
                return new AppError(
                    $"Monster with code {code} was not found",
                    ErrorStatus.NotFound
                );
            }

            if (
                FightSim.CalculateFightOutcome(character.Schema, [], monster, gameState).ShouldFight
            )
            {
                jobs.Add(new MonsterTask(character, gameState, matchingItem.Code, requiredAmount));
                return jobs;
            }

            return new AppError(
                $"You cannot obtain item with code {code}, because you need to complete your monster task, and you cannot beat the monster",
                ErrorStatus.InsufficientSkill
            );
        }
        else if (
            string.IsNullOrEmpty(character.Schema.Task)
            || await character.PlayerActionService.CanItemFromItemTaskBeObtained()
        )
        {
            jobs.Add(
                new DoTaskUntilObtainedItem(
                    character,
                    gameState,
                    TaskType.items,
                    matchingItem.Code,
                    requiredAmount
                )
            );
        }
        else
        {
            return new AppError(
                $"You cannot obtain item with code {code}, because the current item task cannot be completed, since it requires items from an event that is not active",
                ErrorStatus.InsufficientSkill
            );
        }

        return jobs;
    }

    static async Task<OneOf<AppError, CharacterJob>?> ObtainMonsterDropsRelatedJob(
        PlayerCharacter character,
        GameState gameState,
        List<DropSchema> itemsInBank,
        string code,
        int requiredAmount,
        bool isMaterialForCraftedItem,
        IImmutableList<string> ignoreContentCodes
    )
    {
        List<MonsterSchema> suitableMonsters = [];

        var monstersThatDropTheItem = gameState.AvailableMonsters.FindAll(monster =>
            monster.Drops.Find(drop => drop.Code == code) is not null
        );

        if (monstersThatDropTheItem.Count == 0)
        {
            return null;
        }

        monstersThatDropTheItem.Sort(
            (b, a) =>
            {
                int aDropRate = a.Drops.Find(drop => drop.Code == code)!.Rate;
                int bDropRate = b.Drops.Find(drop => drop.Code == code)!.Rate;

                // The lower the number, the higher the drop rate, so we want to sort them like this;
                return aDropRate.CompareTo(bDropRate);
            }
        );

        DefeatableMonsterDetails? lowestLevelMonsterDetails = null;

        var foundMonsterThatIsFromEvent = false;

        var otherCharacters = FightBossOrchestrator.GetBestCandidatesToFight(character, gameState);

        var monstersWeCanDefeatThatDropTheItem = await GetDefeatableMonstersFromList(
            character,
            otherCharacters,
            gameState,
            monstersThatDropTheItem,
            itemsInBank,
            ignoreContentCodes
        );

        if (monstersWeCanDefeatThatDropTheItem.Count > 0)
        {
            monstersWeCanDefeatThatDropTheItem =
            [
                .. monstersWeCanDefeatThatDropTheItem.OrderBy((details) => details.Monster.Level),
            ];

            lowestLevelMonsterDetails = monstersWeCanDefeatThatDropTheItem.ElementAt(0);
        }

        if (monstersThatDropTheItem.Count > 0 && monstersWeCanDefeatThatDropTheItem.Count == 0)
        {
            return new AppError(
                $"The item is a monster drop, but we cannot defeat the monsters that drop it"
            );
        }

        if (lowestLevelMonsterDetails is not null)
        {
            // Don't really care if the sim uses the withdrawn items or not, we can fight them

            var job = GetFightMonsterOrFightBossJobForItem(
                character,
                otherCharacters,
                lowestLevelMonsterDetails.RequiredOtherCharactersIfBoss is null,
                gameState,
                lowestLevelMonsterDetails.Monster,
                requiredAmount,
                code,
                isMaterialForCraftedItem
            );
            return job;
        }

        if (monstersWeCanDefeatThatDropTheItem.Count > 0)
        {
            if (foundMonsterThatIsFromEvent)
            {
                return new AppError(
                    $"The monster that drops {code} is likely from an event, but the event is not active - {character.Schema.Name} cannot obtain {code}",
                    ErrorStatus.InsufficientSkill
                );
            }
            else
            {
                return new AppError(
                    $"Cannot fight any monsters that drop item {code} - {character.Schema.Name} would lose",
                    ErrorStatus.InsufficientSkill
                );
            }
        }

        return null;
    }

    static async Task<OneOf<AppError, List<CharacterJob>>?> ObtainNpcItemRelatedJob(
        PlayerCharacter character,
        GameState gameState,
        ItemSchema matchingItem,
        NpcItemSchema matchingNpcItem,
        List<DropSchema> itemsInBank,
        string code,
        int requiredAmount,
        IImmutableList<string> ignoreContentCodes
    )
    {
        List<CharacterJob> jobs = [];

        if (matchingNpcItem.BuyPrice is null)
        {
            return null;
        }

        if (
            gameState.Services.EventTracker.IsEntityFromEvent(matchingNpcItem.Npc)
            && !EventTracker.IsNpcActive(gameState, matchingNpcItem.Npc)
        )
        {
            return new AppError(
                $"The item with code {code} is an NPC item, but the NPC from an event that is not active - currency is {matchingNpcItem.Currency}",
                ErrorStatus.NotFound
            );
        }

        int amountOfCurrency =
            matchingNpcItem.Currency == "gold"
                ? await character.GetAllowedBudget()
                : character.GetItemFromInventory(matchingNpcItem.Currency)?.Quantity ?? 0;

        if (!IsItemWorthBuying(matchingItem, matchingNpcItem.Currency, amountOfCurrency))
        {
            return new AppError(
                $"The item with code {code} can be bought from an NPC, but it's not worth it to do currently",
                ErrorStatus.NotFound
            );
        }

        int neededCurrency = (int)matchingNpcItem.BuyPrice * requiredAmount;

        if (matchingNpcItem.Currency == "gold" && neededCurrency > amountOfCurrency)
        {
            int allowedAmountToWithdraw = await character.GetAllowedWithdrawAmount();

            if (neededCurrency <= amountOfCurrency + allowedAmountToWithdraw)
            {
                jobs.Add(new WithdrawGold(character, gameState, allowedAmountToWithdraw));
                return jobs;
            }
            else
            {
                return new AppError(
                    $"Matching item costs more gold than the character currently has - cannot obtain",
                    ErrorStatus.Undefined
                );
            }
        }

        if (amountOfCurrency < neededCurrency)
        {
            var matchingCurrencyItem = gameState.ItemsDict.GetValueOrNull(matchingNpcItem.Currency);

            if (matchingCurrencyItem is null)
            {
                return new AppError(
                    $"Could not find currency {matchingNpcItem.Code}",
                    ErrorStatus.Undefined
                );
            }

            // var jobsToGetCurrency = await GetJobForGettingCurrency(
            //     character,
            //     gameState,
            //     matchingCurrencyItem,
            //     [],
            //     true,
            //     itemsInBank,
            //     neededCurrency - amountOfCurrency
            // );

            // switch (jobsToGetCurrency.Value)
            // {
            //     case AppError jobError:
            //         return jobError;
            //     case List<CharacterJob> currencyJobs:
            //         jobs = [.. jobs.Concat(currencyJobs)];
            //         break;
            // }
            bool canObtainCurrencyFromMonsters = true;

            var amountInBank =
                itemsInBank.FirstOrDefault(item => item.Code == matchingNpcItem.Currency)?.Quantity
                ?? 0;

            if (amountInBank > 0)
            {
                int amountToWithdraw =
                    amountInBank >= neededCurrency ? neededCurrency : amountInBank;

                jobs.Add(
                    new WithdrawItem(
                        character,
                        gameState,
                        matchingNpcItem.Currency,
                        amountToWithdraw
                    )
                );

                neededCurrency -= amountToWithdraw;

                if (neededCurrency < 0)
                {
                    // Should not happen
                    neededCurrency = 0;
                }
            }

            if (matchingNpcItem.Currency != "gold" && neededCurrency > 0)
            {
                var monstersThatDropCurrency = gameState.AvailableMonsters.FindAll(monster =>
                    monster.Drops.Exists(drop => drop.Code == matchingNpcItem.Currency)
                );

                if (monstersThatDropCurrency.Count == 0)
                {
                    var jobsToGetCurrency = await GetJobForGettingCurrency(
                        character,
                        gameState,
                        matchingCurrencyItem,
                        [],
                        true,
                        itemsInBank,
                        neededCurrency - amountOfCurrency
                    );

                    switch (jobsToGetCurrency.Value)
                    {
                        case AppError jobError:
                            return jobError;
                        case List<CharacterJob> currencyJobs:
                            jobs = [.. jobs.Concat(currencyJobs)];
                            break;
                    }
                    // return new AppError(
                    //     $"Currency \"{matchingNpcItem.Currency}\" cannot be obtained - there are no monsters that drop the currency",
                    //     ErrorStatus.Undefined
                    // );
                }

                var bestOtherCharactersCandidates = FightBossOrchestrator.GetBestCandidatesToFight(
                    character,
                    gameState
                );

                monstersThatDropCurrency =
                [
                    .. (
                        await GetDefeatableMonstersFromList(
                            character,
                            bestOtherCharactersCandidates,
                            gameState,
                            monstersThatDropCurrency,
                            itemsInBank,
                            ignoreContentCodes
                        )
                    ).Select((details) => details.Monster),
                ];

                if (monstersThatDropCurrency.Count == 0)
                {
                    canObtainCurrencyFromMonsters = false;
                }
            }

            if (!canObtainCurrencyFromMonsters)
            {
                return new AppError(
                    $"Currency \"{matchingNpcItem.Currency}\" cannot be obtained - there are monsters that drop it, but they are either not defeatable or from events which are not active",
                    ErrorStatus.Undefined
                );
            }

            if (neededCurrency > 0)
            {
                jobs.Add(
                    new ObtainOrFindItem(
                        character,
                        gameState,
                        matchingNpcItem.Currency,
                        neededCurrency - amountOfCurrency
                    )
                );
            }
        }

        if (requiredAmount > 0)
        {
            jobs.Add(
                new BuyItemNpc(
                    character,
                    gameState,
                    matchingItem.Code,
                    requiredAmount,
                    matchingNpcItem.Npc,
                    true,
                    true,
                    true
                )
            );
        }

        return jobs;
    }

    static bool IsItemWorthBuying(ItemSchema item, string currency, int budget)
    {
        if (budget >= ALLOWED_BUDGET_BEFORE_CAN_SPEND_GOLD_ON_MISC_ITEMS && currency == "gold")
        {
            return true;
        }

        if (item.Type == "utility")
        {
            return false;
        }

        if (item.Type == "resource" && PlayerSkills.AllSkills.Contains(item.Subtype))
        {
            return false;
        }

        return true;
    }

    static async Task<OneOf<AppError, List<CharacterJob>>> GetJobForGettingCurrency(
        PlayerCharacter character,
        GameState gameState,
        ItemSchema item,
        List<DropSchema> itemsInInventory,
        bool allowUsingItemFromBank,
        List<DropSchema> itemsInBank,
        int requiredAmount,
        bool canTriggerTraining = false
    )
    {
        List<CharacterJob> jobs = [];

        var result = await InnerGetJobsRequired(
            new InnerGetJobsParams
            {
                Character = character,
                ItemsInInventory = itemsInInventory,
                GameState = gameState,
                AllowUsingItemFromBank = allowUsingItemFromBank,
                ItemsInBank = itemsInBank,
                Jobs = jobs,
                Code = item.Code,
                Amount = requiredAmount,
                AllowUsingItemFromInventory = true,
                CanTriggerTraining = canTriggerTraining,
                FirstIteration = false,
            }
        );

        switch (result.Value)
        {
            case AppError jobError:
                return jobError;
        }

        return jobs;
    }

    static CharacterJob GetFightMonsterOrFightBossJobForItem(
        PlayerCharacter character,
        List<PlayerCharacter> otherCharacters,
        bool canDefeatAlone,
        GameState gameState,
        MonsterSchema monster,
        int amount,
        string itemCode,
        bool allowUsingItemsFromInventory
    )
    {
        if (canDefeatAlone)
        {
            var job = new FightMonster(character, gameState, monster.Code, amount, itemCode)
            {
                AllowUsingMaterialsFromInventory = allowUsingItemsFromInventory,
            };
            return job;
        }
        else
        {
            return new InitializeFightBoss(
                new InitializeFightBossJobParams
                {
                    Character = character,
                    OtherCharacters = otherCharacters,
                    GameState = gameState,
                    Monster = monster,
                    ItemCode = itemCode,
                    Amount = amount,
                    AllowUsingMaterialsFromInventory = allowUsingItemsFromInventory,
                }
            );
        }
    }

    static bool IsItemAllowedToBeCrafted(ItemSchema item, Dictionary<string, ItemSchema> allItems)
    {
        static bool IsTaskItem(ItemSchema item)
        {
            // A bit hacky,
            return item.Subtype == "task";
        }

        // Doesn't matter if we are using task coins or anything
        // the item is "qualified"
        if (
            ALLOWED_LOW_LEVEL_TASK_ITEMS.Contains(item.Code)
            // Disallow crafting iron tools, I don't think it's worth it, for the crystals
            || (item.Subtype == "tool" && item.Level != 10)
            || item.Level >= MIN_ALLOWED_LEVEL_TO_USE_TASK_ITEMS
        )
        {
            return true;
        }

        bool usesTaskItems =
            IsTaskItem(item)
            || (
                item.Craft is not null
                && item.Craft.Items.Exists(item => IsTaskItem(allItems[item.Code]))
            );

        return !usesTaskItems;
    }

    static IEnumerable<ItemInInventory> GetBudgetObtainablePotions(
        PlayerCharacter character,
        GameState gameState
    )
    {
        IEnumerable<ItemInInventory> obtainablePotions = gameState
            .UtilityItemsDict.Select(item =>
            {
                if (!Items.CanCraftItem(item.Value, character))
                {
                    return null;
                }

                bool isItemEventRelated = Items.DoesItemNeedEventMaterials(item.Value, gameState);

                // Very rudimentary, but we cannot use the "GetObtainablePotions" function here, since it will create an infinite loop.
                // Instead, we assume that we cannot acquire items that need event items, if we don't already have them (then they should be in the availableItems list)
                if (isItemEventRelated)
                {
                    return null;
                }

                bool hasDifficultMonsterMaterial =
                    item.Value.Craft is not null
                    && item.Value.Craft.Items.Any(material =>
                    {
                        var matchingMaterial = gameState.ItemsDict[material.Code];

                        return matchingMaterial.Subtype == "mob"
                            && matchingMaterial.Level > character.Schema.Level;
                    });

                if (hasDifficultMonsterMaterial)
                {
                    return null;
                }

                return new ItemInInventory { Item = item.Value, Quantity = 100 };
            })
            .OfType<ItemInInventory>();

        return obtainablePotions;
    }
}

public record ObtainItemGetJobsParams
{
    public required PlayerCharacter Character { get; init; }
    public required GameState GameState { get; init; }
    public required bool AllowUsingItemFromBank { get; init; }
    public required string Code { get; init; }
    public required int Amount { get; init; }
    public bool AllowUsingItemFromInventory { get; init; } = false;
    public bool CanTriggerTraining { get; init; } = false;
    public bool IgnoreInventoryFull { get; init; } = false;
    public IImmutableList<string> IgnoreContentCodes { get; init; } = [];
}

public record InnerGetJobsParams
{
    public required PlayerCharacter Character { get; set; }
    public required List<DropSchema> ItemsInInventory { get; set; }
    public required GameState GameState { get; set; }
    public required bool AllowUsingItemFromBank { get; set; }
    public required List<DropSchema> ItemsInBank { get; set; }
    public required List<CharacterJob> Jobs { get; set; }
    public required string Code { get; set; }
    public required int Amount { get; set; }
    public bool AllowUsingItemFromInventory { get; set; } = false;
    public bool CanTriggerTraining { get; set; } = false;
    public bool FirstIteration { get; set; } = true;
    public bool IgnoreInventoryFull { get; set; } = false;
    public IImmutableList<string> IgnoreContentCodes { get; init; } = [];
}

public record DefeatableMonsterDetails
{
    public required MonsterSchema Monster { get; set; }
    public required List<PlayerCharacter>? RequiredOtherCharactersIfBoss { get; set; }
}
