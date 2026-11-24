using KitsuneCode.Core.Config;

namespace KitsuneCode.Tests.Config;

/// <summary>What first-run setup no longer writes: a provider with a model, the way the window's bootstrap adds them.</summary>
static class TestProviders
{
    public static void Bootstrap(KitsunePaths paths)
    {
        var store = new ProviderStore(paths);
        store.AddProvider("llama", ProviderType.OpenAI, "http://127.0.0.1:9931/v1", "{file:C:/AI/llama/api-key.txt}", null);
        store.AddModel("llama", "local", new ModelEntry("local", ContextWindow: 131072, ReasoningLevels: ["low", "medium", "high"], ReasoningEffort: "low"));
        store.SetDefaultModel("local");
    }
}
