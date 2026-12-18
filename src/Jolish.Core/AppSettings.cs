using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jolish.Api;

namespace Jolish.Core;

internal enum AppTheme
{
    System,
    Light,
    Dark,
}

internal sealed class AppSettings
{
    /// <summary>Model id; null = runtime default.</summary>
    public string? Model { get; set; }

    public string Hotkey { get; set; } = "Ctrl+Alt+Q";

    /// <summary>Opens the Ask window (ask how to write something).</summary>
    public string AskHotkey { get; set; } = "Ctrl+Alt+W";

    public AppTheme Theme { get; set; } = AppTheme.System;

    public string ReviewDirectory { get; set; } = AppPaths.DefaultReviewDir;

    public bool StartWithWindows { get; set; }

    /// <summary>The OpenAI-compatible endpoint on 127.0.0.1 that lets other local apps use Copilot through Jolish.</summary>
    public bool ApiServerEnabled { get; set; } = true;

    public int ApiServerPort { get; set; } = ApiServerDefaults.Port;

    /// <summary>Completions the API server runs at once; more requests queue.</summary>
    public int ApiServerConcurrency { get; set; } = ApiServerDefaults.Concurrency;

    /// <summary>Model for API server requests (separate from <see cref="Model"/>); null = runtime default.</summary>
    public string? ApiServerModel { get; set; }

    /// <summary>Bearer key the API server requires; generated on first start.</summary>
    public string? ApiServerKey { get; set; }

    // Prompt overrides; null = use the built-in default so prompt improvements ship with updates.
    public string? PromptEnToZh { get; set; }
    public string? PromptZhToEn { get; set; }
    public string? PromptPolish { get; set; }
    public string? PromptAsk { get; set; }

    [JsonIgnore] public string EffectiveEnToZh => PromptEnToZh ?? Prompts.EnToZh;
    [JsonIgnore] public string EffectiveZhToEn => PromptZhToEn ?? Prompts.ZhToEn;
    [JsonIgnore] public string EffectivePolish => PromptPolish ?? Prompts.Polish;
    [JsonIgnore] public string EffectiveAsk => PromptAsk ?? Prompts.Ask;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), JsonOptions)
                       ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Failed to load settings; using defaults.", ex);
        }

        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.RoamingDir);
        var temp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, AppPaths.SettingsFile, overwrite: true);
    }

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
}
