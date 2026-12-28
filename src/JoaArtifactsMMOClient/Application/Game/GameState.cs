using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Application;
using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Character;
using Application.Dtos;
using Application.Errors;
using Application.Services;
using Application.Services.ApiServices;
using Infrastructure;
using JoaArtifactsMMOClient.Infrastructure;

namespace JoaArtifactsMMOClient.Application.Game;

public class GameState
{
    DateTime cacheReload = DateTime.UtcNow;
    public DateTime PendingItemClaimEvaluation { get; set; } = DateTime.UtcNow;

    ILogger logger { get; init; }

    public List<PlayerCharacter> Characters { get; set; } = [];
    public List<PlayerAI> CharacterAIs { get; private set; } = [];
    public List<ItemSchema> Items { get; set; } = [];
    List<PendingItemSchema> PendingItems { get; set; } = [];

    public bool ShouldUpdatePendingItems { get; set; } = false;

    public List<TasksFullSchema> Tasks { get; set; } = [];
    public List<DropRateSchema> TasksRewards { get; set; } = [];

    public Dictionary<string, ItemSchema> ItemsDict { get; set; } = [];

    public Dictionary<string, ItemSchema> UtilityItemsDict { get; set; } = [];
    public Dictionary<string, ItemSchema> TaskItemsDict { get; set; } = [];

    public Dictionary<string, List<ItemSchema>> CraftingLookupDict { get; set; } = [];
    public Dictionary<
        string,
        List<(ResourceSchema Resource, DropRateSchema Drop)>
    > DropItemsDict { get; set; } = [];

    public List<NpcItemSchema> NpcItems { get; set; } = [];
    public Dictionary<string, List<NpcItemSchema>> NpcItemsDict { get; set; } = [];

    public List<MapSchema> Maps { get; set; } = [];

    public Dictionary<int, MapSchema> MapsDict { get; set; } = [];
    public List<ResourceSchema> Resources { get; set; } = [];
    public List<NpcSchema> Npcs { get; set; } = [];
    public List<NpcSchema> AvailableNpcs { get; set; } = [];
    public List<MonsterSchema> Monsters { get; set; } = [];
    public Dictionary<string, MonsterSchema> MonstersDict { get; set; } = [];
    public List<MonsterSchema> AvailableMonsters { get; set; } = [];
    public Dictionary<string, MonsterSchema> AvailableMonstersDict { get; set; } = [];
    public List<DailySeasonalOfferingSchema> DailyOfferings { get; set; } = [];

    public GameStateServices Services { get; set; }

    [SetsRequiredMembers]
    public GameState(AccountRequester accountRequester, ApiRequester apiRequester)
    {
        Services = new()
        {
            AccountRequester = accountRequester,
            ApiRequester = apiRequester,
            BankItemCache = new BankItemCache(accountRequester),

            EventTracker = new EventTracker(
                AppLogger.loggerFactory.CreateLogger<EventTracker>(),
                accountRequester,
                this
            ),
            ChoreService = new CharacterChoreService(),

            AchievementTracker = new AchievementTracker(
                AppLogger.loggerFactory.CreateLogger<AchievementTracker>(),
                accountRequester
            ),

            RaidTracker = new RaidTracker(
                AppLogger.loggerFactory.CreateLogger<RaidTracker>(),
                accountRequester,
                this
            ),
            AchievementHunter = new AchievementHunter(
                AppLogger.loggerFactory.CreateLogger<AchievementHunter>(),
                this
            ),
            SeasonalOfferingPlanner = new SeasonalOfferingPlanner(
                AppLogger.loggerFactory.CreateLogger<SeasonalOfferingPlanner>(),
                this
            ),
        };
        logger = AppLogger.loggerFactory.CreateLogger<GameState>();
    }

    public async Task LoadAll(List<CharacterConfig> characterConfigs)
    {
        cacheReload = DateTime.UtcNow;

        await LoadMaps();
        await LoadItems();
        await LoadNpcs();
        await LoadNpcItems();
        await LoadResources();
        await LoadMonsters();
        await LoadCharacters(characterConfigs);
        // bool raidsChanged = await Services.RaidService.LoadRaids(false);
        bool raidsChanged = await Services.RaidTracker.LoadRaids(true);
        await LoadPendingItems();
        await Services.AchievementTracker.LoadAchievements();
        await Services.AchievementTracker.LoadAccountAchievements();
        await LoadTasksList();
        await LoadTasksRewards();
        await Services.BankItemCache.GetBankItems(null);
        await Services.EventTracker.LoadEvents();
        await Services.EventTracker.LoadActiveEvents(true, raidsChanged);
    }

    public bool ShouldReload()
    {
        DateTime now = DateTime.UtcNow;
        double secondsDiff = (now - cacheReload).TotalSeconds;
        return secondsDiff > 60 * 5;
    }

    public bool ShouldClaimPendingItems()
    {
        DateTime now = DateTime.UtcNow;
        double secondsDiff = (now - PendingItemClaimEvaluation).TotalSeconds;
        return secondsDiff > 60 * 5;
    }

    public async Task ReloadAll()
    {
        // Don't load characters, they are probably being mutated, so the data might be out of date when they are updated
        cacheReload = DateTime.UtcNow;

        // Just reload achievements for now, for things that are limited by achievements
        Services.AchievementHunter.FlushAchievementsAssignedCache();
        await Services.AchievementTracker.LoadAccountAchievements();
        await LoadMaps();
        bool raidsChanged = await Services.RaidTracker.LoadRaids(false);
        AvailableMonsters = GetAvailableMonsters(Monsters);
        AvailableMonstersDict = Monsters.ToDictionary(monster => monster.Code);
        AvailableNpcs = GetAvailableNpcs(Npcs);
        ShouldUpdatePendingItems = true;

        await Services.EventTracker.LoadActiveEvents(false, raidsChanged);
        await ReloadCharacterData();
        Services.ApiRequester.ResetErrorRequestCounter();
        // Loading these for when events update
    }

    public async Task LoadCharacters(List<CharacterConfig> characterConfigs)
    {
        // Bind the "Characters" section to a list of CharacterConfig
        logger.LogInformation("Loading characters...");
        var result = await Services.AccountRequester.GetCharacters();

        List<PlayerCharacter> characters = [];
        List<PlayerAI> characterAIs = [];

        foreach (var characterSchema in result.Data)
        {
            var matchingConfig =
                characterConfigs.FirstOrDefault(config => config.Name == characterSchema.Name)
                ?? throw new AppError(
                    $"Could not find character config for ${characterSchema.Name}"
                );

            var offerings = await Services.AccountRequester.GetCharacterSeasonalOfferings(
                characterSchema.Name
            );

            var character = new PlayerCharacter(
                characterSchema,
                this,
                Services.ApiRequester,
                matchingConfig,
                offerings.Data
            );
            characters.Add(character);
            characterAIs.Add(new PlayerAI(character, this, matchingConfig?.AI ?? true));
        }

        Characters = characters;
        CharacterAIs = characterAIs;
        logger.LogInformation("Loading characters - DONE;");
    }

    public async Task ReloadCharacterData()
    {
        // Bind the "Characters" section to a list of CharacterConfig
        logger.LogInformation("Reloading character data...");

        foreach (var character in Characters)
        {
            await LoadAndUpdateOffering(character);
        }

        logger.LogInformation("Reloading character data - DONE;");
    }

    public async Task LoadAndUpdateOffering(PlayerCharacter character)
    {
        var offerings = await Services.AccountRequester.GetCharacterSeasonalOfferings(
            character.Name
        );

        character.OfferingData = offerings.Data;
    }

    public async Task LoadItems()
    {
        logger.LogInformation("Loading items...");
        bool doneLoading = false;
        List<ItemSchema> items = [];
        Dictionary<string, ItemSchema> itemsDict = new();
        Dictionary<string, ItemSchema> utilityItemsDict = new();
        Dictionary<string, ItemSchema> taskItemsDict = new();
        Dictionary<string, List<ItemSchema>> craftingLookupDict = new();

        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetItems(pageNumber);

            foreach (var item in result.Data)
            {
                items.Add(item);
                itemsDict.Add(item.Code, item);

                if (item.Type == "utility")
                {
                    utilityItemsDict.Add(item.Code, item);
                }
                else if (item.Subtype == "task")
                {
                    taskItemsDict.Add(item.Code, item);
                }

                if (item.Craft is not null)
                {
                    foreach (var ingredient in item.Craft.Items)
                    {
                        if (
                            !craftingLookupDict.TryGetValue(
                                ingredient.Code,
                                out List<ItemSchema>? value
                            )
                        )
                        {
                            value = [];
                            craftingLookupDict.Add(ingredient.Code, value);
                        }

                        value.Add(item);
                    }
                }
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }
        Items = items;
        ItemsDict = itemsDict;
        UtilityItemsDict = utilityItemsDict;
        TaskItemsDict = taskItemsDict;
        CraftingLookupDict = craftingLookupDict;

        logger.LogInformation("Loading items - DONE;");
    }

    public async Task LoadNpcItems()
    {
        logger.LogInformation("Loading NPC items...");
        bool doneLoading = false;
        List<NpcItemSchema> items = [];
        Dictionary<string, List<NpcItemSchema>> itemsDict = new();

        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetNpcItems(pageNumber);

            foreach (var item in result.Data)
            {
                items.Add(item);

                var existingNpcItem = itemsDict.GetValueOrNull(item.Code) ?? [];

                itemsDict[item.Code] = [.. existingNpcItem, item];
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }
        NpcItems = items;
        NpcItemsDict = itemsDict;

        logger.LogInformation("Loading NPC items - DONE;");
    }

    public async Task LoadTasksList()
    {
        logger.LogInformation("Loading tasks list...");
        List<TasksFullSchema> tasks = [];

        var result = await Services.AccountRequester.GetTasks();

        foreach (var task in result)
        {
            tasks.Add(task);
        }

        Tasks = tasks;

        logger.LogInformation("Loading tasks list - DONE;");
    }

    public async Task LoadTasksRewards()
    {
        logger.LogInformation("Loading tasks rewards...");
        List<DropRateSchema> rewards = [];

        var result = await Services.AccountRequester.GetTasksRewards();

        foreach (var reward in result)
        {
            rewards.Add(reward);
        }

        TasksRewards = rewards;

        logger.LogInformation("Loading tasks rewards - DONE;");
    }

    public async Task LoadMaps()
    {
        logger.LogInformation("Loading maps...");
        bool doneLoading = false;
        List<MapSchema> maps = [];
        Dictionary<int, MapSchema> mapsDict = [];
        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetMaps(pageNumber);

            foreach (var map in result.Data)
            {
                maps.Add(map);
                mapsDict.Add(map.MapId, map);
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }
        Maps = maps;
        MapsDict = mapsDict;
        logger.LogInformation("Loading maps - DONE;");
    }

    public async Task LoadResources()
    {
        logger.LogInformation("Loading resources...");
        bool doneLoading = false;
        List<ResourceSchema> resources = [];
        int pageNumber = 1;

        Dictionary<string, List<(ResourceSchema Resource, DropRateSchema Drop)>> dropItemsDict = [];

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetResources(pageNumber);

            foreach (var resource in result.Data)
            {
                resources.Add(resource);

                foreach (var drop in resource.Drops)
                {
                    if (!dropItemsDict.ContainsKey(drop.Code))
                    {
                        dropItemsDict.Add(drop.Code, []);
                    }

                    dropItemsDict[drop.Code].Add((resource, drop));
                }
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }

        Resources = resources;
        DropItemsDict = dropItemsDict;
        logger.LogInformation("Loading resources - DONE;");
    }

    public async Task LoadNpcs()
    {
        logger.LogInformation("Loading NPCs...");
        bool doneLoading = false;
        List<NpcSchema> npcs = [];
        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetNpcs(pageNumber);

            foreach (var npc in result.Data)
            {
                npcs.Add(npc);
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }

        Npcs = npcs;
        AvailableNpcs = GetAvailableNpcs(npcs);
        logger.LogInformation("Loading NPCs - DONE;");
    }

    private List<NpcSchema> GetAvailableNpcs(List<NpcSchema> npcs)
    {
        return
        [
            .. npcs.Where(npc =>
                Maps.Exists(map =>
                    map.Interactions.Content?.Code == npc.Code
                // && !NavigationService.UnavailableIslands.Contains(map.Name)
                )
            ),
        ];
    }

    private List<MonsterSchema> GetAvailableMonsters(List<MonsterSchema> monsters)
    {
        return
        [
            .. monsters.Where(monster =>
            {
                if (monster.Type == MonsterType.RaidBoss)
                {
                    // figure out if the boss still has more HP left, and is currently active
                    var raid = Services.RaidTracker.RaidsMonsterDict.GetValueOrNull(monster.Code);

                    return raid is not null && RaidTracker.RaidIsActive(raid);
                }

                bool isOnMap = Maps.Exists(map => map.Interactions.Content?.Code == monster.Code);

                return isOnMap;
            }),
        ];
    }

    public async Task LoadMonsters()
    {
        logger.LogInformation("Loading monsters...");
        bool doneLoading = false;
        List<MonsterSchema> monsters = [];
        Dictionary<string, MonsterSchema> monstersDict = [];
        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetMonsters(pageNumber);

            foreach (var monster in result.Data)
            {
                monster.MaxHp = monster.Hp;
                monsters.Add(monster);
                monstersDict.Add(monster.Code, monster);
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }

        Monsters = monsters;
        MonstersDict = monstersDict;
        AvailableMonsters = GetAvailableMonsters(monsters);
        AvailableMonstersDict = AvailableMonsters.ToDictionary(monster => monster.Code);
        logger.LogInformation("Loading monsters - DONE;");
    }

    async Task LoadPendingItems()
    {
        logger.LogInformation("Loading pending items...");
        bool doneLoading = false;
        List<PendingItemSchema> pendingItems = [];
        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetPendingItems(pageNumber);

            foreach (var pendingItem in result.Data)
            {
                pendingItems.Add(pendingItem);
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }

        PendingItems = pendingItems;
        logger.LogInformation("Loading pending items - DONE;");
    }

    public async Task<ReadOnlyCollection<PendingItemSchema>> GetPendingItems()
    {
        if (ShouldUpdatePendingItems)
        {
            await LoadPendingItems();
        }

        return PendingItems.AsReadOnly();
    }

    public async Task LoadSeasonalOfferings()
    {
        logger.LogInformation("Loading daily seasonal offerings...");
        bool doneLoading = false;
        List<DailySeasonalOfferingSchema> dailySeasonalOfferings = [];
        int pageNumber = 1;

        while (!doneLoading)
        {
            var result = await Services.AccountRequester.GetDailySeasonalOfferings(pageNumber);

            foreach (var offering in result.Data)
            {
                dailySeasonalOfferings.Add(offering);
            }

            if (result.Data.Count == 0)
            {
                doneLoading = true;
            }

            pageNumber++;
        }

        DailyOfferings = dailySeasonalOfferings;
        logger.LogInformation("Loading daily seasonal offerings - DONE;");
    }

    public async Task<int> GetAmountOfItemFromAll(string itemCode)
    {
        // For optimization
        static int SumFn((EquipmentSlot equipmentSlot, bool IsEquipped) input)
        {
            return input.equipmentSlot.Quantity;
        }

        int amountOnCharacters = Characters.Sum(character =>
        {
            var equippedOrInventoryItem = character.GetEquippedItemOrInInventory(itemCode);

            return equippedOrInventoryItem.Sum(SumFn);
        });

        var bankResponse = await Services.BankItemCache.GetBankItems(Characters.First(), false);

        int amountInBank = bankResponse.Sum(bankItem =>
            bankItem.Code == itemCode ? bankItem.Quantity : 0
        );

        return amountOnCharacters + amountInBank;
    }

    public LevelRange GetCharacterLevelRange()
    {
        List<int> characterLevels =
        [
            .. Characters.Select((character) => character.Schema.Level).OrderBy((level) => level),
        ];

        return new LevelRange
        {
            Lowest = characterLevels.First(),
            Highest = characterLevels.Last(),
        };
    }

    public Dictionary<string, NpcSchema> GetActiveNpcs()
    {
        Dictionary<string, NpcSchema> npcs = Npcs.Where(npc =>
            {
                var npcEvent = Services.EventTracker.EventEntitiesDict.GetValueOrNull(npc.Code);

                if (
                    npcEvent is not null
                    && Services.EventTracker.WhereIsEntityActive(npcEvent.Code) is null
                )
                {
                    return false;
                }

                return true;
            })
            .ToDictionary(npc => npc.Code);

        return npcs;
    }
}

public record GameStateServices
{
    public required AccountRequester AccountRequester { get; init; }
    public required ApiRequester ApiRequester { get; init; }

    public required BankItemCache BankItemCache { get; set; }
    public required EventTracker EventTracker { get; set; }
    public required CharacterChoreService ChoreService { get; set; }
    public required AchievementTracker AchievementTracker { get; set; }
    public required RaidTracker RaidTracker { get; set; }
    public required AchievementHunter AchievementHunter { get; set; }
    public required SeasonalOfferingPlanner SeasonalOfferingPlanner { get; set; }
}
