using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers;

/// OpenAI 兼容 JSON 图像请求的构造：bearer、accept、user-agent、模型头与调用方头。
internal static class ImageWire
{
	public static HttpRequestMessage CreateJsonRequest(
		string url,
		string apiKey,
		Model model,
		ProviderRequestOptions options,
		JsonObject body)
	{
		var request = new HttpRequestMessage(HttpMethod.Post, url)
		{
			Content = new StringContent(body.ToJsonString(PiJson.NodeOptions), Encoding.UTF8, "application/json"),
		};
		request.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
		ImageJson.ApplyJsonRequestHeaders(request, apiKey, model, options);
		return request;
	}
}
