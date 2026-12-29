namespace UserTrackerShared.Models.Db
{
    public abstract class BaseHistoryPointDataParameter
    {
        public string Shard { get; set; }
        public string Room { get; set; }
        public long Tick { get; set; }
        public long Timestamp { get; set; }
        public string Username { get; set; }
        public string RunId { get; set; }
        public string RunVersion { get; set; }
        public string RunProfile { get; set; }
        public string Measurement { get; set; }
        public string Field { get; set; }
        public double? Value { get; set; }

        public BaseHistoryPointDataParameter(string shard, string room, long tick, long timestamp, string username, string measurement, string field, double? value, string runId = "", string runVersion = "", string runProfile = "")
        {
            Shard = shard;
            Room = room;
            Tick = tick;
            Timestamp = timestamp;
            Username = username;
            RunId = runId;
            RunVersion = runVersion;
            RunProfile = runProfile;
            Measurement = measurement;
            Field = field;
            Value = value;
        }
    }
}
