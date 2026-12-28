using Application.ArtifactsApi.Schemas;
using Applicaton.Services.FightSimulator;

namespace Application.Services;

public static class Effects
{
    public const double PERCENTAGE_PRE_EFFECT_SHOULD_INFLUENCE = 0.85;
    public static readonly List<string> preFightEffects =
    [
        Effect.BoostHp,
        Effect.BoostDmgAir,
        Effect.BoostDmgEarth,
        Effect.BoostDmgFire,
        Effect.BoostDmgWater,
        Effect.BoostResAir,
        Effect.BoostResEarth,
        Effect.BoostResFire,
        Effect.BoostResWater,
    ];
    public static readonly List<string> nonCombatEffects =
    [
        Effect.Wisdom,
        Effect.Prospecting,
        Effect.WeaponcraftingCrafting,
        Effect.GearcraftingCrafting,
        Effect.JewelrycraftingCrafting,
        Effect.CookingCrafting,
        Effect.WoodcuttingCrafting,
        Effect.MiningCrafting,
        Effect.AlchemyCrafting,
        Effect.FishingCrafting,
        Effect.WeaponcraftingGathering,
        Effect.GearcraftingGathering,
        Effect.JewelrycraftingGathering,
        Effect.CookingGathering,
        Effect.WoodcuttingGathering,
        Effect.MiningGathering,
        Effect.AlchemyGathering,
        Effect.FishingGathering,
    ];

    public static void ApplyEffect(FightEntity entity, SimpleEffectSchema effect)
    {
        switch (effect.Code)
        {
            case Effect.BoostHp:
                entity.Hp += effect.Value;

                // For now this is should work, monsters don't have Max Hp
                var entityAsPlayer = (CharacterSchema)entity;

                entityAsPlayer.MaxHp += effect.Value;
                break;
            case Effect.BoostDmgAir:
            case Effect.BoostDmgEarth:
            case Effect.BoostDmgFire:
            case Effect.BoostDmgWater:
                ApplyBoostDmg(entity, effect);
                break;
            case Effect.BoostResAir:
            case Effect.BoostResEarth:
            case Effect.BoostResFire:
            case Effect.BoostResWater:
                ApplyResDmg(entity, effect);
                break;
        }
    }

    public static void ApplyBoostDmg(FightEntity entity, SimpleEffectSchema effect)
    {
        if (effect.Code == Effect.BoostDmgAir)
        {
            entity.DmgAir += effect.Value;
        }
        else if (effect.Code == Effect.BoostDmgEarth)
        {
            entity.DmgEarth += effect.Value;
        }
        else if (effect.Code == Effect.BoostDmgFire)
        {
            entity.DmgFire += effect.Value;
        }
        else if (effect.Code == Effect.BoostDmgWater)
        {
            entity.DmgWater += effect.Value;
        }
    }

    public static void ApplyResDmg(FightEntity entity, SimpleEffectSchema effect)
    {
        if (effect.Code == Effect.BoostResAir)
        {
            entity.ResAir += effect.Value;
        }
        else if (effect.Code == Effect.BoostResEarth)
        {
            entity.ResEarth += effect.Value;
        }
        else if (effect.Code == Effect.BoostResFire)
        {
            entity.ResFire += effect.Value;
        }
        else if (effect.Code == Effect.BoostResWater)
        {
            entity.ResWater += effect.Value;
        }
    }

    /** This method is for prefight effects, because we'll always use them if we have them equipped */
    public static List<string> GetPotionEffectsToSkip(
        CharacterSchema characterSchema,
        MonsterSchema monsterSchema
    )
    {
        List<string> effectsToSkip = [];

        // Boost
        if (characterSchema.AttackAir == 0)
        {
            effectsToSkip.Add(Effect.BoostDmgAir);
        }
        if (characterSchema.AttackEarth == 0)
        {
            effectsToSkip.Add(Effect.BoostDmgEarth);
        }
        if (characterSchema.AttackFire == 0)
        {
            effectsToSkip.Add(Effect.BoostDmgFire);
        }
        if (characterSchema.AttackWater == 0)
        {
            effectsToSkip.Add(Effect.BoostDmgWater);
        }

        // Res
        if (monsterSchema.AttackAir == 0)
        {
            effectsToSkip.Add(Effect.BoostResAir);
        }
        if (monsterSchema.AttackEarth == 0)
        {
            effectsToSkip.Add(Effect.BoostResEarth);
        }
        if (monsterSchema.AttackFire == 0)
        {
            effectsToSkip.Add(Effect.BoostResFire);
        }
        if (monsterSchema.AttackWater == 0)
        {
            effectsToSkip.Add(Effect.BoostResWater);
        }

        if (!monsterSchema.Effects.Exists(effect => effect.Code == Effect.Poison))
        {
            effectsToSkip.Add(Effect.Antipoison);
        }

        if (monsterSchema.Type != MonsterType.Boss && monsterSchema.Type != MonsterType.RaidBoss)
        {
            effectsToSkip.Add(Effect.SplashRestore);
        }

        return effectsToSkip;
    }

    public static bool IsPreFightPotion(ItemSchema item)
    {
        return item.Effects.Exists(effect => preFightEffects.Contains(effect.Code));
    }

    public static bool SimpleIsPreFightPotionWorthUsing(FightSimResult fightSimWithoutPotions)
    {
        // Pretty rough heuristic, but it will help to avoid gathering dmg boost potions to fight low level monsters
        // Update: Our reasoning now is just that we only use potions, if it helps us win a fight
        return !fightSimWithoutPotions.Outcome.ShouldFight;
        // && fightSimWithoutPotions.Outcome.TotalTurns
        //     > ObtainSuitablePotions.AMOUNT_OF_TURNS_TO_NOT_USE_PREFIGHT_POTS;
    }

    public static SimpleEffectSchema? GetSkillEffectFromItem(ItemSchema item)
    {
        return item.Effects.FirstOrDefault(effect =>
            // SkillService.GatheringSkills.Exists(skill =>
            //     skill.GetDisplayName().FromPascalToSnakeCase() == effect.Code
            Skills.GatheringEffectToSkill(effect.Code)
                is not null
            || Skills.CraftingEffectToSkill(effect.Code) is not null
        );
    }

    //
    // Returns:
    //     Returns true if effect a is better than effect b.
    public static bool IsFirstEffectBetter(SimpleEffectSchema a, SimpleEffectSchema b)
    {
        // Use absolute values, since gathering/crafting effects are negative
        return a.Code == b.Code && IsFirstEffectValueBetter(a.Value, b.Value);
    }

    public static bool IsFirstEffectValueBetter(int a, int b)
    {
        // Use absolute values, since gathering/crafting effects are negative
        return Math.Abs(a) > Math.Abs(b);
    }
}

public static class Effect
{
    public const string BoostHp = "boost_hp";
    public const string BoostDmgFire = "boost_dmg_fire";
    public const string BoostDmgEarth = "boost_dmg_earth";
    public const string BoostDmgAir = "boost_dmg_air";
    public const string BoostDmgWater = "boost_dmg_water";
    public const string Restore = "restore";
    public const string Healing = "healing";
    public const string Antipoison = "antipoison";
    public const string Poison = "poison";
    public const string Lifesteal = "lifesteal";
    public const string Reconstitution = "reconstitution";
    public const string Burn = "burn";
    public const string BoostResFire = "boost_res_fire";
    public const string BoostResEarth = "boost_res_earth";
    public const string BoostResAir = "boost_res_air";
    public const string BoostResWater = "boost_res_water";
    public const string Corrupted = "corrupted";
    public const string Guard = "guard";
    public const string Shell = "shell";
    public const string Frenzy = "frenzy";
    public const string VoidDrain = "void_drain";
    public const string BerserkerRage = "berserker_rage";
    public const string VampiricStrike = "vampiric_strike";
    public const string HealingAura = "healing_aura";
    public const string Barrier = "barrier";
    public const string SplashRestore = "splash_restore";
    public const string Heal = "heal";
    public const string Gold = "gold";
    public const string Teleport = "teleport";
    public const string FireAttack = "attack_fire";
    public const string WaterAttack = "attack_water";
    public const string AirAttack = "attack_air";
    public const string EarthAttack = "attack_earth";
    public const string Damage = "dmg";
    public const string FireDamage = "dmg_fire";
    public const string WaterDamage = "dmg_water";
    public const string AirDamage = "dmg_air";
    public const string EarthDamage = "dmg_earth";
    public const string FireResistance = "res_fire";
    public const string WaterResistance = "res_water";
    public const string AirResistance = "res_air";
    public const string EarthResistance = "res_earth";
    public const string CriticalStrike = "critical_strike";
    public const string Wisdom = "wisdom";
    public const string Prospecting = "prospecting";
    public const string Woodcutting = "woodcutting";
    public const string Fishing = "fishing";
    public const string Mining = "mining";
    public const string Alchemy = "alchemy";
    public const string Hitpoints = "hp";
    public const string InventorySpace = "inventory_space";
    public const string Haste = "haste";
    public const string Initiative = "initiative";
    public const string Threat = "threat";
    public const string ProtectiveBubble = "protective_bubble";
    public const string Greed = "greed";
    public const string EnchantedMirror = "enchanted_mirror";

    //
    public const string WeaponcraftingCrafting = "weaponcrafting_crafting";
    public const string GearcraftingCrafting = "gearcrafting_crafting";
    public const string JewelrycraftingCrafting = "jewelrycrafting_crafting";
    public const string CookingCrafting = "cooking_crafting";
    public const string WoodcuttingCrafting = "woodcutting_crafting";
    public const string MiningCrafting = "mining_crafting";
    public const string AlchemyCrafting = "alchemy_crafting";
    public const string FishingCrafting = "fishing_crafting";
    public const string WeaponcraftingGathering = "weaponcrafting_gathering";
    public const string GearcraftingGathering = "gearcrafting_gathering";
    public const string JewelrycraftingGathering = "jewelrycrafting_gathering";
    public const string CookingGathering = "cooking_gathering";
    public const string WoodcuttingGathering = "woodcutting_gathering";
    public const string MiningGathering = "mining_gathering";
    public const string AlchemyGathering = "alchemy_gathering";
    public const string FishingGathering = "fishing_gathering";
}
