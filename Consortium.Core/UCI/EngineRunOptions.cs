using Newtonsoft.Json;

namespace Consortium.Core.UCI;

public class EngineConfig
{
    [JsonProperty("sync_by_depth")]
    public bool SyncByDepth { get; set; } = new();

    [JsonProperty("sync_depth_order_by_time")]
    public bool OrderByTime { get; set; } = new();

    [JsonProperty("print_all_output")]
    public bool PrintAllOutput { get; set; } = new();

    [JsonProperty("print_raw_uci")]
    public bool PrintRawUCI { get; set; } = new();

    [JsonProperty("democracy_bm_fraction")]
    public double DemocracyBestmoveFraction { get; set; } = new();

    [JsonProperty("default_opts")]
    public List<string> DefaultOpts { get; set; } = new();

    [JsonProperty("engines")]
    public List<EngineRunOptions> Engines { get; set; } = new();
}

public class EngineRunOptions
{
    public string Name { get; set; } = null!;
    public string Path { get; set; } = null!;
    public List<string> Opts { get; set; } = new();

    [JsonProperty(PropertyName = "remapped_cmds")]
    public List<string> RemappedCmds { get; set; } = new();
}
