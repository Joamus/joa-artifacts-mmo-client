using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Application.Artifacts.Schemas;
using Application.ArtifactsApi.Schemas;
using Application.ArtifactsApi.Schemas.Requests;
using Application.ArtifactsApi.Schemas.Responses;
using Application.Errors;
using Application.Jobs;
using Application.Jobs.Chores;
using Application.Jobs.Orchestrators;
using Application.Records;
using Application.Services;
using Application.Services.ApiServices;
using Infrastructure;
using Microsoft.OpenApi.Extensions;
using OneOf;
using OneOf.Types;

namespace Application.Character;

public class PlayerCharacter
{
    [JsonIgnore]
    const int MAX_AMOUNT_OF_SAME_JOB_IN_CACHE_SINCE_RELOAD = 100;

    [JsonIgnore]
    const int CLEAN_UP_WISH_LIST_MINUTE_INTERVAL = 90;

    [JsonIgnore]
    Dictionary<string, int> JobStatsCache = [];

    [JsonIgnore]
    public static readonly int MIN_AMOUNT_OF_FOOD_TO_KEEP = 20;

    [JsonIgnore]
    public static readonly int MAX_LEVEL = 50;

    [JsonIgnore]
    public static readonly int MAX_INVENTORY_SLOTS = 20;

    [JsonIgnore]
    public static readonly int PREFERED_FOOD_LEVEL_DIFFERENCE = 5;

    // If on cooldown, but not expected, just wait 5 seconds
    public CharacterSchema Schema { get; set; }

    public string Name { get; set; } = "";

    public CooldownSchema? Cooldown { get; private set; } = null;

    [JsonInclude]
    private Dictionary<string, ItemReservation> itemWishlist { get; set; } = [];

    public CharacterConfig CharacterConfig { get; private set; }

    public List<Skill> Roles { get; init; } = [];

    public List<CharacterChore> Chores { get; init; } = [];

    // Poor man's semaphor - make something sturdier
    public bool Busy { get; set; } = false;

    [JsonIgnore]
    private const string MediaType = "application/json";
    public List<CharacterJob> Jobs { get; private set; } = [];

    public List<CharacterJob> BackupJobs { get; private set; } = [];

    public List<CharacterJob> IdleJobs { get; private set; } = [];

    public CharacterJob? CurrentJob { get; private set; }

    private readonly FifoSemaphore CurrentFightBossLock = new(1, 1);
    public readonly FifoSemaphore JobLock = new(1, 1);

    // public readonly FifoSemaphore ActionLock = new(1, 1);
    public FightBossOrchestrator? CurrentJobOrchestrator { get; set; }

    [JsonIgnore]
    private readonly GameState GameState;

    [JsonIgnore]
    private readonly ApiRequester ApiRequester;

    [JsonIgnore]
    public PlayerActionService PlayerActionService { get; init; }

    [JsonIgnore]
    public ILogger Logger { get; init; }

    [JsonIgnore]
    public CharacterSeasonalOfferingsSchema OfferingData { get; set; }

    public bool Idle
    {
        get { return CurrentJob is null && Busy == false && Suspended == false; }
    }

    public bool Suspended { get; private set; }

    public void Suspend(bool interrupt = true)
    {
        if (CurrentJob is not null && interrupt)
        {
            CurrentJob.Interrupt();
        }

        Suspended = true;
    }

    public void Unsuspend()
    {
        Suspended = false;
    }

    public PlayerCharacter(
        CharacterSchema characterSchema,
        GameState gameState,
        ApiRequester apiRequester,
        CharacterConfig characterConfig,
        CharacterSeasonalOfferingsSchema offerings
    )
    {
        Schema = characterSchema;
        Name = Schema.Name;
        GameState = gameState;
        ApiRequester = apiRequester;
        Logger = AppLogger.loggerFactory.CreateLogger<PlayerCharacter>();

        // Default roles that all chars have
        List<Skill> roles =
        [
            Skill.Cooking,
            Skill.Alchemy,
            Skill.Mining,
            Skill.Woodcutting,
            Skill.Fishing,
        ];

        List<CharacterChore> chores = [];

        if (characterConfig is not null)
        {
            foreach (var role in characterConfig.Roles)
            {
                var skill = SkillService.GetSkillFromName(role);
                if (skill is not null && !roles.Exists(role => role == skill))
                {
                    roles.Add((Skill)skill);
                }
            }

            foreach (var chore in characterConfig.Chores)
            {
                chores.Add(chore);
            }
        }

        CharacterConfig = characterConfig!;
        Roles = roles;
        Chores = chores;
        OfferingData = offerings;

        PlayerActionService = new PlayerActionService(
            AppLogger.loggerFactory.CreateLogger<PlayerActionService>(),
            GameState,
            this
        );
    }

    public async Task<bool> JoinBossFightJob(FightBossOrchestrator fightBossJob)
    {
        bool wasRecruited = false;

        try
        {
            await CurrentFightBossLock.WaitAsync();

            if (CurrentJobOrchestrator is null || CurrentJobOrchestrator.Id == fightBossJob.Id)
            {
                CurrentJobOrchestrator = fightBossJob;
                wasRecruited = true;

                CurrentJob?.Interrupt();
            }
        }
        finally
        {
            CurrentFightBossLock.Release();
        }

        return wasRecruited;
    }

    public async Task LeaveBossFightJob()
    {
        try
        {
            await CurrentFightBossLock.WaitAsync();

            if (CurrentJobOrchestrator is not null)
            {
                Jobs =
                [
                    .. Jobs.Where(job => !job.IsJobChildOfCollabJobId(CurrentJobOrchestrator.Id)),
                ];
            }

            CurrentJob = null;

            CurrentJobOrchestrator?.Disband($"Current job failed for {Name}", false);
        }
        finally
        {
            CurrentFightBossLock.Release();
        }
    }

    public void AddToWishlist(string code, int amount)
    {
        var existingReservations = itemWishlist.GetValueOrNull(code);

        var reservation = new ItemReservation
        {
            Item = new DropSchema { Code = code, Quantity = amount },
            CharacterName = Schema.Name,
            CreatedAt = DateTime.UtcNow,
        };

        if (existingReservations is null)
        {
            itemWishlist[code] = reservation;
        }
        else
        {
            itemWishlist[code].Item.Quantity += amount;
        }
    }

    public void RemoveFromWishlist(string code, int amount)
    {
        var existingReservations = itemWishlist.GetValueOrNull(code);

        if (existingReservations is not null)
        {
            itemWishlist[code].Item.Quantity -= amount;

            if (itemWishlist[code].Item.Quantity <= 0)
            {
                itemWishlist.Remove(code);
            }
        }
    }

    public PlayerCharacter Clone()
    {
        return new PlayerCharacter(
            Schema with
            { },
            GameState,
            ApiRequester,
            CharacterConfig,
            OfferingData
        );
    }

    public bool ExistsInWishlist(string itemCode)
    {
        return itemWishlist.ContainsKey(itemCode);
    }

    public void CleanupOldWishlistItems()
    {
        List<string> keysToRemove = [];

        foreach (var item in itemWishlist)
        {
            if (
                item.Value.CreatedAt
                <= DateTime.UtcNow.AddMinutes(-CLEAN_UP_WISH_LIST_MINUTE_INTERVAL)
            )
            {
                Logger.LogInformation(
                    $"{GetType().Name}: [{Schema.Name}] Removing wish list item for {item.Value.Item.Code} x {item.Value.Item.Quantity}"
                );
                keysToRemove.Add(item.Key);
            }
        }

        foreach (var key in keysToRemove)
        {
            itemWishlist.Remove(key);
        }
    }

    public async Task QueueJob(CharacterJob job, bool highestPriority = false)
    {
        Busy = true;

        try
        {
            if (highestPriority)
            {
                Jobs.Insert(0, job);
            }
            else
            {
                Jobs.Add(job);
            }

            if (job.onJobQueuedHook is not null)
            {
                await job.onJobQueuedHook.Invoke();
            }
        }
        finally
        {
            Busy = false;
        }
    }

    public void AddIdleJob(CharacterJob job)
    {
        Busy = true;
        IdleJobs.Add(job);
        Busy = false;
    }

    public async Task QueueJobsBefore<T>(Guid jobId, List<T> jobs)
        where T : CharacterJob
    {
        Busy = true;
        // Handle if the job to insert before is the current job - move it back into the list.
        var indexOf = Jobs.FindIndex(job => job.Id.Equals(jobId));

        if (indexOf == -1)
        {
            if (CurrentJob is not null && CurrentJob.Id.Equals(jobId))
            {
                Jobs.Insert(0, CurrentJob);
                indexOf = 0;
                CurrentJob = null;
            }
            else
            {
                foreach (var job in jobs)
                {
                    await QueueJob(job);
                }
                Busy = false;
                return;
            }
        }

        var insertAtIndex = indexOf;

        if (insertAtIndex > 0)
        {
            insertAtIndex = insertAtIndex - 1;
        }

        Jobs.InsertRange(insertAtIndex, jobs);
        Busy = false;
    }

    public async Task QueueJobsAfter<T>(Guid jobId, List<T> jobs)
        where T : CharacterJob
    {
        Busy = true;
        var indexOf = Jobs.FindIndex(job => job.Id.Equals(jobId));

        if (indexOf == -1 || indexOf == Jobs.Count() - 1)
        {
            if (CurrentJob is not null && CurrentJob.Id.Equals(jobId))
            {
                indexOf = 0;
            }
            else
            {
                foreach (var job in jobs)
                {
                    await QueueJob(job);
                }
                Busy = false;
                return;
            }
        }

        var insertAtIndex = indexOf;

        if (insertAtIndex > 0)
        {
            insertAtIndex = insertAtIndex + 1;
        }

        Jobs.InsertRange(insertAtIndex, jobs);
        Busy = false;
    }

    public void DeleteJob(Guid id)
    {
        Busy = true;
        Jobs = [.. Jobs.Where(job => !job.Id.Equals(id))];
        IdleJobs = [.. IdleJobs.Where(job => !job.Id.Equals(id))];

        if (CurrentJob is not null && CurrentJob.Id.Equals(id))
        {
            CurrentJob.Interrupt();
            CurrentJob = null;
        }
        Busy = false;
    }

    public void ClearJobs()
    {
        Busy = true;
        Jobs = [];

        CurrentJob?.Interrupt();
        CurrentJob = null;
        Busy = false;
    }

    public void ClearIdleJobs()
    {
        Busy = true;
        IdleJobs = [];
        if (
            CurrentJob is not null
            && IdleJobs.Find(job => job.Id.Equals(CurrentJob.Id)) is not null
        )
        {
            CurrentJob.Interrupt();
            CurrentJob = null;
        }
        Busy = false;
    }

    public async Task<OneOf<AppError, None>> RunJob()
    {
        Busy = true;
        if (Suspended || CurrentJob is not null)
        {
            Busy = false;
            return new None();
        }

        Logger.LogInformation($"{GetType().Name}: [{Schema.Name}] run job start");

        CharacterJob? nextJob = null;

        if (Jobs.Count > 0)
        {
            // nextJob = Jobs[0];
            var eligibleNextJob = FindNextJobFromQueue();

            if (eligibleNextJob is not null)
            {
                nextJob = eligibleNextJob.Value.Job;
                Jobs.RemoveAt(eligibleNextJob.Value.Index);
            }
        }
        else if (IdleJobs.Count > 0)
        {
            int randomIndex = new Random().Next(0, IdleJobs.Count);

            CharacterJob randomJob = IdleJobs.ElementAtOrDefault(randomIndex)!;
            var clonedIdleJob = randomJob.Clone();

            // This is mess, but we want the job to have a reference to this character,
            // and not a clone. It's only the rest of the job we want to clone, in case the job
            // saves state on it, that should be reset. A better solution could be found :D
            // clonedIdleJob.Character = this;
            // clonedIdleJob.gameState = GameState;

            Logger.LogInformation(
                $"{GetType().Name}: [{Schema.Name}] picked random job index {randomIndex} of {IdleJobs.Count - 1}"
            );
            nextJob = clonedIdleJob;
        }

        CurrentJob = nextJob;

        if (CurrentJob is not null)
        {
            Logger.LogInformation(
                $"{GetType().Name}: [{Schema.Name}] running job {CurrentJob.JobName}"
            );
            OneOf<AppError, None>? result = null;
            bool failed = false;

            try
            {
                // If the job was suspended before, we set it to "New" now, because it shouldn't be suspend anymore.
                // In the future, we might invent a JobStatus.Resumed state or something, if we want to keep track of if a job was continued.
                CurrentJob.Status = JobStatus.New;

                AddJobToJobCache(CurrentJob);

                if (HasScheduledJobTooManyTimes(CurrentJob))
                {
                    Logger.LogError(
                        $"{GetType().Name}: [{Schema.Name}] job cancelled - job type {CurrentJob?.GetType()} - scheduled the same kind of job too many times"
                    );
                    failed = true;
                }
                else
                {
                    result = await CurrentJob.StartJobAsync();

                    switch (result.Value.Value)
                    {
                        case AppError appError:
                            Logger.LogError(
                                $"{GetType().Name}: [{Schema.Name}] job failed - job type {CurrentJob?.GetType()} - {appError?.Message}"
                            );
                            failed = true;

                            break;
                        case None:
                            break;
                    }
                }
            }
            catch (Exception e)
            {
                Logger.LogError(
                    $"{GetType().Name}: [{Schema.Name}] job failed - job type {CurrentJob.GetType()} - threw exception: {e.Message} - stack {e.StackTrace} - source: {e.Source}"
                );
                failed = true;
            }

            if (failed)
            {
                if (CurrentJob?.onAfterFailHook is not null)
                {
                    await CurrentJob.onAfterFailHook.Invoke();
                }

                // Just reset all jobs - it's more fail safe
                await ResetAfterJobFail();
            }

            if (result is not null)
            {
                Logger.LogInformation($"{GetType().Name}: [{Schema.Name}] run job completed");
            }

            AfterRunJobClear();
            return result ?? new None();
        }

        if (Jobs.Count > 100)
        {
            Logger.LogWarning(
                $"{GetType().Name}: [{Schema.Name}] - detected job loop - reset all jobs."
            );
            Jobs = [];
            AfterRunJobClear();
        }

        Busy = false;

        return new None();
    }

    public (CharacterJob Job, int Index)? FindNextJobFromQueue()
    {
        if (CurrentJobOrchestrator is not null)
        {
            var index = Jobs.FindIndex(job =>
                job.IsJobChildOfCollabJobId(CurrentJobOrchestrator.Id)
            );

            if (index != -1)
            {
                return (Job: Jobs[index], Index: index);
            }

            return null;
        }

        if (Jobs.Count > 0)
        {
            int index = 0;

            return (Job: Jobs[index], Index: index);
        }

        return null;
    }

    public async Task ResetAfterJobFail()
    {
        Jobs = [];

        Busy = false;
        await LeaveBossFightJob();

        // If position is wrong or anything gets out of whack, this is the safe bet.
        await ReloadCharacterSchema();
    }

    void AfterRunJobClear()
    {
        Busy = false;
        CurrentJob = null;
    }

    public void ClearJobStats()
    {
        JobStatsCache = [];
    }

    void AddJobToJobCache(CharacterJob job)
    {
        string key = GetJobKeyName(job);

        if (!JobStatsCache.TryAdd(key, 1))
        {
            JobStatsCache[key] += 1;
        }
    }

    static string GetJobKeyName(CharacterJob job)
    {
        return $"{job.JobName}_${job.Code}";
    }

    bool HasScheduledJobTooManyTimes(CharacterJob job)
    {
        return JobStatsCache.GetValueOrNull(GetJobKeyName(job))
            >= MAX_AMOUNT_OF_SAME_JOB_IN_CACHE_SINCE_RELOAD;
    }

    public async Task WaitForCooldown()
    {
        if (Cooldown is not null)
        {
            var now = DateTime.UtcNow;

            int waitingTime = (int)Math.Ceiling((Cooldown.Expiration - now).TotalSeconds);

            if (waitingTime > 0)
            {
                await Task.Delay(waitingTime * 1000);
            }
        }
    }

    public async Task Move(int x, int y)
    {
        try
        {
            if (Schema.X == x && Schema.Y == y)
            {
                return;
            }

            await PreTaskHandler();

            var _body = JsonSerializer.Serialize(new { x, y });
            StringContent body = new StringContent(_body, Encoding.UTF8, MediaType);

            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/move", body);

            if (((int)response.StatusCode) == 490)
            {
                Schema.X = x;
                Schema.Y = y;
                return;
            }

            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;

            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task Transition()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/transition",
                null
            );

            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;

            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task ReloadCharacterSchema()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var result = await GameState.Services.AccountRequester.GetCharacter(Schema.Name);

            if (result?.Data is not null)
            {
                Schema = result.Data;

                CooldownSchema cooldownSchema = new()
                {
                    Expiration = result.Data.CooldownExpiration,
                };

                await PostTaskHandler(cooldownSchema, result.Data);
            }
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    // Make proper error handling with response codes etc.

    public async Task<OneOf<AppError, FightResponse>> Fight(
        List<PlayerCharacter>? otherParticipants = null
    )
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var _body = JsonSerializer.Serialize(
                new FightBody
                {
                    participants = otherParticipants
                        ?.Select(participant => participant.Name)
                        .ToList(),
                }
            );

            StringContent body = new(_body, Encoding.UTF8, MediaType);

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/fight",
                otherParticipants is not null ? body : null
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<FightResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;

            foreach (var character in result.Data.Characters)
            {
                var matchingGameStateCharacter = GameState.Characters.Find(_character =>
                    _character.Schema.Name == character.Name
                );

                await matchingGameStateCharacter!.PostTaskHandler(result.Data.Cooldown, character);
            }

            return result;
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task Rest()
    {
        try
        {
            // await ActionLock.WaitAsync();
            if (Schema.Hp == Schema.MaxHp)
            {
                return;
            }

            await PreTaskHandler();

            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/rest", null);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task<OneOf<AppError, GatherResponse>> Gather()
    {
        HttpResponseMessage? response;
        GatherResponse? result;
        string? content;

        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/gathering", null);

            content = await response.Content.ReadAsStringAsync();
            result = JsonSerializer.Deserialize<GatherResponse>(
                content,
                ApiRequester.getJsonOptions()
            );
        }
        finally
        {
            // ActionLock.Release();
        }

        if ((int)response.StatusCode == (int)ResponseCode.InventoryFull)
        {
            // We still want to throw below, so we reset the job queue
            // This isn't pretty, but might help catch some issues
            var currentContentCode = GameState.MapsDict[Schema.MapId].Interactions.Content!.Code;

            await PlayerActionService.DepositAllItems();

            var navigationResult = await NavigateTo(currentContentCode);

            if (navigationResult.IsT0)
            {
                return navigationResult.AsT0;
            }

            return await Gather();
        }

        if (result?.Data is not null)
        {
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
            return result;
        }
        else
        {
            return new AppError($"Error occured while gathering content: {content}");
        }
    }

    public async Task Craft(string itemCode, int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { code = itemCode, quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/crafting", body);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;

            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task DepositBankGold(int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/bank/deposit/gold",
                body
            );

            GameState.Services.BankItemCache.shouldRequestAgain = true;
            GameState.Services.BankItemCache.shouldRequestDetailsAgain = true;

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task WithdrawBankGold(int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/bank/withdraw/gold",
                body
            );

            var content = await response.Content.ReadAsStringAsync();

            GameState.Services.BankItemCache.shouldRequestAgain = true;
            GameState.Services.BankItemCache.shouldRequestDetailsAgain = true;

            var result = JsonSerializer.Deserialize<BankGoldTransactionResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task ClaimPendingItem(string id)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/claim_item/{id}",
                null
            );

            var content = await response.Content.ReadAsStringAsync();

            GameState.Services.BankItemCache.shouldRequestAgain = true;
            GameState.ShouldUpdatePendingItems = true;

            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task DepositBankItem(List<WithdrawOrDepositItemRequest> depositItems)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();
            string _body = JsonSerializer.Serialize(depositItems);

            Logger.LogDebug($"{GetType().Name}: Depositting items to bank - payload: {_body}");

            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/bank/deposit/item",
                body
            );

            GameState.Services.BankItemCache.shouldRequestAgain = true;

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task<OneOf<AppError, None>> WithdrawBankItem(
        List<WithdrawOrDepositItemRequest> withdrawItems
    )
    {
        HttpResponseMessage? response;
        GenericCharacterResponse? result;

        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(withdrawItems);
            Logger.LogDebug($"{GetType().Name}: Withdrawing items from bank -  payload: {_body}");
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/bank/withdraw/item",
                body
            );

            GameState.Services.BankItemCache.shouldRequestAgain = true;

            var content = await response.Content.ReadAsStringAsync();
            result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            );
        }
        finally
        {
            // ActionLock.Release();
        }

        if ((int)response.StatusCode == (int)ResponseCode.InventoryFull)
        {
            // We still want to throw below, so we reset the job queue
            // This isn't pretty, but might help catch some issues
            await PlayerActionService.DepositAllItems();
            return await WithdrawBankItem(withdrawItems);
        }

        if (result is null)
        {
            return new AppError($"Error occured while trying to withdraw item");
        }
        else
        {
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
            return new None();
        }
    }

    public async Task UseItem(string itemCode, int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { code = itemCode, quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/use", body);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    /**
     * For a "smarter" way to equip items, e.g. don't have to tell in which slot.
    */
    public async Task SmartItemEquip(string itemCode, int quantity = 1)
    {
        await PlayerActionService.SmartItemEquip(itemCode, quantity);
    }

    public async Task EquipItem(EquipRequest request)
    {
        List<EquipRequest> equipRequests = [request];

        await EquipItems(equipRequests);
    }

    public async Task EquipItems(List<EquipRequest> request, bool isRetry = false)
    {
        HttpResponseMessage? response;
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(
                request
                    .Select(item => new
                    {
                        code = item.Code,
                        slot = item.Slot,
                        quantity = item.Quantity,
                    })
                    .ToList()
            );

            StringContent body = new(_body, Encoding.UTF8, "application/json");
            response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/equip", body);

            /**
            ** Usually cannot equip because of trying to equip new potions, and old potions are then swapped,
            ** and that takes up too much inventory space. It can also be because of e.g. obsidian gear,
            ** which lowers the total amount of available inventory space.
            */
        }
        finally
        {
            // ActionLock.Release();
        }

        if ((int)response.StatusCode == (int)ResponseCode.InventoryFull)
        {
            // We still want to throw below, so we reset the job queue
            // This isn't pretty, but might help catch some issues
            // await PlayerActionService.DepositAllItems();

            var potionsToEquip = request
                .Where(itemRequest =>
                {
                    var matchingItem = GameState.ItemsDict[itemRequest.Code];

                    return matchingItem.Type == "utility";
                })
                .ToList();

            if (potionsToEquip.Count > 0)
            {
                List<(string SlotName, string ItemCode, int Amount)> slots =
                [
                    (SlotName: "utility1", Schema.Utility1Slot, Schema.Utility1SlotQuantity),
                    (SlotName: "utility2", Schema.Utility2Slot, Schema.Utility2SlotQuantity),
                ];

                foreach (var (SlotName, ItemCode, Amount) in slots)
                {
                    if (Amount > 0)
                    {
                        var matchingSlotToEquip = potionsToEquip.FirstOrDefault(potion =>
                            potion.Slot == SlotName
                        );

                        if (matchingSlotToEquip is not null)
                        {
                            var navigationResult = await NavigateTo(ContentCode.Bank);

                            if (navigationResult.IsT0)
                            {
                                throw navigationResult.AsT0;
                            }

                            var potionsWeAreTryingToEquip = new WithdrawOrDepositItemRequest
                            {
                                Code = matchingSlotToEquip.Code,
                                Quantity = matchingSlotToEquip.Quantity,
                            };

                            // // Deposit the potions we are trying to equip
                            // The potions should have been deposited
                            await DepositBankItem([potionsWeAreTryingToEquip]);

                            // Unequip existing potion
                            await UnequipItem(
                                new UnequipRequest { Slot = SlotName, Quantity = Amount }
                            );

                            // Deposit existing potion
                            await DepositBankItem(
                                [
                                    new WithdrawOrDepositItemRequest
                                    {
                                        Code = ItemCode,
                                        Quantity = Amount,
                                    },
                                ]
                            );

                            // Withdraw the potions we were trying to equip, and then equip them
                            await WithdrawBankItem([potionsWeAreTryingToEquip]);

                            await EquipItem(
                                new EquipRequest
                                {
                                    Code = potionsWeAreTryingToEquip.Code,
                                    Quantity = potionsWeAreTryingToEquip.Quantity,
                                    Slot = SlotName,
                                }
                            );

                            request =
                            [
                                .. request.Where(itemRequest => itemRequest.Slot != SlotName),
                            ];
                        }
                    }
                }

                if (request.Count > 0)
                {
                    await EquipItems(request);
                }
                return;
            }
            else
            {
                // We are probably trying to equip Obsidian gear, or gear that lowers inventory space.

                List<WithdrawOrDepositItemRequest> itemsToDeposit = [];

                foreach (var item in Schema.Inventory)
                {
                    if (string.IsNullOrWhiteSpace(item.Code))
                    {
                        continue;
                    }

                    if (!request.Exists(itemRequest => itemRequest.Code == item.Code))
                    {
                        itemsToDeposit.Add(
                            new WithdrawOrDepositItemRequest
                            {
                                Code = item.Code,
                                Quantity = item.Quantity,
                            }
                        );
                    }
                }

                if (itemsToDeposit.Count > 0)
                {
                    await DepositBankItem(itemsToDeposit);

                    await EquipItems(request);
                    return;
                }
                else
                {
                    throw new AppError(
                        $"Something is wrong when equipping items for {Name} - there are no potions to remove first, but also no other items to deposit"
                    );
                }
            }
        }

        if ((int)response.StatusCode == 483)
        {
            await Rest();

            await EquipItems(request);
            return;
        }

        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
            content,
            ApiRequester.getJsonOptions()
        )!;
        await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
    }

    public async Task UnequipItem(UnequipRequest request)
    {
        List<UnequipRequest> unequipRequests = [request];

        await UnequipItems(unequipRequests);
    }

    public async Task UnequipItems(List<UnequipRequest> request)
    {
        HttpResponseMessage? response;

        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(
                request.Select(item => new { slot = item.Slot, quantity = item.Quantity }).ToList()
            );

            StringContent body = new(_body, Encoding.UTF8, "application/json");
            response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/unequip", body);
        }
        finally
        {
            // ActionLock.Release();
        }

        // Cannot unequip item because of HP difference - just needs to rest first (could eat food, but this is an edgecase anyway)
        if ((int)response.StatusCode == 483)
        {
            await Rest();

            await UnequipItems(request);
            return;
        }

        var content = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
            content,
            ApiRequester.getJsonOptions()
        )!;
        await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
    }

    public async Task<RecycleResponse> Recycle(string itemCode, int quantity, bool enhanced)
    {
        try
        {
            await PreTaskHandler();

            Logger.LogInformation(
                "{GetType().Name}: [{Schema.Name}] Recycling {itemCode} x {quantity} - enhanced: {enhanced}",
                GetType().Name,
                Schema.Name,
                itemCode,
                quantity,
                enhanced
            );

            string _body = JsonSerializer.Serialize(
                new
                {
                    code = itemCode,
                    quantity,
                    enhanced,
                }
            );
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/recycling",
                body
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<RecycleResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);

            return result;
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task TaskNew()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/task/new", null);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task TaskTrade(string itemCode, int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { code = itemCode, quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/task/trade",
                body
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task<TasksExchangeResponse> TaskExchange()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/task/exchange",
                null
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<TasksExchangeResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);

            return result;
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task TaskComplete()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/task/complete",
                null
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task TaskCancel()
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{Schema.Name}/action/task/cancel",
                null
            );

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task NpcBuyItem(string itemCode, int quantity)
    {
        HttpResponseMessage? response;
        int spillOverQuantity = 0;

        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            spillOverQuantity = quantity > 100 ? quantity - 100 : 0;

            int remainingQuantity = quantity - spillOverQuantity;

            string _body = JsonSerializer.Serialize(
                new { code = itemCode, quantity = remainingQuantity }
            );
            StringContent body = new(_body, Encoding.UTF8, "application/json");

            response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/npc/buy", body);
        }
        finally
        {
            // ActionLock.Release();
        }

        if ((int)response.StatusCode == (int)ResponseCode.InventoryFull)
        {
            // We still want to throw below, so we reset the job queue
            // This isn't pretty, but might help catch some issues

            var currentMapCode = GameState.MapsDict[Schema.MapId].Interactions.Content!.Code;
            await PlayerActionService.DepositAllItems();
            var navigationResult = await NavigateTo(currentMapCode);

            if (navigationResult.IsT0)
            {
                throw navigationResult.AsT0;
            }

            await NpcBuyItem(itemCode, quantity);
        }
        else
        {
            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);

            if (spillOverQuantity > 0)
            {
                await NpcBuyItem(itemCode, spillOverQuantity);
            }
        }
    }

    public async Task NpcSellItem(string itemCode, int quantity)
    {
        int originalQuantity = quantity;
        int quantityToSell = Math.Min(quantity, 100);

        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(
                new { code = itemCode, quantity = quantityToSell }
            );
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");

            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/npc/sell", body);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);

            if (originalQuantity > quantityToSell)
            {
                await NpcSellItem(itemCode, originalQuantity - quantityToSell);
            }
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task DeleteItem(string itemCode, int quantity)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            string _body = JsonSerializer.Serialize(new { code = itemCode, quantity });
            StringContent body = new StringContent(_body, Encoding.UTF8, "application/json");
            var response = await ApiRequester.PostAsync($"/my/{Schema.Name}/action/delete", body);

            var content = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task BuyBankExpansion(string characterName)
    {
        try
        {
            // await ActionLock.WaitAsync();
            await PreTaskHandler();

            var response = await ApiRequester.PostAsync(
                $"/my/{characterName}/action/bank/buy_expansion",
                null
            );

            GameState.Services.BankItemCache.shouldRequestDetailsAgain = true;

            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<GenericCharacterResponse>(
                content,
                ApiRequester.getJsonOptions()
            )!;
            await PostTaskHandler(result.Data.Cooldown, result.Data.Character);
        }
        finally
        {
            // ActionLock.Release();
        }
    }

    public async Task PreTaskHandler()
    {
        await WaitForCooldown();
    }

    public async Task PostTaskHandler(CooldownSchema cooldown, CharacterSchema character)
    {
        Cooldown = cooldown;
        Schema = character;
    }

    public async Task<OneOf<AppError, NavigateToResult>> NavigateTo(string code)
    {
        return await PlayerActionService.NavigationService.NavigateTo(code);
    }

    public InventorySlot? GetItemFromInventory(string code)
    {
        return Schema.Inventory.FirstOrDefault(item => item.Code == code);
    }

    public List<ItemInInventory> GetItemsFromInventoryWithType(string type)
    {
        List<ItemInInventory> items = [];

        foreach (var item in Schema.Inventory)
        {
            if (string.IsNullOrEmpty(item.Code))
            {
                continue;
            }
            var matchingItem = GameState.Items.FirstOrDefault(_item => _item.Code == item.Code);

            // If item is null, then it has been deleted from the game or something
            if (matchingItem is not null && matchingItem.Type == type)
            {
                items.Add(new ItemInInventory { Item = matchingItem, Quantity = item.Quantity });
            }
        }

        return items;
    }

    public List<ItemInInventory> GetItemsFromInventoryWithSubtype(string subtype)
    {
        List<ItemInInventory> items = [];

        foreach (var item in Schema.Inventory)
        {
            if (string.IsNullOrEmpty(item.Code))
            {
                continue;
            }
            var matchingItem = GameState.Items.FirstOrDefault(_item => _item.Code == item.Code);

            // If item is null, then it has been deleted from the game or something
            if (matchingItem is not null && matchingItem.Subtype == subtype)
            {
                items.Add(new ItemInInventory { Item = matchingItem, Quantity = item.Quantity });
            }
        }

        return items;
    }

    public List<EquipmentSlot> GetAllEquipmentSlots()
    {
        List<EquipmentSlot> itemSlots =
        [
            new EquipmentSlot
            {
                Code = Schema.WeaponSlot,
                Slot = "weapon",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.RuneSlot,
                Slot = "rune",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.ShieldSlot,
                Slot = "shield",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.HelmetSlot,
                Slot = "helmet",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.BodyArmorSlot,
                Slot = "body_armor",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.LegArmorSlot,
                Slot = "leg_armor",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.BootsSlot,
                Slot = "boots",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Ring1Slot,
                Slot = "ring1",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Ring2Slot,
                Slot = "ring2",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.AmuletSlot,
                Slot = "amulet",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Artifact1Slot,
                Slot = "artifact1",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Artifact2Slot,
                Slot = "artifact2",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Artifact3Slot,
                Slot = "artifact3",
                Quantity = 1,
            },
            new EquipmentSlot
            {
                Code = Schema.Utility1Slot,
                Slot = "utility1",
                Quantity = Schema.Utility1SlotQuantity,
            },
            new EquipmentSlot
            {
                Code = Schema.Utility2Slot,
                Slot = "utility2",
                Quantity = Schema.Utility2SlotQuantity,
            },
            new EquipmentSlot
            {
                Code = Schema.BagSlot,
                Slot = "bag",
                Quantity = 1,
            },
        ];

        return itemSlots;
    }

    public int GetSkillLevel(Skill skill)
    {
        return skill switch
        {
            Skill.Alchemy => Schema.AlchemyLevel,
            Skill.Cooking => Schema.CookingLevel,
            Skill.Weaponcrafting => Schema.WeaponcraftingLevel,
            Skill.Gearcrafting => Schema.GearcraftingLevel,
            Skill.Jewelrycrafting => Schema.JewelrycraftingLevel,
            Skill.Fishing => Schema.FishingLevel,
            Skill.Mining => Schema.MiningLevel,
            Skill.Woodcutting => Schema.WoodcuttingLevel,
            _ => throw new AppError(
                $"Could not find skill level for skill {skill.GetDisplayName()}"
            ),
        };
    }

    public List<EquipmentSlot> GetEquippedItem(string itemCode)
    {
        List<EquipmentSlot> itemSlots = [];

        foreach (var slot in GetAllEquipmentSlots())
        {
            if (slot.Code == itemCode)
            {
                itemSlots.Add(slot);
            }
        }

        return itemSlots;
    }

    public List<(EquipmentSlot equipmentSlot, bool isEquipped)> GetEquippedItemOrInInventory(
        string itemCode
    )
    {
        List<(EquipmentSlot equipmentSlot, bool isEquipped)> allItems = [];

        var equippedItems = GetEquippedItem(itemCode);

        foreach (var item in equippedItems)
        {
            allItems.Add((item, true));
        }

        var itemInInventory = GetItemFromInventory(itemCode);

        if (itemInInventory is not null)
        {
            allItems.Add(
                (
                    new EquipmentSlot
                    {
                        Code = itemInInventory.Code,
                        Quantity = itemInInventory.Quantity,
                        Slot = "",
                    },
                    false
                )
            );
        }

        return allItems;
    }

    public int GetInventorySpaceUsed()
    {
        int inventorySpaceUsed = 0;
        foreach (var item in Schema.Inventory)
        {
            if (string.IsNullOrEmpty(item.Code))
            {
                continue;
            }
            inventorySpaceUsed += item.Quantity;
        }

        return inventorySpaceUsed;
    }

    public int GetAvailableInventorySpace()
    {
        int inventorySpaceUsed = GetInventorySpaceUsed();

        return Schema.InventoryMaxItems - inventorySpaceUsed;
    }

    public EquipmentSlot GetEquipmentSlot(string slot)
    {
        var prop = Schema.GetType().GetProperty(slot);
        if (prop is null || prop.PropertyType != typeof(string))
        {
            throw new AppError($"Invalid slot {slot}");
        }

        string? value = (string?)prop.GetValue(Schema);

        if (value is null)
        {
            throw new AppError($"Invalid value in slot {slot} - {value}");
        }
        else if (value == "")
        {
            return new EquipmentSlot
            {
                Slot = slot,
                Code = "",
                Quantity = 0,
            };
        }

        var itemSlot = new EquipmentSlot
        {
            Slot = slot,
            Code = value,
            Quantity = 1,
        };

        if (slot == PlayerItemSlot.Utility1Slot)
        {
            itemSlot.Quantity = Schema.Utility1SlotQuantity;
        }
        else if (slot == PlayerItemSlot.Utility2Slot)
        {
            itemSlot.Quantity = Schema.Utility2SlotQuantity;
        }

        return itemSlot;
    }

    public int GetSkillLevel(string skill)
    {
        var prop = Schema.GetType().GetProperty((skill + "_level").FromSnakeToPascalCase());

        var value = (int)prop!.GetValue(Schema)!;

        return value;
    }

    public int GetAvailableInventorySlots()
    {
        return Schema.Inventory.Count((item) => string.IsNullOrWhiteSpace(item.Code));
    }

    public async Task<int> GetAllowedWithdrawAmount()
    {
        var totalBudget = await GameState.Services.BankItemCache.GetTotalBudgetInBank();

        if (totalBudget == 0)
        {
            return 0;
        }

        /**
        ** As long as we can afford the next bank expansion, we can spend whatever gold we want.
        ** We could potentially make this more advanced, e.g. if we have 60% of the gold needed for the next expansion,
        ** then our characters can spend everything above that.
        */
        return totalBudget / GameState.Characters.Count;
    }

    public async Task<int> GetAllowedBudget()
    {
        var allowedWithdrawAmount = await GetAllowedWithdrawAmount();

        int totalAllowedBudget = Math.Max(allowedWithdrawAmount - Schema.Gold, 0);

        return totalAllowedBudget;
    }

    public async Task AcceptOffering(string id)
    {
        var response = await GameState.Services.AccountRequester.AcceptCharacterSeasonalOffering(
            Name,
            id
        );

        await PostTaskHandler(response.Data.Cooldown, response.Data.Character);

        var newOfferings = await GameState.Services.AccountRequester.GetCharacterSeasonalOfferings(
            Name
        );

        OfferingData = newOfferings.Data;
    }

    public async Task CompleteOffering(string id)
    {
        var response = await GameState.Services.AccountRequester.CompleteCharacterSeasonalOffering(
            Name,
            id
        );

        await PostTaskHandler(response.Data.Cooldown, response.Data.Character);

        var newOfferings = await GameState.Services.AccountRequester.GetCharacterSeasonalOfferings(
            Name
        );

        OfferingData = newOfferings.Data;
    }

    public List<ItemSchema> GetItemsFromInventory()
    {
        return
        [
            .. Schema
                .Inventory.Select(item =>
                {
                    if (string.IsNullOrWhiteSpace(item.Code))
                    {
                        return null;
                    }

                    return GameState.ItemsDict[item.Code];
                })
                .OfType<ItemSchema>(),
        ];
    }
}

public record FightBody
{
    public List<string>? participants { get; init; }
}
