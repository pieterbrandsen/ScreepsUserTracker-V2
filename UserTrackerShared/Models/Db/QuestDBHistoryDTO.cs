using Newtonsoft.Json;

namespace UserTrackerShared.Models.Db
{
    public class QuestDBHistoryDTO
    {
        public decimal StructureCount { get; set; }
        public decimal PlacedStructureCount { get; set; }
        public Dictionary<string, decimal> StructureCounts { get; set; } = [];


        public decimal CreepCount { get; set; }
        public decimal OwnedCreepCount { get; set; }
        public decimal EnemyCreepCount { get; set; }
        public decimal OtherCreepCount { get; set; }
        public decimal PowerCreepCount { get; set; }

        public decimal OwnedCreepPartsCount { get; set; }
        public Dictionary<string, decimal> OwnedCreepPartsCounts { get; set; } = [];

        public decimal CreepIntentCount { get; set; }
        public Dictionary<string, decimal> CreepIntentCounts { get; set; } = [];
        // Harvest only - the room's genuine new energy income.
        public decimal CreepEnergyInflow { get; set; }
        // Repair/build/upgradeController only - genuine consumption.
        public decimal CreepEnergyOutflow { get; set; }
        // Withdraw+pickup / transfer+drop: energy moved between a creep and its own structures or
        // a ground pile it (or a teammate) dropped - hauling and drop mining, not new income or
        // real consumption. Kept out of Inflow/Outflow above.
        public decimal CreepEnergyWithdrawn { get; set; }
        public decimal CreepEnergyTransferred { get; set; }

        public decimal OwnedRoomCount { get; set; }
        public decimal ReservedRoomCount { get; set; }

        public decimal? ControllerLevel { get; set; }
        public decimal? ControllerProgress { get; set; }
        public decimal? ControllerProgressTotal { get; set; }
        public decimal? ControllerPointsPerTick { get; set; }
        public decimal? ControllerScorePerTick { get; set; }

        // Null when detailed output is disabled, preserving the compact schema.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public StructuresDto? Structures { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public CreepsDto? Creeps { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public Dictionary<string, decimal>? GroundResources { get; set; }

        public decimal StoreTotal { get; set; }
        public Dictionary<string, decimal> StoreTotals { get; set; } = [];
    }
}
