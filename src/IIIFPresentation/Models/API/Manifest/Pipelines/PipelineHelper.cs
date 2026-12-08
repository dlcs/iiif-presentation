using Models.Database.General;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace Models.API.Manifest.Pipelines;

public static class PipelineHelper
{
    public static class TextPipeline
    {
        public const string Name = "text";
        public const string IndexAction = "Index";
        public static readonly string[] Actions = [IndexAction];
        public const string NoTextFoundWarning = "No text resources found";
        public const string OnlyPdfWarning = "No text resources found, so text operations failed. Only the PDF was produced";
    }

    /// <summary>
    /// A recognised pipeline: the type of job it's stored as, the actions it supports and the type of its config
    /// </summary>
    private record PipelineDefinition(string Name, PipelineJobType JobType, string[] Actions, Type ConfigType);

    /// <summary>
    /// Every recognised pipeline. Adding a pipeline only needs an entry here.
    /// </summary>
    private static readonly PipelineDefinition[] Pipelines =
    [
        new(TextPipeline.Name, PipelineJobType.TextService, TextPipeline.Actions, typeof(TextPipelineConfig))
    ];

    private static readonly Dictionary<string, PipelineDefinition> PipelinesByName =
        Pipelines.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<PipelineJobType, PipelineDefinition> PipelinesByJobType =
        Pipelines.ToDictionary(p => p.JobType);

    private const string UnknownPipelineName = "unknown";

    // camelCase matches the casing used by the API. Reading is case-insensitive, so stored config written as
    // PascalCase ("Action") is still read.
    private static readonly JsonSerializerSettings ConfigSerializerSettings = new()
    {
        ContractResolver = new CamelCasePropertyNamesContractResolver()
    };

    private static readonly JsonSerializer ConfigSerializer = JsonSerializer.Create(ConfigSerializerSettings);

    /// <summary>
    /// The type of config for the pipeline with this name, or <see cref="PipelineConfig"/> if the pipeline isn't
    /// recognised
    /// </summary>
    public static Type GetConfigTypeByName(string? name) =>
        name != null && PipelinesByName.TryGetValue(name, out var pipeline)
            ? pipeline.ConfigType
            : typeof(PipelineConfig);

    /// <summary>
    /// The type of job the pipeline with this name is stored as, or null if the pipeline isn't recognised
    /// </summary>
    public static PipelineJobType? GetJobType(this PipelineItem pipelineItem) =>
        pipelineItem.Name != null && PipelinesByName.TryGetValue(pipelineItem.Name, out var pipeline)
            ? pipeline.JobType
            : null;

    /// <summary>
    /// Read <paramref name="config"/> as <paramref name="configType"/>. A config with a wrong-typed setting is read
    /// as a generic <see cref="PipelineConfig"/> rather than failing.
    /// </summary>
    public static IPipelineConfig? ReadConfig(JToken config, Type configType, JsonSerializer serializer)
    {
        try
        {
            return (IPipelineConfig?)config.ToObject(configType, serializer);
        }
        catch (JsonException) when (configType != typeof(PipelineConfig))
        {
            return config.ToObject<PipelineConfig>(serializer);
        }
    }

    /// <summary>
    /// The stored config of this job, read as the config type of its pipeline
    /// </summary>
    public static IPipelineConfig? GetConfig(this PipelineJob job)
    {
        if (string.IsNullOrEmpty(job.Config)) return null;

        var configType = PipelinesByJobType.TryGetValue(job.JobType, out var pipeline)
            ? pipeline.ConfigType
            : typeof(PipelineConfig);

        return ReadConfig(JToken.Parse(job.Config), configType, ConfigSerializer);
    }

    /// <summary>
    /// Serialise a config to the JSON stored on a <see cref="PipelineJob"/>
    /// </summary>
    public static string? SerialiseConfig(IPipelineConfig? config) =>
        config == null ? null : JsonConvert.SerializeObject(config, ConfigSerializerSettings);

    /// <summary>
    /// Whether the pipeline is recognised - its name is a known pipeline and its action is one that pipeline supports
    /// </summary>
    public static bool IsKnownPipeline(this PipelineItem pipelineItem) =>
        pipelineItem.Name != null &&
        PipelinesByName.TryGetValue(pipelineItem.Name, out var pipeline) &&
        pipeline.Actions.Contains(pipelineItem.Config?.Action, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this is a "text" pipeline (case-insensitive). Says nothing about whether its config is valid.
    /// </summary>
    public static bool IsTextPipeline(this PipelineItem pipelineItem) =>
        string.Equals(pipelineItem.Name, TextPipeline.Name, StringComparison.OrdinalIgnoreCase);

    public static bool HasPipelineJob(this PresentationManifest manifest) =>
        manifest.Pipeline?.Count > 0;

    /// <summary>
    /// Reads the "pipeline" property (case-insensitive) of a JSON object
    /// </summary>
    /// <param name="json">The JSON object to read</param>
    /// <param name="pipeline">The pipelines read, or null if the property is null or missing</param>
    /// <returns>Whether the object has a "pipeline" property, including one that is null</returns>
    /// <exception cref="JsonException">The "pipeline" property can't be read as a list of pipelines</exception>
    public static bool TryGetPipeline(this JObject json, out List<PipelineItem>? pipeline)
    {
        if (!json.TryGetValue("pipeline", StringComparison.OrdinalIgnoreCase, out var token))
        {
            pipeline = null;
            return false;
        }

        pipeline = token.ToObject<List<PipelineItem>?>();
        return true;
    }

    public static PipelineItem ToPipelineItem(this PipelineJob job)
    {
        var pipeline = PipelinesByJobType.GetValueOrDefault(job.JobType);

        return new PipelineItem
        {
            Name = pipeline?.Name ?? UnknownPipelineName,
            Config = job.GetConfig(),
            Status = job.Status.ToString(),
            Error = job.Error,
            Warning = job.Warning,
            Created = job.Created,
            Finished = job.Finished
        };
    }
}
