using System.Collections.Immutable;
using Application.Artifacts.Schemas;
using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Requests;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Dtos;
using Application.Errors;
using Application.Jobs;
using Application.Records;
using Application.Services;
using Applicaton.Services.FightSimulator;
using JoaArtifactsMMOClient.Application.Game;
using JoaArtifactsMMOClient.Infrastructure;
using Microsoft.OpenApi.Extensions;
using OneOf;
using OneOf.Types;

namespace Application.Character;

/**
*
* The purpose of this class is mostly to separate some of the logic of the PlayerCharacter away
* from the PlayerCharacter class.
*/
public class PlayerActions
{
    public static readonly int MAX_AMOUNT_UTILITY_SLOT = 100;
    public const int QUANTIY_OF_EACH_TELEPORT_POTION = 2;
    private const int MIN_FREE_BANK_SLOTS = 10;
    private readonly GameState gameState;

    private const string Name = "PlayerActionService";

    private readonly ILogger<PlayerActions> Logger;

    private readonly PlayerCharacter Character;
    public readonly Navigator NavigationService;

    public PlayerActions(
        ILogger<PlayerActions> logger,
        GameState gameState,
        PlayerCharacter character
    )
    {
        Logger = logger;
        this.gameState = gameState;
        Character = character;
        NavigationService = new Navigator(character, gameState);
    }

    public async Task<OneOf<AppError, None>> SmartItemEquip(string code, int quantity = 1)
    {
        var item = Character.GetItemFromInventory(code);

        if (item is null)
        {
            return new AppError(
                $"Item not found in inventory with code {code}",
                ErrorStatus.NotFound
            );
        }

        var matchingItem = gameState.ItemsDict.ContainsKey(code) ? gameState.ItemsDict[code] : null;

        if (matchingItem is null)
        {
            return new AppError($"Item not found with code {code}", ErrorStatus.NotFound);
        }

        /**
         * Utility, ring, and amulet slots need different handling, because we have multiple slots that can equip the same kind of item.
         * Utility slots are even more special, because the
        */

        bool isUtility = matchingItem.Type == "utility";

        OneOf<EquipmentSlot, AppError>? itemSlot = null;
        // string slot = item.Slot;

        // We need to handle that we might have x potions already in a slot, so we should fill it up, and then equip more in another slot - we can equip up to 100 per slot
        // We can't equip the same potion in multiple slots
        // We could write utility functions for trying different item slots. It could be the same for rings, pots, and artifacts
        if (isUtility)
        {
            List<string> itemSlotCodes = new List<string>
            {
                PlayerItemSlot.Utility1Slot,
                PlayerItemSlot.Utility2Slot,
            };

            itemSlot = GetEmptyOrEquipmentSlotWithSameItem(itemSlotCodes, isUtility, code);
        }
        else if (matchingItem.Type == "ring")
        {
            if (quantity == 2)
            {
                await Character.EquipItem(
                    new EquipRequest
                    {
                        Code = code,
                        Slot = "ring1",
                        Quantity = 1,
                    }
                );
                await Character.EquipItem(
                    new EquipRequest
                    {
                        Code = code,
                        Slot = "ring2",
                        Quantity = 1,
                    }
                );
                return new None();
            }
            List<string> itemSlotCodes = new List<string>
            {
                PlayerItemSlot.Ring1Slot,
                PlayerItemSlot.Ring2Slot,
            };

            itemSlot = GetEmptyOrEquipmentSlotWithSameItem(itemSlotCodes, false, code);
        }
        else if (matchingItem.Type == "artifact")
        {
            List<string> itemSlotCodes = new List<string>
            {
                PlayerItemSlot.Artifact1Slot,
                PlayerItemSlot.Artifact2Slot,
                PlayerItemSlot.Artifact3Slot,
            };

            itemSlot = GetEmptyOrEquipmentSlotWithSameItem(itemSlotCodes, false, code);
        }
        else
        {
            itemSlot = Character.GetEquipmentSlot(
                (matchingItem.Type + "_slot").FromSnakeToPascalCase()
            );
        }

        if (itemSlot is null)
        {
            return new AppError($"Could not find item slot for item with code \"{code}\"");
        }

        switch (itemSlot.Value.Value)
        {
            case EquipmentSlot equipmentSlot:
                var pascalCaseSlot = equipmentSlot.Slot.Replace("Slot", "").FromPascalToSnakeCase();
                if (equipmentSlot.Code != "")
                {
                    // Trying to equip the same item - at the moment we don't allow using both utility slots for same item
                    if (equipmentSlot.Code == code && isUtility)
                    {
                        var amountThatCanBeAdded = MAX_AMOUNT_UTILITY_SLOT - equipmentSlot.Quantity;

                        int amountToEquip = Math.Min(amountThatCanBeAdded, quantity);

                        await Character.EquipItem(
                            new EquipRequest
                            {
                                Code = code,
                                Slot = pascalCaseSlot,
                                Quantity = amountToEquip,
                            }
                        );

                        return new None();
                    }
                }

                // TODO FIX
                await Character.EquipItem(
                    new EquipRequest
                    {
                        Code = code,
                        Slot = pascalCaseSlot,
                        Quantity = quantity,
                    }
                );

                break;
            case AppError appError:
                return appError;
        }

        return new None();
    }

    public async Task<None> EquipBestFightEquipment(MonsterSchema monster)
    {
        var result = FightSim.FindBestFightEquipment(Character, gameState, monster).SimResult;

        AppLogger
            .GetLogger()
            .LogInformation(
                $"EquipBestFightEquipment: [{Character.Schema.Name}]: Found {result.ItemsToEquip.Count} items to equip before fighting {monster.Code}"
            );

        List<EquipRequest> equipRequests =
        [
            .. result.ItemsToEquip.Select(item => new EquipRequest
            {
                Code = item.Code,
                Slot = item.Slot,
                Quantity = item.Quantity,
            }),
        ];

        if (equipRequests.Count > 0)
        {
            await Character.EquipItems(equipRequests);
        }

        return new None();
    }

    public async Task<CharacterJob?> GetTaskJobIfPossible(bool preferMonsterTask)
    {
        Logger.LogInformation(
            "{Name}: [{Character.Schema.Name}]: GetTaskJobIfPossible: Start",
            Name,
            Character.Schema.Name
        );

        var potentialMonsterTask = await GetMonsterTaskJobIfPossible();

        if (preferMonsterTask && potentialMonsterTask is not null)
        {
            return potentialMonsterTask;
        }

        if (Character.Schema.TaskType == TaskType.items.ToString())
        {
            if (await Character.PlayerActionService.CanItemFromItemTaskBeObtained())
            {
                Logger.LogInformation(
                    $"{Name}: [{Character.Schema.Name}]: GetTaskJobIfPossible: Found new item task"
                );
                return new ItemTask(Character, gameState);
            }
            else if (await CancelTaskJob.CanCancelTask(Character, gameState))
            {
                await CancelTaskJob.DoCancelTask(Character, gameState);
            }
            else
            {
                return null;
            }
        }

        if (await Character.PlayerActionService.CanItemFromItemTaskBeObtained())
        {
            Logger.LogInformation(
                $"{Name}: [{Character.Schema.Name}]: GetTaskJobIfPossible: Found new item task"
            );
            return new ItemTask(Character, gameState);
        }

        Logger.LogInformation(
            $"{Name}: [{Character.Schema.Name}]: GetTaskJobIfPossible: No job found"
        );

        return null;
    }

    public async Task<CharacterJob?> GetMonsterTaskJobIfPossible()
    {
        Logger.LogInformation(
            "{Name}: [{Character.Schema.Name}]: GetMonsterTaskJobIfPossible: Start",
            Name,
            Character.Schema.Name
        );

        if (Character.Schema.TaskType == TaskType.monsters.ToString())
        {
            bool canNavigateTo = await NavigationService.CanNavigateTo(Character.Schema.Task);

            if (!canNavigateTo)
            {
                return null;
            }

            var monster = gameState.AvailableMonstersDict.GetValueOrNull(Character.Schema.Task)!;

            var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

            var obtainablePotions = await Character.PlayerActionService.GetObtainablePotions(
                Character,
                gameState
            );

            var availableItems = Items.MergeItemEntries(
                Items
                    .DropSchemaListToItemInInventoryList(bankItems, gameState.ItemsDict)
                    .Union(obtainablePotions)
                    .ToList()
            );

            var fightSim = FightSim.FindBestFightEquipmentIncludingInventory(
                Character,
                gameState,
                gameState.MonstersDict[monster.Code],
                availableItems,
                null,
                null,
                true
            );

            if (fightSim.SimResult.Outcome.ShouldFight)
            {
                Logger.LogInformation(
                    $"{Name}: [{Character.Schema.Name}]: GetMonsterTaskJobIfPossible: Can defeat monster in monster task - fighting {Character.Schema.TaskTotal - Character.Schema.TaskProgress} x {monster.Code}"
                );

                return new MonsterTask(Character, gameState);
            }
            else
            {
                return null;
            }
        }

        if (
            string.IsNullOrWhiteSpace(Character.Schema.Task)
            && await CanHandlePotentialMonsterTasks()
        )
        {
            Logger.LogInformation(
                "{Name}: [{character.Schema.Name}]: GetTaskJob: Found new monster task",
                Name,
                Character.Schema.Name
            );

            return new MonsterTask(Character, gameState);
        }

        return null;
    }

    public async Task<NextJobToFightResult?> GetNextJobToFightMonster(MonsterSchema monster)
    {
        var jobsToGetItems = await Character.PlayerActionService.GetJobsToGetItemsToFightMonster(
            Character,
            gameState,
            monster
        );

        // Return null if they shouldn't fight, return list of jobs if they should, return empty NextJobToFightResult
        if (jobsToGetItems is null)
        {
            return null;
        }

        if (jobsToGetItems.Count == 0)
        {
            return new NextJobToFightResult { Job = null };
        }

        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        // We assume that items that are lower level, are also easier to get (mobs less difficult to fight).
        // The issue can be that our character might only barely be able to fight the monster, so rather get the easier items first
        jobsToGetItems.Sort(
            (a, b) =>
            {
                bool aIsInBank = bankItems.Exists(item =>
                    item.Code == a.Job.Code && item.Quantity >= a.Job.Amount
                );

                bool bIsInBank = bankItems.Exists(item =>
                    item.Code == b.Job.Code && item.Quantity >= b.Job.Amount
                );

                if (aIsInBank && !bIsInBank)
                {
                    return -1;
                }
                else if (bIsInBank && !aIsInBank)
                {
                    return 1;
                }

                // If we can buy an item straight away, then let us do that first
                var aMatchingNpcItem = gameState.NpcItemsDict.ContainsKey(a.Job.Code);

                var bMatchingNpcItem = gameState.NpcItemsDict.ContainsKey(b.Job.Code);

                if (aMatchingNpcItem && !bMatchingNpcItem)
                {
                    return -1;
                }
                else if (!aMatchingNpcItem && bMatchingNpcItem)
                {
                    return 1;
                }

                var aLevel = gameState.ItemsDict.GetValueOrNull(a.Job.Code)!.Level;
                var bLevel = gameState.ItemsDict.GetValueOrNull(b.Job.Code)!.Level;

                return aLevel.CompareTo(bLevel);
            }
        );

        var nextJob = jobsToGetItems.ElementAtOrDefault(0);

        nextJob?.Job.onAfterSuccessEndHook = async () =>
        {
            Logger.LogDebug(
                $"{Name}: [{Character.Name}]: onAfterSuccessEndHook: Equipping {nextJob.Job.Amount} x {nextJob.Job.Code}"
            );
            // TODO: In general, we should figure out how we handle rings/artifacts - how do we really know which item to replace? By level?
            await Character.EquipItem(
                new EquipRequest
                {
                    Code = nextJob.Job.Code,
                    Slot = nextJob.Slot.Slot.FromPascalToSnakeCase(),
                    Quantity = nextJob.Job.Amount,
                }
            );
        };

        return new NextJobToFightResult { Job = nextJob?.Job };
    }

    public async Task<bool> CanHandlePotentialMonsterTasks()
    {
        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        var obtainablePotions = await Character.PlayerActionService.GetObtainablePotions(
            Character,
            gameState
        );

        var availableItems = Items.MergeItemEntries(
            Items
                .DropSchemaListToItemInInventoryList(bankItems, gameState.ItemsDict)
                .Union(obtainablePotions)
                .ToList()
        );
        foreach (var task in gameState.Tasks)
        {
            if (task.Type != TaskType.monsters)
            {
                continue;
            }

            var matchingMonster = gameState.AvailableMonstersDict.GetValueOrNull(task.Code)!;

            if (matchingMonster.Level > Character.Schema.Level)
            {
                continue;
            }

            if (
                !FightSim
                    .FindBestFightEquipmentIncludingInventory(
                        Character,
                        gameState,
                        matchingMonster,
                        availableItems,
                        null,
                        null,
                        true
                    )
                    .SimResult.Outcome.ShouldFight
            )
            {
                return false;
            }
        }

        return true;
    }

    public async Task<RecycleResponse> SmartRecycle(ItemSchema item, int quantity)
    {
        int highestCharacterLevel = gameState.GetCharacterLevelRange().Highest;

        bool isValuable =
            item.Craft is not null
            && (
                item.Level >= highestCharacterLevel - RecycleUnusedItems.RECYCLE_LEVEL_DIFF
                || item.Craft.Items.Exists(material =>
                    gameState.ItemsDict[material.Code].Subtype == "task"
                )
            );

        bool shouldEnhanceRecycle = false;

        if (isValuable && item.Craft is not null)
        {
            int costToEnhanceRecycle = RecycleItem.GetCostOfEnhancedRecycle(item) * quantity;

            shouldEnhanceRecycle = await Character.GetAllowedBudget() >= costToEnhanceRecycle;
        }

        return await Character.Recycle(item.Code, quantity, shouldEnhanceRecycle);
    }

    public int GetRecycleCostPerMaterialForItem(ItemSchema item)
    {
        if (item.Level <= 20)
        {
            return 5;
        }
        else if (item.Level <= 30)
        {
            return 10;
        }
        else if (item.Level <= 40)
        {
            return 15;
        }
        else if (item.Level <= 45)
        {
            return 20;
        }
        else
        {
            return 25;
        }
    }

    public static CharacterSchema SimulateItemEquip(
        CharacterSchema characterSchema,
        ItemSchema? currentItem,
        ItemSchema? newItem,
        string itemSlot,
        int? amount
    )
    {
        var schemaWithNewItem = characterSchema with { };
        ItemSchema? equippedItem = currentItem;

        int initialHp = schemaWithNewItem.Hp;

        if (equippedItem is not null)
        {
            foreach (var effect in equippedItem!.Effects)
            {
                string effectName = effect.Code;

                var currentValue = GetStatValue(schemaWithNewItem, effectName);

                // Happens if an item isn't directly a stat, e.g. heal, boost_dmg.
                if (currentValue is not null)
                {
                    SetStatValue(schemaWithNewItem, effectName, (int)currentValue - effect.Value);
                }
            }
        }

        if (newItem is not null)
        {
            foreach (var effect in newItem.Effects)
            {
                string effectName = effect.Code;

                var currentValue = GetStatValue(schemaWithNewItem, effectName);

                if (currentValue is not null)
                {
                    SetStatValue(schemaWithNewItem, effectName, (int)currentValue + effect.Value);
                }
            }
        }

        SetItemSlot(schemaWithNewItem, itemSlot, newItem?.Code ?? "");

        // For utility items
        if (amount is not null && newItem?.Type == "utility")
        {
            switch (itemSlot)
            {
                case "Utility1Slot":
                    schemaWithNewItem.Utility1SlotQuantity = (int)amount;
                    break;
                case "Utility2Slot":
                    schemaWithNewItem.Utility2SlotQuantity = (int)amount;
                    break;
            }
        }

        /**
        ** We want to ensure that the MaxHP is changed with respect to the new HP. E.g. if the new item gives us 20 more HP, then it also gives us 20 more MaxHP,
        ** and the same if it's reduced.
        */
        if (schemaWithNewItem.Hp != initialHp)
        {
            int hpDifference = initialHp - schemaWithNewItem.Hp;

            // If initial HP was higher, we want to reduce the max HP, and if lower, we want to add more HP
            schemaWithNewItem.MaxHp -= hpDifference;
        }

        return schemaWithNewItem;
    }

    public async Task<OneOf<AppError, None>> EquipBestGatheringEquipment(Skill skill)
    {
        if (!Skills.GatheringSkills.Contains(skill))
        {
            // TODO: Invalid argument, but eh
            return new AppError($"Skill \"{skill}\" is not a valid gathering skill");
        }

        var skillName = Skills
            .SkillToGatheringEffect(skill)
            .GetDisplayName()
            .FromPascalToSnakeCase();

        foreach (var item in Character.Schema.Inventory)
        {
            if (string.IsNullOrEmpty(item.Code))
            {
                continue;
            }
            var matchingItemInInventory = gameState.ItemsDict[item.Code];

            // Should really never happen that matchingItem is null
            var itemInInventoryEffect = matchingItemInInventory.Effects.FirstOrDefault(effect =>
                effect.Code == skillName
            );

            if (itemInInventoryEffect is null)
            {
                continue;
            }

            if (Items.IsEquipment(matchingItemInInventory.Type))
            {
                var itemSlotsTheItemFits = Items.GetItemSlotsFromItemType(
                    matchingItemInInventory.Type
                );

                // For now we assume that items that can fit in multiple slots, e.g. ring 1, 2, 3, etc won't have these effects.
                // It would be cool to be able to handle it, but it will mean that we have to swap around items potentially, etc.
                // e.g. Ring 1 and 2 both have a bonus to alchemy, then we want to make sure that we only swap out the ring with the
                // lowest bonus, if the ring we are evaluating has higher than any of the other.
                if (itemSlotsTheItemFits.Length > 0)
                {
                    var equipmentSlot = Character.GetEquipmentSlot(itemSlotsTheItemFits[0]);

                    if (equipmentSlot.Code == "")
                    {
                        await Character.SmartItemEquip(matchingItemInInventory.Code);
                    }
                    else
                    {
                        var equippedItemInSlot = gameState.ItemsDict.GetValueOrNull(
                            equipmentSlot.Code
                        );

                        if (equippedItemInSlot is null)
                        {
                            return new AppError(
                                $"Matching item in inventory is null for code \"{equipmentSlot.Code}\""
                            );
                        }

                        var equippedItemValue =
                            equippedItemInSlot
                                .Effects.Find(effect => effect.Code == skillName)
                                ?.Value
                            ?? 0;

                        // For gathering skills, the lower value, the better, e.g. -10 alchemy means 10% faster gathering
                        if (equippedItemValue > itemInInventoryEffect.Value)
                        {
                            Logger.LogInformation(
                                $"EquipBestGatheringEquipment: Equipping \"{item.Code}\" instead of \"{equipmentSlot.Code}\" for {Character.Schema.Name} for \"{skill}\""
                            );

                            await Character.SmartItemEquip(matchingItemInInventory.Code);
                        }
                    }
                }
            }
        }

        return new None();
    }

    public EquipmentSlot? GetEmptyOrEquipmentSlotWithSameItem(
        List<string> itemSlotCodes,
        bool isUtility,
        string itemCode
    )
    {
        EquipmentSlot? itemSlot = null;

        foreach (var slot in itemSlotCodes)
        {
            var inventorySlot = Character.GetEquipmentSlot(slot)!;

            if (isUtility && inventorySlot.Code == itemCode || inventorySlot.Code == "")
            {
                itemSlot = inventorySlot;
                break;
            }
        }
        // foreach (var slot in itemSlotCodes)
        // {
        //     var inventorySlot = Character.GetEquipmentSlot(slot)!;

        //     if (isUtility && inventorySlot.Code == itemCode || inventorySlot.Code == "")
        //     {
        //         itemSlot = inventorySlot;
        //         break;
        //     }
        // }

        // Just take the last one, if we didn't find a better match
        return itemSlot;
    }

    public async Task<bool> CanObtainItem(
        ItemSchema item,
        int Quantity = 1,
        bool allowTriggerTraining = true,
        IImmutableList<string>? ignoreContentCodes = null
    )
    {
        var canObtainIt = await ObtainItem.GetJobsRequired(
            new ObtainItemGetJobsParams
            {
                Character = Character,
                GameState = gameState,
                AllowUsingItemFromBank = true,
                Code = item.Code,
                Amount = Quantity,
                AllowUsingItemFromInventory = true,
                CanTriggerTraining = allowTriggerTraining,
                IgnoreInventoryFull = true,
                IgnoreContentCodes = ignoreContentCodes ?? [],
            }
        );

        switch (canObtainIt.Value)
        {
            case AppError:
                return false;
        }

        return true;
    }

    public async Task<List<ItemInInventory>> GetObtainablePotions(
        PlayerCharacter character,
        GameState gameState,
        IImmutableList<string>? ignoreContentCodes = null
    )
    {
        List<ItemInInventory> allPotions = [];

        foreach (var item in gameState.UtilityItemsDict)
        {
            var matchingItem = gameState.ItemsDict[item.Key];

            // bool isItemNonEventOrNonMob =
            //     matchingItem.Craft is not null
            //     && matchingItem.Craft.Items.All(material =>
            //     {
            //         var matchingMaterial = gameState.ItemsDict[material.Code];
            //         return !(
            //             matchingMaterial.Subtype == "mob"
            //             || gameState.Services.EventService.IsEntityFromEvent(material.Code)
            //         );
            //     });

            // if (!isItemNonEventOrNonMob)
            // {
            //     continue;
            // }

            var canObtain = await character.PlayerActionService.CanObtainItem(
                matchingItem,
                100,
                false,
                ignoreContentCodes
            );

            if (canObtain)
            {
                allPotions.Add(new ItemInInventory { Item = matchingItem, Quantity = 100 });
            }
        }

        return allPotions;
    }

    public async Task<List<CharacterJobAndEquipmentSlot>?> GetJobsToGetItemsToFightMonster(
        PlayerCharacter character,
        GameState gameState,
        MonsterSchema monster
    )
    {
        var bankItems = await gameState.Services.BankItemCache.GetBankItems(this.Character, false);

        var bankItemDict = new Dictionary<string, DropSchema>();

        foreach (var item in bankItems)
        {
            // Cloning for changing the quantity
            bankItemDict.Add(item.Code, item with { });
        }

        var bestFightItemsResult = await Items.GetBestFightItemsFromObtainableItems(
            character,
            gameState,
            monster,
            bankItemDict
        );

        // We only try to disprove this, if we have items to go through
        bool allItemsAreInWishlist = bestFightItemsResult.Items.Count > 0;

        List<CharacterJobAndEquipmentSlot> jobs = [];

        foreach (var item in bestFightItemsResult.Items)
        {
            var matchingItem = gameState.ItemsDict[item.Code];

            // We don't want to obtain the potions here - the FightMonster job should take care of it
            if (matchingItem.Type == "utility")
            {
                continue;
            }

            if (character.ExistsInWishlist(item.Code))
            {
                continue;
            }
            else
            {
                allItemsAreInWishlist = false;
            }

            var result = character.GetEquippedItemOrInInventory(item.Code);

            (EquipmentSlot inventorySlot, bool isEquipped)? itemInInventory =
                result.Count > 0 ? result.ElementAt(0)! : null;

            int amountToObtain = item.Quantity;

            if (itemInInventory is not null)
            {
                if (itemInInventory.Value.inventorySlot.Quantity >= amountToObtain)
                {
                    continue;
                }

                amountToObtain -= itemInInventory.Value.inventorySlot.Quantity;
            }

            // Find crafter
            Logger.LogInformation(
                $"{Name}: [{character.Schema.Name}]: GetIndividualHighPrioJob: Job found - acquire {item.Code} x {1} for fighting"
            );

            jobs.Add(
                new CharacterJobAndEquipmentSlot
                {
                    Job = new ObtainOrFindItem(character, gameState, item.Code, amountToObtain),
                    Slot = item,
                }
            );
        }

        /**
        ** This is usually if we are just too low level to fight the monster,
        ** and we therefore cannot get the required equipment yet.
        */
        if (
            jobs.Count == 0
            && (allItemsAreInWishlist || !bestFightItemsResult.FightSimResult.Outcome.ShouldFight)
        )
        {
            return null;
        }

        int itemsAmount = 0;
        int slotAmount = 0;

        foreach (var job in jobs)
        {
            itemsAmount += job.Job.Amount;
            slotAmount += 1;
        }

        return jobs;
    }

    public static async Task DepositIrrelevantPotionsForFight(
        PlayerCharacter character,
        GameState gameState,
        CharacterSchema schema,
        MonsterSchema monster
    )
    {
        List<string> potionEffectsToSkip = Effects.GetPotionEffectsToSkip(schema, monster);

        // if (!EffectService.SimpleIsPreFightPotionWorthUsing(fightSimResult))
        // {
        //     foreach (var effect in EffectService.preFightEffects)
        //     {
        //         potionEffectsToSkip.Add(effect);
        //     }
        // }

        List<(int Slot, string ItemCode, int Amount)> utilitySlots = [];

        utilitySlots.Add((1, character.Schema.Utility1Slot, character.Schema.Utility1SlotQuantity));
        utilitySlots.Add((2, character.Schema.Utility2Slot, character.Schema.Utility2SlotQuantity));

        foreach (var utility in utilitySlots)
        {
            var matchingItem = gameState.ItemsDict.GetValueOrNull(utility.ItemCode);

            if (
                matchingItem is not null
                && matchingItem.Effects.Exists(effect => potionEffectsToSkip.Contains(effect.Code))
            )
            {
                await character.PlayerActionService.DepositPotions(
                    utility.Slot,
                    utility.ItemCode,
                    utility.Amount
                );
            }
        }
    }

    public async Task DepositPotions(int utilitySlot, string itemCode, int amount)
    {
        int amountToUnequip = Math.Min(Character.GetAvailableInventorySpace() - 5, amount);

        while (amountToUnequip > 0)
        {
            int amountToDeposit = Math.Min(Character.GetAvailableInventorySpace(), amountToUnequip);

            if (amountToDeposit == 0)
            {
                break;
            }

            await Character.NavigateTo(ContentCode.Bank);
            await Character.UnequipItem(
                new UnequipRequest
                {
                    Slot = $"Utility{utilitySlot}".FromPascalToSnakeCase(),
                    Quantity = amountToDeposit,
                }
            );
            await Character.DepositBankItem(
                new List<WithdrawOrDepositItemRequest>
                {
                    new WithdrawOrDepositItemRequest
                    {
                        Code = itemCode,
                        Quantity = amountToDeposit,
                    },
                }
            );

            amountToUnequip = Character.GetEquipmentSlot($"Utility{utilitySlot}Slot").Quantity;
        }
    }

    public async Task UnequipAndDepositPotions()
    {
        List<(int Slot, string ItemCode, int Amount)> utilitySlots = [];

        utilitySlots.Add((1, Character.Schema.Utility1Slot, Character.Schema.Utility1SlotQuantity));
        utilitySlots.Add((2, Character.Schema.Utility2Slot, Character.Schema.Utility2SlotQuantity));

        foreach (var (Slot, ItemCode, Amount) in utilitySlots)
        {
            await Character.PlayerActionService.DepositPotions(Slot, ItemCode, Amount);
        }
    }

    /**
    ** Item tasks require you to gather items from events, which might not currently be ongoing.
    */
    public async Task<bool> CanItemFromItemTaskBeObtained()
    {
        if (string.IsNullOrWhiteSpace(Character.Schema.TaskType))
        {
            return true;
        }

        if (Character.Schema.TaskType != "items")
        {
            return false;
        }

        ItemSchema itemFromTask = gameState.ItemsDict[Character.Schema.Task];

        if (
            await CancelTaskJob.ShouldCancelTask(gameState, itemFromTask)
            // This is mostly to prevent having to gather fish that we are too low level to catch, but high enough cooking level to cook
            || !await CanObtainItem(
                itemFromTask,
                Character.Schema.TaskTotal - Character.Schema.TaskProgress,
                false
            )
        )
        {
            return false;
        }

        return true;
    }

    public async Task CancelTask()
    {
        if (string.IsNullOrWhiteSpace(Character.Schema.Task))
        {
            return;
        }

        int tasksCoinsInInventory = Character.GetItemFromInventory(Items.TasksCoin)?.Quantity ?? 0;

        if (tasksCoinsInInventory < Items.CancelTaskPrice)
        {
            int tasksCoinsInBank =
                (await gameState.Services.BankItemCache.GetBankItems(Character))
                    .FirstOrDefault(item => item.Code == Items.TasksCoin)
                    ?.Quantity ?? 0;

            if (tasksCoinsInBank >= Items.CancelTaskPrice)
            {
                await Character.NavigateTo(ContentCode.Bank);

                await Character.WithdrawBankItem(
                    new List<WithdrawOrDepositItemRequest>
                    {
                        new WithdrawOrDepositItemRequest
                        {
                            Code = Items.TasksCoin,
                            Quantity = Items.CancelTaskPrice,
                        },
                    }
                );
            }
        }

        string tasksMasterCode = (
            Character.Schema.Task == TaskType.items.ToString() ? TaskType.items : TaskType.monsters
        ).ToString();

        await Character.NavigateTo(tasksMasterCode);
    }

    public async Task DepositAllItems()
    {
        var items = Character
            .Schema.Inventory.Where(item => !string.IsNullOrWhiteSpace(item.Code))
            .ToList();

        if (items.Count == 0)
        {
            return;
        }

        await Character.NavigateTo(ContentCode.Bank);

        await Character.DepositBankItem(
            [
                .. items
                    .Where(item => !string.IsNullOrWhiteSpace(item.Code))
                    .Select(item => new WithdrawOrDepositItemRequest
                    {
                        Code = item.Code,
                        Quantity = item.Quantity,
                    }),
            ]
        );
    }

    public async Task WithdrawTeleportPotions()
    {
        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        foreach (var item in bankItems)
        {
            if (string.IsNullOrWhiteSpace(item.Code))
            {
                continue;
            }

            var matchingItem = gameState.ItemsDict[item.Code];

            if (!Items.IsTeleportPotion(matchingItem))
            {
                continue;
            }

            int quantityInInventory = Character.GetItemFromInventory(item.Code)?.Quantity ?? 0;

            if (quantityInInventory >= QUANTIY_OF_EACH_TELEPORT_POTION)
            {
                continue;
            }

            int amountNeeded = QUANTIY_OF_EACH_TELEPORT_POTION - quantityInInventory;

            int amountToWithdraw = Math.Min(
                Math.Min(amountNeeded, item.Quantity),
                Character.GetAvailableInventorySpace()
            );

            if (amountToWithdraw > 0)
            {
                await Character.NavigateTo(ContentCode.Bank);
                await Character.WithdrawBankItem(
                    [
                        new WithdrawOrDepositItemRequest
                        {
                            Code = item.Code,
                            Quantity = amountToWithdraw,
                        },
                    ]
                );
            }
        }
    }

    public async Task WithdrawAndUseConsumableBags()
    {
        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        foreach (var item in bankItems)
        {
            if (string.IsNullOrWhiteSpace(item.Code))
            {
                continue;
            }

            var matchingItem = gameState.ItemsDict[item.Code];

            if (
                matchingItem.Subtype == "bag"
                && matchingItem.Type == "consumable"
                && Character.GetAvailableInventorySpace() >= item.Quantity
                && Character.GetAvailableInventorySlots() > 0
            )
            {
                await Character.NavigateTo(ContentCode.Bank);
                await Character.WithdrawBankItem(
                    [
                        new WithdrawOrDepositItemRequest
                        {
                            Code = item.Code,
                            Quantity = item.Quantity,
                        },
                    ]
                );
            }
        }

        foreach (var item in Character.Schema.Inventory)
        {
            if (string.IsNullOrWhiteSpace(item.Code))
            {
                continue;
            }

            var matchingItem = gameState.ItemsDict[item.Code];

            if (matchingItem.Subtype == "bag" && matchingItem.Type == "consumable")
            {
                await Character.UseItem(item.Code, item.Quantity);
            }
        }
    }

    public async Task BuyBankSpaceIfNeeded()
    {
        var result = await gameState.Services.BankItemCache.GetBankDetails();

        if (result.NextExpansionCost < Character.Schema.Gold + result.Gold)
        {
            var itemsInBank = await gameState.Services.BankItemCache.GetBankItems(null);

            int amountFree = result.Slots - itemsInBank.Count;

            if (amountFree <= MIN_FREE_BANK_SLOTS)
            {
                int amountNeededToWithdraw =
                    result.NextExpansionCost > Character.Schema.Gold
                        ? result.NextExpansionCost - Character.Schema.Gold
                        : 0;

                if (amountNeededToWithdraw > 0)
                {
                    Logger.LogInformation(
                        $"[{Character.Schema.Name}] withdrawing {amountNeededToWithdraw} to buy bank expansions"
                    );
                    await Character.NavigateTo(ContentCode.Bank);
                    await Character.WithdrawBankGold(amountNeededToWithdraw);
                }

                Logger.LogInformation(
                    $"[{Character.Schema.Name}] buying bank expansions, free bank slots is {amountFree} - got {Character.Schema.Gold} gold, next expansion costs {result.NextExpansionCost}"
                );
                // Buy bank expansion
                await Character.NavigateTo(ContentCode.Bank);
                await Character.BuyBankExpansion(Character.Schema.Name);
            }
        }
    }

    public static string GetBestNonCombatEffectWithLevelDiff(int skillLevel, int resourceLevel)
    {
        if (skillLevel == PlayerCharacter.MAX_LEVEL)
        {
            return Effect.Prospecting;
        }

        return Calculations.DoesActivityGiveXp(skillLevel, resourceLevel)
            ? Effect.Wisdom
            : Effect.Prospecting;
    }

    public async Task BeforeMoveHook(string goingToContentCode, MapSchema currentMap)
    {
        if (goingToContentCode != "bank" && currentMap.Interactions.Content?.Code == "bank")
        {
            await BuyBankSpaceIfNeeded();

            if (
                Character.GetAvailableInventorySpace() > 50
                && Character.GetAvailableInventorySlots() > 10
            )
            {
                await WithdrawTeleportPotions();
            }
        }
    }

    public async Task<CharacterJob?> GetJobToFightMonster(MonsterSchema monster, int amountToKill)
    {
        var bankItems = await gameState.Services.BankItemCache.GetBankItems(Character);

        var obtainablePotions = await Character.PlayerActionService.GetObtainablePotions(
            Character,
            gameState
        );

        var availableItems = Items.MergeItemEntries(
            Items
                .DropSchemaListToItemInInventoryList(bankItems, gameState.ItemsDict)
                .Union(obtainablePotions)
                .ToList()
        );

        var fightSim = FightSim.FindBestFightEquipmentIncludingInventory(
            Character,
            gameState,
            monster,
            availableItems,
            null,
            null,
            true
        );

        if (fightSim.SimResult.Outcome.ShouldFight)
        {
            Logger.LogInformation(
                $"{Name}: [{Character.Schema.Name}]: GetMonsterEventjob: Can fight monster with items from bank - fighting {TrainCombat.AMOUNT_TO_KILL} x {monster.Code}"
            );
            return new FightMonster(Character, gameState, monster.Code, amountToKill);
        }

        return null;
    }

    public static int? GetStatValue(CharacterSchema characterSchema, string snakeCasedPropertyName)
    {
        int? value = snakeCasedPropertyName switch
        {
            SnakeCasedCharacterProperties.Xp => characterSchema.Xp,
            SnakeCasedCharacterProperties.MaxXp => characterSchema.MaxXp,
            SnakeCasedCharacterProperties.Gold => characterSchema.Gold,
            SnakeCasedCharacterProperties.Speed => characterSchema.Speed,
            SnakeCasedCharacterProperties.MiningLevel => characterSchema.MiningLevel,
            SnakeCasedCharacterProperties.MiningXp => characterSchema.MiningXp,
            SnakeCasedCharacterProperties.MiningMaxXp => characterSchema.MiningMaxXp,
            SnakeCasedCharacterProperties.WoodcuttingLevel => characterSchema.WoodcuttingLevel,
            SnakeCasedCharacterProperties.WoodcuttingXp => characterSchema.WoodcuttingXp,
            SnakeCasedCharacterProperties.WoodcuttingMaxXp => characterSchema.WoodcuttingMaxXp,
            SnakeCasedCharacterProperties.FishingLevel => characterSchema.FishingLevel,
            SnakeCasedCharacterProperties.FishingXp => characterSchema.FishingXp,
            SnakeCasedCharacterProperties.FishingMaxXp => characterSchema.FishingMaxXp,
            SnakeCasedCharacterProperties.WeaponcraftingLevel =>
                characterSchema.WeaponcraftingLevel,
            SnakeCasedCharacterProperties.WeaponcraftingXp => characterSchema.WeaponcraftingXp,
            SnakeCasedCharacterProperties.WeaponcraftingMaxXp =>
                characterSchema.WeaponcraftingMaxXp,
            SnakeCasedCharacterProperties.GearcraftingLevel => characterSchema.GearcraftingLevel,
            SnakeCasedCharacterProperties.GearcraftingXp => characterSchema.GearcraftingXp,
            SnakeCasedCharacterProperties.GearcraftingMaxXp => characterSchema.GearcraftingMaxXp,
            SnakeCasedCharacterProperties.CookingLevel => characterSchema.CookingLevel,
            SnakeCasedCharacterProperties.CookingXp => characterSchema.CookingXp,
            SnakeCasedCharacterProperties.CookingMaxXp => characterSchema.CookingMaxXp,
            SnakeCasedCharacterProperties.AlchemyLevel => characterSchema.AlchemyLevel,
            SnakeCasedCharacterProperties.AlchemyXp => characterSchema.AlchemyXp,
            SnakeCasedCharacterProperties.AlchemyMaxXp => characterSchema.AlchemyMaxXp,
            SnakeCasedCharacterProperties.JewelrycraftingLevel =>
                characterSchema.JewelrycraftingLevel,
            SnakeCasedCharacterProperties.JewelrycraftingXp => characterSchema.JewelrycraftingXp,
            SnakeCasedCharacterProperties.JewelrycraftingMaxXp =>
                characterSchema.JewelrycraftingMaxXp,
            SnakeCasedCharacterProperties.Haste => characterSchema.Haste,
            SnakeCasedCharacterProperties.Wisdom => characterSchema.Wisdom,
            SnakeCasedCharacterProperties.Prospecting => characterSchema.Prospecting,
            SnakeCasedCharacterProperties.Level => characterSchema.Level,
            SnakeCasedCharacterProperties.Hp => characterSchema.Hp,
            SnakeCasedCharacterProperties.MaxHp => characterSchema.MaxHp,
            SnakeCasedCharacterProperties.AttackFire => characterSchema.AttackFire,
            SnakeCasedCharacterProperties.AttackEarth => characterSchema.AttackEarth,
            SnakeCasedCharacterProperties.AttackWater => characterSchema.AttackWater,
            SnakeCasedCharacterProperties.AttackAir => characterSchema.AttackAir,
            SnakeCasedCharacterProperties.ResFire => characterSchema.ResFire,
            SnakeCasedCharacterProperties.ResEarth => characterSchema.ResEarth,
            SnakeCasedCharacterProperties.ResWater => characterSchema.ResWater,
            SnakeCasedCharacterProperties.ResAir => characterSchema.ResAir,
            SnakeCasedCharacterProperties.Dmg => characterSchema.Dmg,
            SnakeCasedCharacterProperties.DmgFire => characterSchema.DmgFire,
            SnakeCasedCharacterProperties.DmgEarth => characterSchema.DmgEarth,
            SnakeCasedCharacterProperties.DmgWater => characterSchema.DmgWater,
            SnakeCasedCharacterProperties.DmgAir => characterSchema.DmgAir,
            SnakeCasedCharacterProperties.CriticalStrike => characterSchema.CriticalStrike,
            SnakeCasedCharacterProperties.Initiative => characterSchema.Initiative,
            SnakeCasedCharacterProperties.Threat => characterSchema.Threat,
            _ => null,
        };

        return value;
    }

    public static void SetStatValue(
        CharacterSchema characterSchema,
        string snakeCasedPropertyName,
        int value
    )
    {
        switch (snakeCasedPropertyName)
        {
            case SnakeCasedCharacterProperties.Xp:
                characterSchema.Xp = value;
                break;
            case SnakeCasedCharacterProperties.MaxXp:
                characterSchema.MaxXp = value;
                break;
            case SnakeCasedCharacterProperties.Gold:
                characterSchema.Gold = value;
                break;
            case SnakeCasedCharacterProperties.Speed:
                characterSchema.Speed = value;
                break;
            case SnakeCasedCharacterProperties.MiningLevel:
                characterSchema.MiningLevel = value;
                break;
            case SnakeCasedCharacterProperties.MiningXp:
                characterSchema.MiningXp = value;
                break;
            case SnakeCasedCharacterProperties.MiningMaxXp:
                characterSchema.MiningMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.WoodcuttingLevel:
                characterSchema.WoodcuttingLevel = value;
                break;
            case SnakeCasedCharacterProperties.WoodcuttingXp:
                characterSchema.WoodcuttingXp = value;
                break;
            case SnakeCasedCharacterProperties.WoodcuttingMaxXp:
                characterSchema.WoodcuttingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.FishingLevel:
                characterSchema.FishingLevel = value;
                break;
            case SnakeCasedCharacterProperties.FishingXp:
                characterSchema.FishingXp = value;
                break;
            case SnakeCasedCharacterProperties.FishingMaxXp:
                characterSchema.FishingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.WeaponcraftingLevel:
                characterSchema.WeaponcraftingLevel = value;
                break;
            case SnakeCasedCharacterProperties.WeaponcraftingXp:
                characterSchema.WeaponcraftingXp = value;
                break;
            case SnakeCasedCharacterProperties.WeaponcraftingMaxXp:
                characterSchema.WeaponcraftingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.GearcraftingLevel:
                characterSchema.GearcraftingLevel = value;
                break;
            case SnakeCasedCharacterProperties.GearcraftingXp:
                characterSchema.GearcraftingXp = value;
                break;
            case SnakeCasedCharacterProperties.GearcraftingMaxXp:
                characterSchema.GearcraftingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.CookingLevel:
                characterSchema.CookingLevel = value;
                break;
            case SnakeCasedCharacterProperties.CookingXp:
                characterSchema.CookingXp = value;
                break;
            case SnakeCasedCharacterProperties.CookingMaxXp:
                characterSchema.CookingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.AlchemyLevel:
                characterSchema.AlchemyLevel = value;
                break;
            case SnakeCasedCharacterProperties.AlchemyXp:
                characterSchema.AlchemyXp = value;
                break;
            case SnakeCasedCharacterProperties.AlchemyMaxXp:
                characterSchema.AlchemyMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.JewelrycraftingLevel:
                characterSchema.JewelrycraftingLevel = value;
                break;
            case SnakeCasedCharacterProperties.JewelrycraftingXp:
                characterSchema.JewelrycraftingXp = value;
                break;
            case SnakeCasedCharacterProperties.JewelrycraftingMaxXp:
                characterSchema.JewelrycraftingMaxXp = value;
                break;
            case SnakeCasedCharacterProperties.Haste:
                characterSchema.Haste = value;
                break;
            case SnakeCasedCharacterProperties.Wisdom:
                characterSchema.Wisdom = value;
                break;
            case SnakeCasedCharacterProperties.Prospecting:
                characterSchema.Prospecting = value;
                break;
            case SnakeCasedCharacterProperties.Level:
                characterSchema.Level = value;
                break;
            case SnakeCasedCharacterProperties.Hp:
                characterSchema.Hp = value;
                break;
            case SnakeCasedCharacterProperties.MaxHp:
                characterSchema.MaxHp = value;
                break;
            case SnakeCasedCharacterProperties.AttackFire:
                characterSchema.AttackFire = value;
                break;
            case SnakeCasedCharacterProperties.AttackEarth:
                characterSchema.AttackEarth = value;
                break;
            case SnakeCasedCharacterProperties.AttackWater:
                characterSchema.AttackWater = value;
                break;
            case SnakeCasedCharacterProperties.AttackAir:
                characterSchema.AttackAir = value;
                break;
            case SnakeCasedCharacterProperties.ResFire:
                characterSchema.ResFire = value;
                break;
            case SnakeCasedCharacterProperties.ResEarth:
                characterSchema.ResEarth = value;
                break;
            case SnakeCasedCharacterProperties.ResWater:
                characterSchema.ResWater = value;
                break;
            case SnakeCasedCharacterProperties.ResAir:
                characterSchema.ResAir = value;
                break;
            case SnakeCasedCharacterProperties.Dmg:
                characterSchema.Dmg = value;
                break;
            case SnakeCasedCharacterProperties.DmgFire:
                characterSchema.DmgFire = value;
                break;
            case SnakeCasedCharacterProperties.DmgEarth:
                characterSchema.DmgEarth = value;
                break;
            case SnakeCasedCharacterProperties.DmgWater:
                characterSchema.DmgWater = value;
                break;
            case SnakeCasedCharacterProperties.DmgAir:
                characterSchema.DmgAir = value;
                break;
            case SnakeCasedCharacterProperties.CriticalStrike:
                characterSchema.CriticalStrike = value;
                break;
            case SnakeCasedCharacterProperties.Initiative:
                characterSchema.Initiative = value;
                break;
            case SnakeCasedCharacterProperties.Threat:
                characterSchema.Threat = value;
                break;
        }
    }

    public static string GetItemSlotContent(
        CharacterSchema characterSchema,
        string pascalCasedPropertyName
    )
    {
        string value = pascalCasedPropertyName switch
        {
            "WeaponSlot" => characterSchema.WeaponSlot,
            "RuneSlot" => characterSchema.RuneSlot,
            "ShieldSlot" => characterSchema.ShieldSlot,
            "HelmetSlot" => characterSchema.HelmetSlot,
            "BodyArmorSlot" => characterSchema.BodyArmorSlot,
            "LegArmorSlot" => characterSchema.LegArmorSlot,
            "BootsSlot" => characterSchema.BootsSlot,
            "Ring1Slot" => characterSchema.Ring1Slot,
            "Ring2Slot" => characterSchema.Ring2Slot,
            "AmuletSlot" => characterSchema.AmuletSlot,
            "Artifact1Slot" => characterSchema.Artifact1Slot,
            "Artifact2Slot" => characterSchema.Artifact2Slot,
            "Artifact3Slot" => characterSchema.Artifact3Slot,
            "Utility1Slot" => characterSchema.Utility1Slot,
            "Utility2Slot" => characterSchema.Utility2Slot,
            _ => "",
        };

        return value;
    }

    public static void SetItemSlot(
        CharacterSchema characterSchema,
        string pascalCasedPropertyName,
        string newItem
    )
    {
        switch (pascalCasedPropertyName)
        {
            case "WeaponSlot":
                characterSchema.WeaponSlot = newItem;
                break;
            case "RuneSlot":
                characterSchema.RuneSlot = newItem;
                break;
            case "ShieldSlot":
                characterSchema.ShieldSlot = newItem;
                break;
            case "HelmetSlot":
                characterSchema.HelmetSlot = newItem;
                break;
            case "BodyArmorSlot":
                characterSchema.BodyArmorSlot = newItem;
                break;
            case "LegArmorSlot":
                characterSchema.LegArmorSlot = newItem;
                break;
            case "BootsSlot":
                characterSchema.BootsSlot = newItem;
                break;
            case "Ring1Slot":
                characterSchema.Ring1Slot = newItem;
                break;
            case "Ring2Slot":
                characterSchema.Ring2Slot = newItem;
                break;
            case "AmuletSlot":
                characterSchema.AmuletSlot = newItem;
                break;
            case "Artifact1Slot":
                characterSchema.Artifact1Slot = newItem;
                break;
            case "Artifact2Slot":
                characterSchema.Artifact2Slot = newItem;
                break;
            case "Artifact3Slot":
                characterSchema.Artifact3Slot = newItem;
                break;
            case "Utility1Slot":
                characterSchema.Utility1Slot = newItem;
                break;
            case "Utility2Slot":
                characterSchema.Utility2Slot = newItem;
                break;
            default:
                throw new AppError(
                    $"Could not find slot {pascalCasedPropertyName} - could not set item slot"
                );
        }
    }
}

public record CharacterJobAndEquipmentSlot
{
    public required CharacterJob Job;
    public required EquipmentSlot Slot;
}

public record NextJobToFightResult
{
    public required CharacterJob? Job;
}

public record ItemWithMatchingEffect
{
    public required ItemSchema Item { get; init; }
    public required SimpleEffectSchema MatchingEffect { get; init; }
}
