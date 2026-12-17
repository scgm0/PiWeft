using PiWeft.Ai.Providers.Anthropic;
using PiWeft.Ai.Providers.Bedrock;
using PiWeft.Ai.Providers.Google;
using PiWeft.Ai.Providers.Mistral;
using PiWeft.Ai.Providers.OpenAi;
using PiWeft.Ai.Providers.PiMessages;

namespace PiWeft.Ai.Providers;

/// 内置聊天协议 provider 的注册清单。CLI 会话网关与桌面「测试连接」共用同一份清单，
/// 免得新增协议只加一边，测试能过而真实会话报 no provider registered。
public static class ProviderDefaults
{
	/// 注册全部聊天协议 provider；<paramref name="httpClient"/> 为空时各 provider 用共享连接池。
	public static void RegisterChatProviders(ModelsGateway gateway, HttpClient? httpClient = null)
	{
		ArgumentNullException.ThrowIfNull(gateway);
		gateway.Register(new AnthropicProvider(httpClient));
		gateway.Register(new OpenAiCompletionsProvider(httpClient));
		gateway.Register(new OpenAiResponsesProvider(httpClient));
		gateway.Register(new GoogleGenerativeAiProvider(httpClient));
		gateway.Register(new GoogleVertexProvider(httpClient));
		gateway.Register(new AzureOpenAiResponsesProvider(httpClient));
		gateway.Register(new BedrockConverseProvider(httpClient));
		gateway.Register(new PiMessagesProvider(httpClient));
		gateway.Register(new MistralConversationsProvider(httpClient));
		gateway.Register(new OpenAiCodexResponsesProvider(httpClient));
	}
}
