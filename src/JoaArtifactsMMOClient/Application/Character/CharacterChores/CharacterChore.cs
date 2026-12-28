namespace Application.Jobs.Chores;

public record CharacterChore
{
    public required CharacterChoreKind Kind { get; set; }

    public required ChorePriority Priority { get; set; } = ChorePriority.High;

    public required DateTime StartedAt { get; set; }
    public required DateTime? CompletedAt { get; set; }
}

public enum ChorePriority
{
    High = 2,
    Medium = 1,
    Low = 0,
}

public enum CharacterChoreKind
{
    RecycleUnusedItems,
    DeleteUnusedItems,
    SellUnusedItems,
    RestockFood,
    RestockTasksCoins,
    RestockTasksCoinsOnlyFight,
    RestockPotions,
    RestockResources,
    GambleTasksCoins,
    ObtainCuratedItems,
}
