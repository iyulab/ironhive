#if AGENT_FRAMEWORK && !TOGETHER
using Anthropic;
using Google.GenAI;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Chat;
using OpenAI.Responses;
#endif
// What a consumer edits to change vendor, compiled so it stays true. Not run.
internal static class Wiring
{
#if IRONHIVE
    public static global::IronHive.Abstractions.Messages.IMessageGenerator IronHive(string vendor, string key) => vendor switch
    {
        "openai" => new global::IronHive.Providers.OpenAI.OpenAIMessageGenerator(key),
        "anthropic" => new global::IronHive.Providers.Anthropic.AnthropicMessageGenerator(key),
        "google" => new global::IronHive.Providers.GoogleAI.GoogleAIMessageGenerator(key),
        _ => new global::IronHive.Providers.OpenAI.Compatible.ChatCompletion.ChatCompletionMessageGenerator(new global::IronHive.Providers.OpenAI.OpenAIConfig { ApiKey = key, BaseUrl = "https://host/v1" }),
    };
#endif
#if AGENT_FRAMEWORK && !TOGETHER && !LATEST
    public static Microsoft.Agents.AI.AIAgent AgentFramework(string vendor, string key, string model) => vendor switch
    {
        "openai" => new OpenAI.OpenAIClient(key).GetResponsesClient().AsAIAgent(model: model),
        "anthropic" => new AnthropicClient { ApiKey = key }.AsAIAgent(model: model),
        "google" => new Google.GenAI.Client(apiKey: key).AsIChatClient(model).AsAIAgent(),
        _ => new OpenAI.OpenAIClient(new System.ClientModel.ApiKeyCredential(key), new() { Endpoint = new("https://host/v1") }).GetChatClient(model).AsAIAgent(),
    };
#endif
}
