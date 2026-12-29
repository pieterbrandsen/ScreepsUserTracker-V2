using System.Configuration;
using System;
using UserTrackerShared.Helpers;
using UserTrackerShared.Models;
using UserTrackerShared.States;
using Xunit;

namespace UserTracker.Tests.Helpers;

public class ScreepsRoomHistoryDtoHelperTests
{
    public ScreepsRoomHistoryDtoHelperTests()
    {
        var configFileMap = new ExeConfigurationFileMap
        {
            ExeConfigFilename = "App.config"
        };
        var configuration = ConfigurationManager.OpenMappedExeConfiguration(configFileMap, ConfigurationUserLevel.None);
        ConfigSettingsState.InitTest(configuration.AppSettings);
    }

    [Fact]
    public void ConvertBody_CountsAllParts()
    {
        var body = new[]
        {
            new BodyPart { Type = "move" },
            new BodyPart { Type = "work" },
            new BodyPart { Type = "carry" },
            new BodyPart { Type = "attack" },
            new BodyPart { Type = "ranged_attack" },
            new BodyPart { Type = "tough" },
            new BodyPart { Type = "heal" },
            new BodyPart { Type = "claim" },
            new BodyPart { Type = "unknown" }
        };

        var counts = new CountByPartDto();
        ScreepsRoomHistoryDtoHelper.ConvertBody(body, counts);

        Assert.Equal(1, counts.Move);
        Assert.Equal(1, counts.Work);
        Assert.Equal(1, counts.Carry);
        Assert.Equal(1, counts.Attack);
        Assert.Equal(1, counts.RangedAttack);
        Assert.Equal(1, counts.Tough);
        Assert.Equal(1, counts.Heal);
        Assert.Equal(1, counts.Claim);
    }

    [Fact]
    public void ComputeExtraIntentPower_AccumulatesBoostEffects()
    {
        var body = new[]
        {
            new BodyPart { Type = "work", Boost = "UO", Hits = 1 },
            new BodyPart { Type = "work", Boost = "LH", Hits = 1 },
            new BodyPart { Type = "attack", Boost = "UH2O", Hits = 1 },
            new BodyPart { Type = "ranged_attack", Boost = "KO", Hits = 1 },
            new BodyPart { Type = "heal", Boost = "LO", Hits = 1 },
            new BodyPart { Type = "work", Boost = "XUHO2", Hits = 0 }
        };

        var intent = new ScreepsRoomHistoryDtoHelper.IntentMapDto();
        ScreepsRoomHistoryDtoHelper.ComputeExtraIntentPower(body, new CountByPartDto(), intent);

        Assert.Equal(2m, intent.Harvest);
        Assert.Equal(0.5m, intent.Build);
        Assert.Equal(0.5m, intent.Repair);
        Assert.Equal(60m, intent.Attack);
        Assert.Equal(20m, intent.RangedAttack);
        Assert.Equal(12m, intent.Heal);
        Assert.Equal(4m, intent.RangedHeal);
    }

    [Fact]
    public void CombineStores_SumsNullableValues()
    {
        var storeA = new Store { energy = 1, power = 2 };
        var storeB = new Store { energy = 3, power = 4 };

        var result = ScreepsRoomHistoryDtoHelper.CombineStores(storeA, storeB);

        Assert.Equal(4m, result.energy);
        Assert.Equal(6m, result.power);
    }

    [Fact]
    public void CombineCountByParts_SumsAllFields()
    {
        var a = new CountByPartDto { Move = 1, Work = 2, Carry = 3 };
        var b = new CountByPartDto { Move = 4, Work = 5, Carry = 6 };

        var result = ScreepsRoomHistoryDtoHelper.CombineCountByParts(a, b);

        Assert.Equal(5, result.Move);
        Assert.Equal(7, result.Work);
        Assert.Equal(9, result.Carry);
    }

    [Fact]
    public void CombineActionLogs_SumsNestedValues()
    {
        var a = new ActionLogDto();
        var b = new ActionLogDto();

        a.Attack.Count = 1;
        a.Attack.Damage = 2;
        a.Harvest.Count = 1;
        a.Harvest.Inflow = 3;
        a.Move.Count = 4;

        b.Attack.Count = 2;
        b.Attack.Damage = 3;
        b.Harvest.Count = 4;
        b.Harvest.Inflow = 5;
        b.Move.Count = 6;

        var result = ScreepsRoomHistoryDtoHelper.CombineActionLogs(a, b);

        Assert.Equal(3, result.Attack.Count);
        Assert.Equal(5, result.Attack.Damage);
        Assert.Equal(5, result.Harvest.Count);
        Assert.Equal(8, result.Harvest.Inflow);
        Assert.Equal(10, result.Move.Count);
    }

    [Fact]
    public void ConvertActiongLog_UpdatesDamageAndGenericCounts()
    {
        var ticks = ConfigSettingsState.TicksInObject;
        var actionLog = new ActionLog
        {
            Attack = new Coordinate(),
            Heal = new Coordinate(),
            Harvest = new Coordinate(),
            Build = new Coordinate(),
            Say = new SayAction(),
            TransferEnergy = new TransferEnergyAction()
        };
        var actionLogDto = new ActionLogDto();
        var body = new CountByPartDto { Attack = 2, Heal = 1, Work = 3 };
        var intent = new ScreepsRoomHistoryDtoHelper.IntentMapDto
        {
            Attack = 1,
            Heal = 1,
            Harvest = 2,
            Build = 1
        };

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, body, intent, 0);

        Assert.Equal(1m / ticks, actionLogDto.Attack.Count);
        Assert.Equal(90m / ticks, actionLogDto.Attack.Damage);
        Assert.Equal(1m / ticks, actionLogDto.Heal.Count);
        Assert.Equal(24m / ticks, actionLogDto.Heal.Heal);
        Assert.Equal(1m / ticks, actionLogDto.Harvest.Count);
        Assert.Equal(10m / ticks, actionLogDto.Harvest.Inflow);
        Assert.Equal(1m / ticks, actionLogDto.Build.Count);
        // BUILD_POWER=5: energy cost matches progress rate 1:1, i.e. workCount * 5.
        Assert.Equal(15m / ticks, actionLogDto.Build.Outflow);
        Assert.Equal(20m / ticks, actionLogDto.Build.Effect);
        Assert.Equal(1m / ticks, actionLogDto.Say.Count);
        Assert.Equal(1m / ticks, actionLogDto.TransferEnergy.Count);
    }

    // ComputeTransferOutflow: the room-history action log has no amount for transferEnergy
    // (see TransferEnergyAction) - these cover the store-delta reconstruction directly, then
    // ConvertCreeps end to end below.

    [Fact]
    public void ComputeTransferOutflow_AttributesStoreDropToTransfer_WhenNothingElseExplainsIt()
    {
        var actionLog = new ActionLog { TransferEnergy = new TransferEnergyAction() };

        // Store dropped 40 with no harvest/repair/build/upgrade this tick - a plain creep-to-
        // structure or creep-to-creep transfer explains all of it.
        var outflow = ScreepsRoomHistoryDtoHelper.ComputeTransferOutflow(
            previousEnergy: 100, currentEnergy: 60, actionLog, workCount: 0, new ScreepsRoomHistoryDtoHelper.IntentMapDto());

        Assert.Equal(40m, outflow);
    }

    [Fact]
    public void ComputeTransferOutflow_SubtractsSameTickHarvestFirst()
    {
        // 5 WORK harvesting (5*2=10) while the store still drops by 40: the transfer must be
        // sized off the residual (50), not the raw store delta, or it would understate it.
        var actionLog = new ActionLog { TransferEnergy = new TransferEnergyAction(), Harvest = new Coordinate() };

        var outflow = ScreepsRoomHistoryDtoHelper.ComputeTransferOutflow(
            previousEnergy: 100, currentEnergy: 60, actionLog, workCount: 5, new ScreepsRoomHistoryDtoHelper.IntentMapDto());

        Assert.Equal(50m, outflow);
    }

    [Fact]
    public void ComputeTransferOutflow_SubtractsSameTickSpendFirst()
    {
        // 4 WORK building (spends 4*5=20, BUILD_POWER=5) while the store drops by 30 net: the
        // transfer is the remaining 10, not the full 30 - repair/build/upgrade are already
        // accounted elsewhere.
        var actionLog = new ActionLog { TransferEnergy = new TransferEnergyAction(), Build = new Coordinate() };

        var outflow = ScreepsRoomHistoryDtoHelper.ComputeTransferOutflow(
            previousEnergy: 100, currentEnergy: 70, actionLog, workCount: 4, new ScreepsRoomHistoryDtoHelper.IntentMapDto());

        Assert.Equal(10m, outflow);
    }

    [Fact]
    public void ComputeTransferOutflow_ReturnsZero_WhenTheResidualIsAnInflow()
    {
        // Store went UP beyond what harvest explains - withdraw, pickup, or receiving someone
        // else's transfer. A real gap (see docs), but not one this method invents an answer for.
        var actionLog = new ActionLog { TransferEnergy = new TransferEnergyAction() };

        var outflow = ScreepsRoomHistoryDtoHelper.ComputeTransferOutflow(
            previousEnergy: 100, currentEnergy: 150, actionLog, workCount: 0, new ScreepsRoomHistoryDtoHelper.IntentMapDto());

        Assert.Equal(0m, outflow);
    }

    private static BaseCreep MakeOwnedCreep(string id, decimal energy, int workParts = 0, ActionLog? actionLog = null)
    {
        var body = new List<BodyPart>();
        for (var i = 0; i < workParts; i++) body.Add(new BodyPart { Type = "work" });
        return new BaseCreep
        {
            Id = id,
            Body = body.ToArray(),
            Store = new Store { energy = energy },
            ActionLog = actionLog ?? new ActionLog(),
        };
    }

    [Fact]
    public void ConvertCreeps_ReportsNoTransferOutflow_OnACreepsFirstObservedTick()
    {
        var previous = new Dictionary<string, decimal>();
        var creep = MakeOwnedCreep("creep1", energy: 60, actionLog: new ActionLog { TransferEnergy = new TransferEnergyAction() });

        var result = ScreepsRoomHistoryDtoHelper.ConvertCreeps([creep], new CreepDto(), previous);

        // No baseline yet - nothing to diff against, so no outflow is invented.
        Assert.Equal(0m, result.ActionLog.TransferEnergy.Outflow * ConfigSettingsState.TicksInObject);
        // But the baseline is now recorded, for next tick.
        Assert.Equal(60m, previous["creep1"]);
    }

    [Fact]
    public void ConvertCreeps_ComputesTransferOutflow_AcrossTwoConsecutiveTicks()
    {
        var previous = new Dictionary<string, decimal>();
        var ticks = ConfigSettingsState.TicksInObject;

        // Tick 1: just seeds the baseline, no transferEnergy this tick.
        var tick1 = MakeOwnedCreep("creep1", energy: 100);
        ScreepsRoomHistoryDtoHelper.ConvertCreeps([tick1], new CreepDto(), previous);
        Assert.Equal(100m, previous["creep1"]);

        // Tick 2: same creep, store dropped 25, tagged with transferEnergy this tick.
        var tick2 = MakeOwnedCreep("creep1", energy: 75, actionLog: new ActionLog { TransferEnergy = new TransferEnergyAction() });
        var result = ScreepsRoomHistoryDtoHelper.ConvertCreeps([tick2], new CreepDto(), previous);

        Assert.Equal(25m, result.ActionLog.TransferEnergy.Outflow * ticks);
        Assert.Equal(75m, previous["creep1"]);
    }

    [Fact]
    public void ConvertCreeps_LeavesTransferOutflowAtZero_WhenNoDictionaryIsSupplied()
    {
        // Enemy/other/power creeps call this with previousOwnedCreepEnergy omitted (default
        // null) - existing behaviour for those must be untouched.
        var creep = MakeOwnedCreep("creep1", energy: 60, actionLog: new ActionLog { TransferEnergy = new TransferEnergyAction() });

        var result = ScreepsRoomHistoryDtoHelper.ConvertCreeps([creep], new CreepDto());

        Assert.Equal(0m, result.ActionLog.TransferEnergy.Outflow);
    }

    // A forked-engine Amount is real for whichever resource was actually moved - transfer,
    // withdraw, pickup and drop all work on any resource, not just energy. Only a ResourceType
    // of "energy" may feed CreepEnergyInflow/Outflow; anything else (or a null forked-engine
    // ResourceType) must not be misattributed as energy.

    [Fact]
    public void ConvertCreeps_UsesForkedEngineAmount_ForAnEnergyTransfer()
    {
        var creep = MakeOwnedCreep("creep1", energy: 60, actionLog: new ActionLog
        {
            TransferEnergy = new TransferEnergyAction { Amount = 40m, ResourceType = "energy" }
        });

        var result = ScreepsRoomHistoryDtoHelper.ConvertCreeps([creep], new CreepDto());

        Assert.Equal(40m, result.ActionLog.TransferEnergy.Outflow * ConfigSettingsState.TicksInObject);
    }

    [Fact]
    public void ConvertCreeps_IgnoresForkedEngineAmount_ForANonEnergyTransfer()
    {
        var previous = new Dictionary<string, decimal> { ["creep1"] = 60 };
        // Store energy is unchanged tick over tick - only a mineral moved, so the store-delta
        // reconstruction this falls back to correctly reports no energy outflow.
        var creep = MakeOwnedCreep("creep1", energy: 60, actionLog: new ActionLog
        {
            TransferEnergy = new TransferEnergyAction { Amount = 200m, ResourceType = "H" }
        });

        var result = ScreepsRoomHistoryDtoHelper.ConvertCreeps([creep], new CreepDto(), previous);

        Assert.Equal(0m, result.ActionLog.TransferEnergy.Outflow);
    }

    [Fact]
    public void ConvertActiongLog_CountsWithdrawInflow_ForEnergy()
    {
        var actionLog = new ActionLog { Withdraw = new WithdrawAction { Amount = 50m, ResourceType = "energy" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        Assert.Equal(50m, actionLogDto.Withdraw.Inflow * ConfigSettingsState.TicksInObject);
    }

    [Fact]
    public void ConvertActiongLog_IgnoresWithdrawInflow_ForANonEnergyResource()
    {
        var actionLog = new ActionLog { Withdraw = new WithdrawAction { Amount = 50m, ResourceType = "U" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        // The count is still exact - only the mineral being read as energy is the bug.
        Assert.Equal(1m, actionLogDto.Withdraw.Count * ConfigSettingsState.TicksInObject);
        Assert.Equal(0m, actionLogDto.Withdraw.Inflow);
    }

    [Fact]
    public void ConvertActiongLog_CountsPickupInflow_ForEnergy()
    {
        var actionLog = new ActionLog { Pickup = new PickupAction { Amount = 30m, ResourceType = "energy" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        Assert.Equal(30m, actionLogDto.Pickup.Inflow * ConfigSettingsState.TicksInObject);
    }

    [Fact]
    public void ConvertActiongLog_IgnoresPickupInflow_ForANonEnergyResource()
    {
        var actionLog = new ActionLog { Pickup = new PickupAction { Amount = 30m, ResourceType = "power" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        Assert.Equal(0m, actionLogDto.Pickup.Inflow);
    }

    [Fact]
    public void ConvertActiongLog_CountsDropOutflow_ForEnergy()
    {
        var actionLog = new ActionLog { Drop = new DropAction { Amount = 20m, ResourceType = "energy" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        Assert.Equal(20m, actionLogDto.Drop.Outflow * ConfigSettingsState.TicksInObject);
    }

    [Fact]
    public void ConvertActiongLog_IgnoresDropOutflow_ForANonEnergyResource()
    {
        var actionLog = new ActionLog { Drop = new DropAction { Amount = 20m, ResourceType = "Z" } };
        var actionLogDto = new ActionLogDto();

        ScreepsRoomHistoryDtoHelper.ConvertActiongLog(actionLog, actionLogDto, new CountByPartDto(), new ScreepsRoomHistoryDtoHelper.IntentMapDto(), null);

        Assert.Equal(0m, actionLogDto.Drop.Outflow);
    }
}

public class ScreepsRoomHistoryDtoHelperStructuresTests
{
    public ScreepsRoomHistoryDtoHelperStructuresTests()
    {
        var configFileMap = new ExeConfigurationFileMap
        {
            ExeConfigFilename = "App.config"
        };
        var configuration = ConfigurationManager.OpenMappedExeConfiguration(configFileMap, ConfigurationUserLevel.None);
        ConfigSettingsState.InitTest(configuration.AppSettings);
    }

    [Fact]
    public void ConvertStructures_UpdatesCountsAndStores()
    {
        var ticks = ConfigSettingsState.TicksInObject;
        var structures = new Structures
        {
            Controller = new StructureController
            {
                Level = 2,
                Progress = 10,
                ProgressTotal = 20,
                User = "owner",
                _upgraded = 5,
                ScorePerTick = 7
            },
            Mineral = new StructureMineral(),
        };
        structures.Deposits["dep1"] = new StructureDeposit();
        structures.Ramparts["rampart1"] = new StructureRampart { Hits = 200 };
        structures.InvaderCores["core1"] = new StructureInvaderCore();
        structures.Walls["wall1"] = new StructureWall { Hits = 100 };
        structures.ConstructionSites["site1"] = new StructureConstructionSite { StructureType = "spawn", Progress = 4, ProgressTotal = 10 };
        structures.Containers["cont1"] = new StructureContainer { Store = new Store { energy = 100 } };
        structures.Extensions["ext1"] = new StructureExtension
        {
            Store = new Store { energy = 50 },
            StoreCapacityResource = new Store { energy = 200 }
        };
        structures.Links["link1"] = new StructureLink
        {
            Store = new Store { energy = 40 },
            StoreCapacityResource = new Store { energy = 80 }
        };
        structures.Sources["source1"] = new StructureSource { Energy = 300, EnergyCapacity = 600 };
        structures.Towers["tower1"] = new StructureTower { Store = new Store { energy = 25 } };

        var dto = new StructuresDto();
        ScreepsRoomHistoryDtoHelper.ConvertStructures(structures, dto);

        Assert.Equal(1m / ticks, dto.Controller.Count);
        Assert.Equal(2m / ticks, dto.Controller.Level);
        Assert.Equal(10m / ticks, dto.Controller.Progress);
        Assert.Equal(20m / ticks, dto.Controller.ProgressTotal);
        Assert.Equal("owner", dto.Controller.UserId);
        Assert.Equal(5m / ticks, dto.Controller.Upgraded);
        Assert.Equal(7m / ticks, dto.Controller.ScorePerTick);

        Assert.Equal(1m / ticks, dto.Mineral.Count);
        Assert.Equal(1m / ticks, dto.Deposit.Count);
        Assert.Equal(1m / ticks, dto.Wall.Count);
        Assert.Equal(100m / ticks, dto.Wall.Hits);
        Assert.Equal(1m / ticks, dto.Rampart.Count);
        Assert.Equal(200m / ticks, dto.Rampart.Hits);
        Assert.Equal(1m / ticks, dto.InvaderCore.Count);
        Assert.Equal(1m / ticks, dto.ConstructionSite.Count);
        Assert.Equal(1m / ticks, dto.ConstructionSite.TypesBuilding["spawn"]);
        Assert.Equal(1m / ticks, dto.Container.Count);
        Assert.Equal(100m / ticks, dto.Container.Store.energy);
        Assert.Equal(1m / ticks, dto.Extension.Count);
        Assert.Equal(50m / ticks, dto.Extension.Energy);
        Assert.Equal(200m / ticks, dto.Extension.EnergyCapacity);
        Assert.Equal(1m / ticks, dto.Link.Count);
        Assert.Equal(40m / ticks, dto.Link.Energy);
        Assert.Equal(80m / ticks, dto.Link.EnergyCapacity);
        Assert.Equal(1m / ticks, dto.Source.Count);
        Assert.Equal(300m / ticks, dto.Source.Energy);
        Assert.Equal(600m / ticks, dto.Source.EnergyCapacity);
        Assert.Equal(1m / ticks, dto.Tower.Count);
        Assert.Equal(25m / ticks, dto.Tower.Energy);
    }

    [Fact]
    public void CombineStructures_MergesCountsAndStores()
    {
        var a = new StructuresDto();
        var b = new StructuresDto();

        a.Controller.Count = 1;
        a.Controller.Level = 2;
        a.Controller.ScorePerTick = 4;
        a.Controller.UserId = "first";
        a.ConstructionSite.TypesBuilding["spawn"] = 1;
        a.Container.Count = 1;
        a.Container.Store.energy = 5;
        a.Storage.Store.energy = 10;

        b.Controller.Count = 2;
        b.Controller.Level = 3;
        b.Controller.ScorePerTick = 6;
        b.Controller.UserId = "second";
        b.ConstructionSite.TypesBuilding["extension"] = 2;
        b.Container.Count = 4;
        b.Container.Store.energy = 6;
        b.Storage.Store.energy = 7;

        ScreepsRoomHistoryDtoHelper.CombineStructures(a, b);

        Assert.Equal(3, a.Controller.Count);
        Assert.Equal(5, a.Controller.Level);
        Assert.Equal(10, a.Controller.ScorePerTick);
        Assert.Equal("first", a.Controller.UserId);
        Assert.Equal(2, a.ConstructionSite.TypesBuilding.Count);
        Assert.Equal(1, a.ConstructionSite.TypesBuilding["spawn"]);
        Assert.Equal(2, a.ConstructionSite.TypesBuilding["extension"]);
        Assert.Equal(5, a.Container.Count);
        var ticks = ConfigSettingsState.TicksInObject;
        Assert.Equal(5m + 6m, a.Container.Store.energy);
        Assert.Equal(10m + 7m, a.Storage.Store.energy);
    }

    [Fact]
    public void CombineCreeps_SumsCountsAndStores()
    {
        var a = new CreepDto { Count = 1, Store = new Store { energy = 2 }, BodyParts = new CountByPartDto { Move = 1 } };
        var b = new CreepDto { Count = 3, Store = new Store { energy = 4 }, BodyParts = new CountByPartDto { Move = 2 } };

        var result = ScreepsRoomHistoryDtoHelper.CombineCreeps(a, b);

        Assert.Equal(4, result.Count);
        Assert.Equal(6, result.Store.energy);
        Assert.Equal(3, result.BodyParts.Move);
    }
}
