using System.Collections.Immutable;
using Application.Artifacts.Schemas;
using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Character;
using Application.Errors;
using Application.Jobs;
using Application.Records;
using Applicaton.Services.FightSimulator;
using JoaArtifactsMMOClient.Application.Game;

namespace Application.Services;

public static class Items
{
    public static readonly List<string> EquipmentItemTypes =
    [
        "weapon",
        "shield",
        "helmet",
        "body_armor",
        "leg_armor",
        "boots",
        "ring",
        "amulet",
        "artifact",
        "rune",
        "bag",
        "utility",
    ];
    public static readonly List<string> RecycableItemTypes =
    [
        .. EquipmentItemTypes.Where(item => item != "utility" && item != "rune"),
    ];

    public const string TasksCoin = "tasks_coin";

    public const int CancelTaskPrice = 1;
    public const int GambleTasksCoinsPrice = 6;

    /**
      * The complexity of creating a wooden_staff, with edge cases of accidentally putting it on etc.,
      * means that we will just skip simming/crafting it.
    **/
    public static string[] ItemSimBlacklist = ["wooden_staff"];

    public static List<ItemSchema> CraftsInto(List<ItemSchema> items, ItemSchema ingredientItem)
    {
        List<ItemSchema> crafts = [];

        foreach (var item in items)
        {
            if (item.Craft is null)
            {
                continue;
            }

            DropSchema? ingredient = item.Craft.Items.FirstOrDefault(_item =>
                _item.Code == ingredientItem.Code
            );

            if (ingredient is not null)
            {
                crafts.Add(item);
            }
        }

        return crafts;
    }

    public static bool IsEquipment(string itemType)
    {
        return new[]
        {
            "consumable",
            "weapon",
            "helmet",
            "body_armor",
            "leg_armor",
            "ring",
            "amulet",
            "artifact",
            "rune",
            "bag",
            "utility",
        }.Contains(itemType);
    }

    public static bool CanUseItem(
        ItemSchema item,
        CharacterSchema playerSchema,
        GameState gameState
    )
    {
        if (item.Conditions is null)
        {
            return true;
        }

        foreach (var condition in item.Conditions)
        {
            int playerLevelOfSkill = 0;

            switch (condition.Code)
            {
                case "level":
                    playerLevelOfSkill = playerSchema.Level;
                    break;
                case "mining_level":
                    playerLevelOfSkill = playerSchema.MiningLevel;
                    break;
                case "alchemy_level":
                    playerLevelOfSkill = playerSchema.AlchemyLevel;
                    break;
                case "fishing_level":
                    playerLevelOfSkill = playerSchema.FishingLevel;
                    break;
                case "woodcutting_level":
                    playerLevelOfSkill = playerSchema.WoodcuttingLevel;
                    break;
                case "cooking_level":
                    playerLevelOfSkill = playerSchema.CookingLevel;
                    break;
            }

            if (
                condition.Operator == ItemConditionOperator.Gt
                && playerLevelOfSkill <= condition.Value
            )
            {
                return false;
            }

            if (
                condition.Operator == ItemConditionOperator.AchievementUnlocked
                && !gameState.Services.AchievementTracker.AccountAchievements.Exists(achievement =>
                    achievement.Code == condition.Code
                    && AchievementTracker.IsAchievementCompleted(achievement)
                )
            )
            {
                return false;
            }
        }

        return true;
    }

    public static string[] GetItemSlotsFromItemType(string itemType)
    {
        string[] itemSlots = [];

        switch (itemType)
        {
            case "weapon":
                itemSlots = ["WeaponSlot"];
                break;
            case "rune":
                itemSlots = ["RuneSlot"];
                break;
            case "shield":
                itemSlots = ["ShieldSlot"];
                break;
            case "helmet":
                itemSlots = ["HelmetSlot"];
                break;
            case "body_armor":
                itemSlots = ["BodyArmorSlot"];
                break;
            case "leg_armor":
                itemSlots = ["LegArmorSlot"];
                break;
            case "boots":
                itemSlots = ["BootsSlot"];
                break;
            case "ring":
                itemSlots = ["Ring1Slot", "Ring2Slot"];
                break;
            case "amulet":
                itemSlots = ["AmuletSlot"];
                break;
            case "artifact":
                itemSlots = ["Artifact1Slot", "Artifact2Slot", "Artifact3Slot"];
                break;
            case "utility":
                itemSlots = ["Utility1Slot"];
                break;
            case "bag":
                itemSlots = ["BagSlot"];
                break;
        }

        return itemSlots;
    }

    public static bool IsRestorePotion(ItemSchema item)
    {
        return item.Subtype == "potion"
            && item.Effects.Find(effect => effect.Code == "restore") is not null;
    }

    public static int GetEffect(ItemSchema item, string key)
    {
        return item.Effects.Find(effect => effect.Code == key)?.Value ?? 0;
    }

    public static List<DropSchema> GetFoodToCookFromInventoryList(
        PlayerCharacter character,
        GameState gameState,
        List<DropSchema> itemSource
    )
    {
        Dictionary<string, int> ingredientAmounts = new();
        Dictionary<string, ItemSchema> potentialFoodsToCookDict = new();

        foreach (var item in itemSource)
        {
            var foods = gameState.CraftingLookupDict.GetValueOrNull(item.Code);

            if (foods is not null)
            {
                ingredientAmounts.Add(item.Code, item.Quantity);

                foreach (var food in foods)
                {
                    if (
                        character.Schema.CookingLevel >= food.Level
                        && food.Subtype == "food"
                        && CanUseItem(food, character.Schema, gameState)
                        && (IsItemCookedMeat(food, gameState) || IsItemCookedFish(food, gameState))
                    )
                    {
                        if (!potentialFoodsToCookDict.ContainsKey(food.Code))
                        {
                            potentialFoodsToCookDict.Add(food.Code, food);
                        }
                    }
                }
            }
        }

        List<ItemSchema> potentialFoodsToCook = [];

        foreach (var food in potentialFoodsToCookDict)
        {
            potentialFoodsToCook.Add(food.Value);
        }

        Calculations.SortItemsBasedOnEffect(potentialFoodsToCook, "heal");

        List<DropSchema> foodsToCook = [];

        foreach (var food in potentialFoodsToCook)
        {
            bool hasAllIngredients = true;
            int? amountThatCanBeCooked = null;

            foreach (var ingredient in food.Craft!.Items)
            {
                int amountInInventory = ingredientAmounts.GetValueOrNull(ingredient.Code);

                // If we need more than we have, then we can just skip on to the next food
                if (amountInInventory < ingredient.Quantity)
                {
                    hasAllIngredients = false;
                    break;
                }

                // Integer division
                int amountThatCanBeCookedAccordingToThisIngredient =
                    amountInInventory / ingredient.Quantity;

                // The ingredient that we have the least of, is gonna be the lowest denominator, e.g if we have 10 eggs for a dish requiring 1 egg and 1 fish,
                // then if we have 5 fish then we can only make 5 of the dishes
                if (
                    amountThatCanBeCooked is null
                    || amountThatCanBeCooked > amountThatCanBeCookedAccordingToThisIngredient
                )
                {
                    amountThatCanBeCooked = amountThatCanBeCookedAccordingToThisIngredient;
                }
            }

            if (!hasAllIngredients)
            {
                continue; // We would rather fish if we don't have all items
            }

            List<InventorySlot> ingredientsToSubtract = [];

            if (hasAllIngredients && amountThatCanBeCooked is not null && amountThatCanBeCooked > 0) // always should be
            {
                foreach (var ingredient in food.Craft!.Items)
                {
                    ingredientsToSubtract.Add(
                        new InventorySlot
                        {
                            Code = ingredient.Code,
                            Quantity = amountThatCanBeCooked.Value * ingredient.Quantity,
                        }
                    );
                }

                foreach (var ingredient in ingredientsToSubtract)
                {
                    if (ingredientAmounts.ContainsKey(ingredient.Code))
                    {
                        ingredientAmounts[ingredient.Code] -= ingredient.Quantity;
                    }
                }

                foodsToCook.Add(
                    new DropSchema { Code = food.Code, Quantity = amountThatCanBeCooked.Value }
                );
            }
        }
        return foodsToCook;
    }

    public static (ResourceSchema Resource, int DropRate)? FindBestResourceToGatherItem(
        PlayerCharacter character,
        GameState gameState,
        string code,
        bool allowTraining
    )
    {
        var resources = gameState.Resources.FindAll(resource =>
        {
            bool hasDrop = resource.Drops.Exists(drop => drop.Code == code && drop.Rate > 0);

            if (!hasDrop)
            {
                return false;
            }

            var resourceIsFromEvent = gameState.Services.EventTracker.IsEntityFromEvent(
                resource.Code
            );

            if (
                resourceIsFromEvent
                && gameState.Services.EventTracker.WhereIsEntityActive(resource.Code) is null
            )
            {
                return false;
            }

            if (!GatherResourceItem.CanGatherResource(resource, character.Schema) && !allowTraining)
            {
                return false;
            }

            return true;
        });

        (ResourceSchema resource, int dropRate)? resourceWithDropRate = null;

        // The higher the drop rate, the lower the number. Drop rate of 1 means 100% chance, rate of 10 is 10% chance, rate of 100 is 1%

        foreach (var resource in resources)
        {
            var bestDrop = resource.Drops.Find(drop =>
            {
                if (resourceWithDropRate is null)
                {
                    return drop.Code == code && drop.Rate > 0;
                }

                var skillLevel = character.GetSkillLevel(Skills.GetSkillName(resource.Skill));

                bool betterDropRate =
                    drop.Code == code && drop.Rate < resourceWithDropRate.Value.dropRate;

                bool sameDropRateButHigherLevel =
                    drop.Rate == resourceWithDropRate.Value.dropRate
                    && resource.Level > resourceWithDropRate.Value.resource.Level
                    && skillLevel >= resource.Level;

                bool cannotGatherFromCurrentButCanFromThisOne =
                    resourceWithDropRate.Value.resource.Level > skillLevel
                    && resource.Level <= skillLevel;

                return betterDropRate
                    || sameDropRateButHigherLevel
                    || cannotGatherFromCurrentButCanFromThisOne;
            });

            if (bestDrop is not null)
            {
                resourceWithDropRate = (resource, bestDrop.Rate);
            }
        }

        return resourceWithDropRate;
    }

    public static bool ArePotionEffectsOverlapping(
        GameState gameState,
        string itemCodeA,
        string itemCodeB
    )
    {
        if (string.IsNullOrEmpty(itemCodeA) || string.IsNullOrEmpty(itemCodeB))
        {
            return false;
        }

        ItemSchema itemA = gameState.ItemsDict.GetValueOrNull(itemCodeA)!;
        ItemSchema itemB = gameState.ItemsDict.GetValueOrNull(itemCodeB)!;

        foreach (var effect in itemA.Effects)
        {
            if (itemB.Effects.Exists(otherEffect => otherEffect.Code == effect.Code))
            {
                return true;
            }
        }

        return false;
    }

    public static bool AreArtifactsOverlapping(string itemCode, CharacterSchema characterSchema)
    {
        return characterSchema.Artifact1Slot == itemCode
            || characterSchema.Artifact2Slot == itemCode
            || characterSchema.Artifact3Slot == itemCode;
    }

    public static async Task<BestFightItemsResult> GetBestFightItemsFromObtainableItems(
        PlayerCharacter character,
        GameState gameState,
        MonsterSchema monster,
        Dictionary<string, DropSchema> bankItemsDict
    )
    {
        // 100 quantity for potions, doesn't really matter
        var allItemCandidates = gameState
            .Items.Where(item => EquipmentItemTypes.Contains(item.Type))
            .ToList();

        List<ItemInInventory> itemsForSimming = await GetItemsThatCanBeSimmed(
            character,
            gameState,
            allItemCandidates,
            bankItemsDict
        );

        itemsForSimming = FightSim.GetItemsWorthSimming(itemsForSimming);

        Dictionary<string, EquipmentSlot> relevantItemsDict = [];

        var obtainablePotions = await character.PlayerActionService.GetObtainablePotions(
            character,
            gameState
        );

        itemsForSimming = [.. itemsForSimming.Union(obtainablePotions)];

        var result = FightSim
            .FindBestFightEquipment(character, gameState, monster, itemsForSimming)
            .SimResult;

        foreach (var item in result.ItemsToEquip)
        {
            if (!relevantItemsDict.ContainsKey(item.Code))
            {
                relevantItemsDict.Add(item.Code, item);
            }
            else
            {
                relevantItemsDict[item.Code].Quantity += item.Quantity;
            }
        }

        // We don't care if we win or not, we just want to get the best outcome
        return new BestFightItemsResult
        {
            Items =
            [
                .. relevantItemsDict
                    .Where(item => gameState.ItemsDict[item.Value.Code].Type != "utility")
                    .Select(item => item.Value),
            ],
            FightSimResult = result,
        };
    }

    public static async Task<List<ItemSchema>> GetBestTools(
        PlayerCharacter character,
        GameState gameState,
        List<InventorySlot>? allItemCandidates = null
    )
    {
        if (allItemCandidates is null)
        {
            allItemCandidates =
            [
                .. gameState
                    .Items.Where(item => item.Subtype == "tool")
                    .Select(item => new InventorySlot { Code = item.Code, Quantity = 1 }),
            ];
        }

        List<ItemSchema> relevantTools = [];

        Dictionary<string, ItemSchema> relevantToolsDict = [];

        List<string> skillNames =
        [
            .. Skills.AllSkills.SelectMany(skill =>
            {
                var craftingSkill = Skills.SkillToCraftingEffect(skill);
                var gatheringSkill = Skills.SkillToGatheringEffect(skill);

                List<string> result =
                [
                    craftingSkill.ToString().FromPascalToSnakeCase(),
                    gatheringSkill.ToString().FromPascalToSnakeCase(),
                ];

                return result;
            }),
        ];

        var bankData = (
            await gameState.Services.BankItemCache.GetBankItems(character)
        ).ToDictionary(item => item.Code);

        foreach (var item in allItemCandidates)
        {
            var matchingItem = gameState.ItemsDict[item.Code];

            if (!CanUseItem(matchingItem, character.Schema, gameState))
            {
                continue;
            }

            var bestEffect = matchingItem.Effects.FirstOrDefault(effect =>
                Skills.GatheringEffectToSkill(effect.Code) is not null
                || Skills.CraftingEffectToSkill(effect.Code) is not null
            );

            if (bestEffect is null)
            {
                continue;
            }

            var currentBestTool = relevantToolsDict.GetValueOrNull(bestEffect.Code);
            bool isInBank = bankData.GetValueOrNull(item.Code)?.Quantity > 0;

            if (
                (character.GetItemFromInventory(item.Code)?.Quantity ?? 0) == 0
                && !isInBank
                && !await character.PlayerActionService.CanObtainItem(matchingItem)
            )
            {
                continue;
            }

            if (
                !isInBank
                && matchingItem.Level > character.Schema.Level
                && matchingItem.Craft is not null
            )
            {
                // Essentially we don't watch to spend time crafting super high level items yet,
                // since it usually requires high level materials, and/or high level mob drops.
                // it's good enough to just use worse tools until then,
                // unless maybe a char has enough money to buy really good tools
                continue;
            }

            // The gathering effects have an effect expressed in negative numbers, e.g. 10% lower cooldown when mining will be -10,
            // so we want to find effects with a lower effect, e.g. -20 is better than -10
            if (
                currentBestTool is null
                || currentBestTool.Effects.Exists(effect => effect.Value > bestEffect.Value)
            )
            {
                relevantToolsDict.Remove(bestEffect.Code);
                relevantToolsDict.Add(bestEffect.Code, matchingItem);
            }
        }

        return [.. relevantToolsDict.Select(candidate => candidate.Value)];
    }

    public static CharacterJob GetObtainOrCraftForJob(
        PlayerCharacter character,
        GameState gameState,
        ItemSchema item,
        int amount,
        IImmutableList<string>? ignoreContentCodes = null
    )
    {
        var crafter = item.Craft?.Skill is not null
            ? GetCharacterForSkill(character, item.Craft.Skill, item.Craft.Level, gameState)
            : null;

        if (crafter is null || crafter.Name == character.Name)
        {
            return new ObtainItem(character, gameState, item.Code, amount, ignoreContentCodes);
        }

        var gatherMaterialsJob = new GatherMaterialsForItem(character, gameState, item.Code, amount)
        {
            Crafter = crafter,
        };

        return gatherMaterialsJob;
    }

    public static PlayerCharacter? GetCharacterForSkill(
        PlayerCharacter requestingCharacter,
        Skill skill,
        int skillLevel,
        GameState gameState
    )
    {
        var crafter = gameState
            .Characters.OrderBy(character => character.Name == requestingCharacter.Name ? -1 : 1)
            .FirstOrDefault(character =>
                character.Roles.Exists(role => role == skill)
            // && character.GetSkillLevel(skill) >= skillLevel
            );

        return crafter;
    }

    public static ItemSchema? GetBestItemIfUpgrade(ItemSchema a, ItemSchema b)
    {
        List<ItemSchema> items = [a, b];

        items.Sort((a, b) => a.Level - b.Level);

        var lowestLevelItem = items[0];
        var highestLevelItem = items[1];

        bool highLevelItemHasAllEffectsOfLowLevelItem = lowestLevelItem.Effects.All(lowEffect =>
            highestLevelItem.Effects.Exists(highEffect =>
                highEffect.Code == lowEffect.Code
                && Effects.IsFirstEffectBetter(highEffect, lowEffect)
            )
        );

        if (!highLevelItemHasAllEffectsOfLowLevelItem)
        {
            return null;
        }

        return highestLevelItem;
    }

    public static ItemSchema? GetBestToolIfUpgrade(ItemSchema a, ItemSchema b, string toolEffect)
    {
        List<ItemSchema> items = [a, b];

        items.Sort((a, b) => a.Level - b.Level);

        var lowestLevelItem = items[0];
        var highestLevelItem = items[1];

        var lowestLevelGatherEffect = lowestLevelItem.Effects.FirstOrDefault(effect =>
            effect.Code == toolEffect
        );

        var highestLevelGatherEffect = highestLevelItem.Effects.FirstOrDefault(effect =>
            effect.Code == toolEffect
        );

        // We need to ensure that both tools have the same effect, and the higher level item has a better effect.
        // Remember that "better effect" for tool is a lower value, since it's minus.
        if (
            lowestLevelGatherEffect is not null
            && highestLevelGatherEffect is not null
            && lowestLevelGatherEffect.Code == highestLevelGatherEffect.Code
            && Math.Abs(highestLevelGatherEffect.Value) > Math.Abs(lowestLevelGatherEffect.Value)
        )
        {
            return highestLevelItem;
        }

        return null;
    }

    public static async Task<List<ItemInInventory>> GetItemsThatCanBeSimmed(
        PlayerCharacter character,
        GameState gameState,
        List<ItemSchema> allItems,
        Dictionary<string, DropSchema> bankItems
    )
    {
        List<ItemInInventory> items = [];

        // var bankItems = await gameState.Services.BankItemCache.GetBankItems(character, true);

        // var bankItemDict = new Dictionary<string, DropSchema>();

        // foreach (var item in bankItems.Data)
        // {
        //     // Cloning for changing the quantity
        //     bankItemDict.Add(item.Code, item with { });
        // }

        foreach (var item in allItems)
        {
            var matchingItem = gameState.ItemsDict[item.Code];

            if (ItemSimBlacklist.Contains(matchingItem.Code))
            {
                continue;
            }

            if (matchingItem.Subtype == "tool")
            {
                continue;
            }

            if (!EquipmentItemTypes.Contains(matchingItem.Type))
            {
                continue;
            }

            if (!CanUseItem(matchingItem, character.Schema, gameState))
            {
                continue;
            }

            int amountInBank = bankItems.GetValueOrNull(item.Code)?.Quantity ?? 0;

            var itemOnCharacter = character.GetEquippedItemOrInInventory(matchingItem.Code);

            int amountEquippedOrInInventory = itemOnCharacter.Sum(item =>
                item.equipmentSlot.Quantity
            );

            int amountAvailable = amountInBank + amountEquippedOrInInventory;

            var matchingNpcItems = gameState.NpcItemsDict.GetValueOrNull(matchingItem.Code) ?? [];

            foreach (var matchingNpcItem in matchingNpcItems)
            {
                if (
                    matchingNpcItems is not null
                    && !gameState.AvailableNpcs.Exists(npc => npc.Code == matchingNpcItem.Npc)
                )
                {
                    continue;
                }

                if (amountAvailable == 0)
                {
                    if (matchingNpcItems is not null)
                    {
                        // For now, don't try to grind gold or anything for these items.
                        if (
                            matchingNpcItem.Currency == "gold"
                            && character.Schema.Gold < matchingNpcItem.BuyPrice
                        )
                        {
                            continue;
                        }

                        if (
                            gameState.Services.EventTracker.IsEntityFromEvent(matchingNpcItem.Npc)
                            && gameState.Services.EventTracker.WhereIsEntityActive(
                                matchingNpcItem.Npc
                            )
                                is null
                        )
                        {
                            continue;
                        }

                        // TODO: Should probably calculate how many you can get, but works for now (you can only have 1 rune)
                        amountAvailable = 1;
                    }
                    else if (matchingItem.Craft is null)
                    {
                        continue;
                    }

                    if (!await character.PlayerActionService.CanObtainItem(matchingItem))
                    {
                        continue;
                    }
                    else if (
                        gameState.Services.EventTracker.IsItemFromEventMonster(
                            matchingItem.Code,
                            true
                        )
                    )
                    {
                        continue;
                    }
                }
            }

            items.Add(new ItemInInventory { Item = matchingItem, Quantity = amountAvailable });
        }

        return items;
    }

    public static string GetBestUtilityEffect(
        PlayerCharacter character,
        GameState gameState,
        string entityCode
    )
    {
        int entityLevel;
        int characterLevel;

        var matchingMonster = gameState.AvailableMonstersDict.GetValueOrNull(entityCode);

        if (matchingMonster is not null)
        {
            entityLevel = matchingMonster.Level;
            characterLevel = character.Schema.Level;
        }
        else
        {
            var matchingResource = FindBestResourceToGatherItem(
                character,
                gameState,
                entityCode,
                false
            )?.Resource;

            if (matchingResource is null)
            {
                throw new AppError($"Could not find resource for code \"{entityCode}\"");
            }

            entityLevel = matchingResource.Level;
            characterLevel = character.GetSkillLevel(Skills.GetSkillName(matchingResource.Skill));
        }

        return PlayerActions.GetBestNonCombatEffectWithLevelDiff(characterLevel, entityLevel);
    }

    public static bool IsItemCookedFish(ItemSchema item, GameState gameState)
    {
        return item.Subtype == "food"
            && item.Craft is not null
            && item.Craft.Items.Count == 1
            && item.Craft.Items.Exists(item => gameState.ItemsDict[item.Code].Subtype == "fishing");
    }

    public static bool IsItemCookedMeat(ItemSchema item, GameState gameState)
    {
        return item.Subtype == "food"
            && item.Craft is not null
            && item.Craft.Items.Count == 1
            && item.Craft.Items.Exists(material =>
            {
                bool isFromMob = gameState.ItemsDict[material.Code].Subtype == "mob";

                if (!isFromMob)
                {
                    return false;
                }

                bool isOnlyUsedForFood =
                    gameState
                        .CraftingLookupDict.GetValueOrDefault(material.Code)
                        ?.All(otherRecipe => otherRecipe.Subtype == "food") ?? true;

                return isOnlyUsedForFood;
            });
    }

    public static bool IsItemCookedFishOrMeat(ItemSchema item, GameState gameState)
    {
        return IsItemCookedFish(item, gameState) || IsItemCookedMeat(item, gameState);
    }

    public static bool IsTeleportPotion(ItemSchema item)
    {
        // There are multiple kinds of recall potions
        return item.Type == "consumable"
            && item.Effects.Exists(effect => effect.Code == "teleport");
    }

    public static bool IsToolForSkillGathering(ItemSchema item, Skill skill)
    {
        return item.Subtype == "tool"
            && item.Effects.Exists(effect =>
            {
                var skillGatheringEffect = Skills.SkillToGatheringEffect(skill);

                var effectGatheringEffect = Skills.GatheringEffectToSkill(effect.Code);

                return skillGatheringEffect == effectGatheringEffect;
            });
    }

    public static bool IsItemFood(ItemSchema item)
    {
        return item.Type == "consumable" && item.Subtype == "food";
    }

    public static List<ItemInInventory> MergeItemEntries(List<ItemInInventory> items)
    {
        List<ItemInInventory> mergedItems =
        [
            .. items
                .GroupBy(item => item.Item.Code)
                .Select(itemGroup =>
                {
                    if (itemGroup.Count() == 1)
                    {
                        return itemGroup.ElementAt(0);
                    }

                    var addedItem = new ItemInInventory
                    {
                        Item = itemGroup.ElementAt(0).Item,
                        Quantity = itemGroup.Sum(item => item.Quantity),
                    };

                    return addedItem;
                }),
        ];

        return mergedItems;
    }

    public static List<DropSchema> MergeItemEntries(List<DropSchema> items)
    {
        List<DropSchema> mergedItems =
        [
            .. items
                .GroupBy(item => item.Code)
                .Select(itemGroup =>
                {
                    if (itemGroup.Count() == 1)
                    {
                        return itemGroup.ElementAt(0);
                    }

                    var addedItem = new DropSchema
                    {
                        Code = itemGroup.ElementAt(0).Code,
                        Quantity = itemGroup.Sum(item => item.Quantity),
                    };

                    return addedItem;
                }),
        ];

        return mergedItems;
    }

    public static List<ItemInInventory> DropSchemaListToItemInInventoryList(
        List<DropSchema> items,
        Dictionary<string, ItemSchema> allItems
    )
    {
        return items
            .Select(item =>
            {
                if (string.IsNullOrWhiteSpace(item.Code))
                {
                    return null;
                }

                var matchingItem = allItems.GetValueOrNull(item.Code);

                return matchingItem is null
                    ? null
                    : new ItemInInventory { Item = matchingItem, Quantity = item.Quantity };
            })
            .OfType<ItemInInventory>()
            .ToList();
    }

    public static bool DoesItemNeedEventMaterials(ItemSchema item, GameState gameState)
    {
        bool doesItemNeedEventDrops =
            item.Craft is not null
            && item.Craft.Items.Exists(material =>
            {
                var matchingMaterial = gameState.ItemsDict[material.Code];
                // return matchingMaterial.Subtype == "mob"
                if (matchingMaterial.Type == "resource")
                {
                    bool someDropsAreFromEventSources = gameState.Resources.Exists(resource =>
                        resource.Drops.Exists(drop => drop.Code == material.Code)
                        && gameState.Services.EventTracker.IsEntityFromEventThatIsUnavailable(
                            resource.Code
                        )
                    );

                    return someDropsAreFromEventSources;
                }

                return false;

                // && gameState.Services.EventService.IsEntityFromEvent(material.Code);
            });

        return doesItemNeedEventDrops;
    }

    // public static GetXpForCraftingItem(int skillLevel, int itemLevel)
    // {
    //     // XP = Round((XP_base + (item_level / player_level) × coefficient) × skill_multiplier × level_penalty × wisdom_bonus)
    // }
    //

    public static bool IsTool(ItemSchema item)
    {
        return GetFirstToolEffect(item) is not null;
    }

    public static SimpleEffectSchema? GetFirstToolEffect(ItemSchema item)
    {
        var toolEffect = item.Effects.FirstOrDefault(effect =>
        {
            return Skills.GatheringEffectToSkill(effect.Code) is not null
                || Skills.CraftingEffectToSkill(effect.Code) is not null;
        });

        return toolEffect;
    }

    public static bool CanCraftItem(ItemSchema item, PlayerCharacter character)
    {
        if (item.Craft is null)
        {
            return true;
        }

        int skillLevel = character.GetSkillLevel(item.Craft.Skill);

        return skillLevel >= item.Craft.Level;
    }

    public static bool IsSellable(GameState gameState, string itemCode)
    {
        var matchingNpcItems = gameState.NpcItemsDict.GetValueOrNull(itemCode) ?? [];

        return matchingNpcItems.Count > 0
            && matchingNpcItems.Exists(matchingNpcItem => matchingNpcItem.SellPrice is not null);
    }

    public static bool IsUsedAsCurrency(GameState gameState, ItemSchema item)
    {
        return item.Type == "currency"
            || gameState
                .NpcItemsDict.FirstOrDefault(npcItems =>
                    npcItems.Value.Exists(npcItem => npcItem.Currency == item.Code)
                )
                .Value
                is not null;
    }

    public static List<string> AddAllItemMaterialsToList(
        HashSet<string> itemsToLookup,
        Dictionary<string, ItemSchema> allItemsDict
    )
    {
        List<string> itemCodes = [];

        foreach (var item in itemsToLookup)
        {
            InnerAddAllItemMaterialsToList(itemCodes, allItemsDict, allItemsDict[item]);
        }

        return itemCodes;
    }

    static void InnerAddAllItemMaterialsToList(
        ICollection<string> itemCodes,
        Dictionary<string, ItemSchema> itemsDict,
        ItemSchema item
    )
    {
        itemCodes.Add(item.Code);

        if (item.Craft is not null)
        {
            foreach (var material in item.Craft.Items)
            {
                var matchingMaterial = itemsDict[material.Code];

                InnerAddAllItemMaterialsToList(itemCodes, itemsDict, matchingMaterial);
            }
        }
    }

    public static bool IsFoodItemWithinPreferedLevelRange(int characterLevel, ItemSchema item)
    {
        return item.Subtype == "food"
            && characterLevel >= item.Level
            && characterLevel - item.Level <= PlayerCharacter.PREFERED_FOOD_LEVEL_DIFFERENCE;
    }
}

public record BestFightItemsResult
{
    public required List<EquipmentSlot> Items { get; set; } = [];

    public required FightSimResult FightSimResult { get; set; }
}
