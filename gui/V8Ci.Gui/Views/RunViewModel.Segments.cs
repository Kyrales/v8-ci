using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    public bool IsContinuing => IsStaged && IsContinuation;
    public bool UsesContextFile => string.IsNullOrWhiteSpace(CiProvider);
    public bool UsesCiProvider { get => !UsesContextFile; set { if (!InputsEditable) return; CiProvider = value ? "gitflic" : ""; } }
    public string EffectiveProfileName => SelectedProfile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]) ?? "Основной";
    public string RunImageReference
    {
        get
        {
            if(!IsDocker)return "";
            var name=EffectiveProfileName;
            var image=documents.ReadYamlScalar(documents.ConfigurationPath,["profiles",name,"executor","image"])
                ??documents.ReadYamlScalar(documents.ConfigurationPath,["executor","image"])??"Не задан";
            var variable=System.Text.RegularExpressions.Regex.Match(image,@"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z");
            if(variable.Success)
            {
                var key=variable.Groups[1].Value;
                image=SensitiveValuesCollector.IsSecretVariable(documents,EnvironmentSettings,key)?"[скрыто]":EnvironmentSettings.ReadValue(key)??"Не задан";
            }
            string Safe(string value)=>SensitiveValuesCollector.ContainsSecret(documents,EnvironmentSettings,value)?"[скрыто]":value;
            return Safe(image);
        }
    }
    public string RunImageSummary => !IsDocker ? "" : $"Образ запуска CI: {(SensitiveValuesCollector.ContainsSecret(documents,EnvironmentSettings,EffectiveProfileName)?"[скрыто]":EffectiveProfileName)} · {RunImageReference}";
    public IReadOnlyList<string> ThroughChoices
    {
        get
        {
            try
            {
                if (IsContinuing) return ReadContinuationPlan().Select(stage => stage.VaGroupIndex is not null || stage.IsVaBarrier ? "v8.test.va" : stage.Id).Distinct(StringComparer.Ordinal).ToArray();
                return new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator").ReadValue(["pipelines", SelectedPipeline ?? ""]) is JsonArray stages
                    ? stages.Select(stage => stage is JsonObject item ? item["step"]?.GetValue<string>() : stage?.GetValue<string>())
                        .OfType<string>().Where(PipelineEditor.BuiltInSteps.Contains).Distinct().ToArray() : [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
            { return []; }
        }
    }
    private IReadOnlyList<PlannedStage> ReadContinuationPlan()
        => HandoffPlanPreview.Read(Path.GetFullPath(HandoffIn, documents.Project.RepositoryPath), SensitiveValuesCollector.Collect(documents, EnvironmentSettings, new Dictionary<string, string>()));
    private void SegmentChoicesChanged()
    { Changed(nameof(IsContinuing)); Changed(nameof(UsesContextFile)); Changed(nameof(UsesCiProvider)); Changed(nameof(ThroughChoices)); }
}
