using System.Net;
using System.Text;
using System.Text.Json;
using PiWeft.Ai.Providers.PiImage;
using Xunit;

namespace PiWeft.Ai.Tests;

public class PiImageTests
{
	private const string ResponseBody = """
		{
		  "responseId": "img_1",
		  "output": [
		    { "type": "text", "text": "here is a fox" },
		    { "type": "image", "data": "Zm94", "mimeType": "image/png" }
		  ],
		  "usage": {
		    "input": 12,
		    "output": 34,
		    "cacheRead": 5,
		    "cacheWrite": 2,
		    "totalTokens": 53,
		    "cost": { "input": 0.01, "output": 0.02, "total": 0.03 }
		  }
		}
		""";

	private static Model Model() => new()
	{
		Id = "gemini-3.1-flash-image",
		Provider = "test-radius",
		Api = PiImageProvider.ApiId,
		Type = ModelType.Image,
		BaseUrl = "https://radius.example/v1",
		Input = ["text", "image"],
		Output = ["image", "text"],
		Cost = new ModelCost { Input = 1, Output = 2, CacheRead = 0.1 },
	};

	private static FakeHttpHandler Handler(string body, HttpStatusCode status = HttpStatusCode.OK) => new()
	{
		Responder = _ => new HttpResponseMessage(status)
		{
			Content = new StringContent(body, Encoding.UTF8, "application/json"),
		},
	};

	[Fact]
	public async Task GenerateSendsPiImageRequestAndParsesProviderUsage()
	{
		var handler = Handler(ResponseBody);
		var provider = new PiImageProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input =
				[
					new TextContent { Text = "a fox" },
					new ImageContent { Data = "cmVm", MimeType = "image/png" },
				],
				AspectRatio = "16:9",
				Size = "2K",
			},
			new ProviderRequestOptions { ApiKey = "key", SessionId = "session-1" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Equal("img_1", result.ResponseId);
		Assert.Equal("here is a fox", Assert.IsType<TextContent>(result.Output[0]).Text);
		var image = Assert.IsType<ImageContent>(result.Output[1]);
		Assert.Equal("Zm94", image.Data);
		Assert.Equal("image/png", image.MimeType);

		Assert.Equal(12, result.Usage.Input);
		Assert.Equal(34, result.Usage.Output);
		Assert.Equal(5, result.Usage.CacheRead);
		Assert.Equal(2, result.Usage.CacheWrite);
		Assert.Equal(53, result.Usage.TotalTokens);
		Assert.Equal(0.03, result.Usage.Cost.Total, 6);

		Assert.EndsWith("/v1/image", handler.LastRequest!.RequestUri!.AbsoluteUri);
		using var body = JsonDocument.Parse(handler.LastBody!);
		Assert.Equal("gemini-3.1-flash-image", body.RootElement.GetProperty("model").GetString());
		var input = body.RootElement.GetProperty("context").GetProperty("input");
		Assert.Equal("text", input[0].GetProperty("type").GetString());
		Assert.Equal("image", input[1].GetProperty("type").GetString());
		Assert.Equal("cmVm", input[1].GetProperty("data").GetString());
		var options = body.RootElement.GetProperty("options");
		Assert.Equal("16:9", options.GetProperty("aspectRatio").GetString());
		Assert.Equal("2K", options.GetProperty("size").GetString());
		Assert.Equal("session-1", options.GetProperty("sessionId").GetString());
	}

	[Fact]
	public async Task GenerateRejectsImageInputWhenTheModelOnlyAcceptsText()
	{
		var handler = Handler(ResponseBody);
		var provider = new PiImageProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model() with { Input = ["text"] },
			new ImageGenerationRequest
			{
				Input = [new ImageContent { Data = "cmVm", MimeType = "image/png" }],
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("does not support image input", result.ErrorMessage);
		Assert.Null(handler.LastRequest);
	}

	[Fact]
	public async Task GenerateFormatsTheErrorEnvelope()
	{
		var handler = Handler("""{ "error": { "message": "quota exhausted", "code": "insufficient_quota" } }""", HttpStatusCode.TooManyRequests);
		var provider = new PiImageProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest { Input = [new TextContent { Text = "x" }] },
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("quota exhausted", result.ErrorMessage);
		Assert.Contains("insufficient_quota", result.ErrorMessage);
		Assert.Contains("429", result.ErrorMessage);
	}

	[Fact]
	public async Task GenerateRejectsAnUnknownOutputBlock()
	{
		var handler = Handler("""{ "output": [ { "type": "audio", "data": "x" } ] }""");
		var provider = new PiImageProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest { Input = [new TextContent { Text = "x" }] },
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("unknown output block", result.ErrorMessage);
	}

	[Fact]
	public async Task MissingKeyReturnsAnErrorResult()
	{
		var handler = Handler(ResponseBody);
		var provider = new PiImageProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest { Input = [new TextContent { Text = "x" }] },
			new ProviderRequestOptions());

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("No API key", result.ErrorMessage);
		Assert.Null(handler.LastRequest);
	}
}
