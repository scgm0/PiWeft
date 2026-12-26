using System.Net;
using System.Text;
using PiWeft.Cli;
using Xunit;

namespace PiWeft.Cli.Tests;

public sealed class LlamaRouterTests
{
	[Fact]
	public async Task ListReadsStatusShapeArgsAndModalitiesAndReusesInjectedHandler()
	{
		var handler = new FakeHandler("""
			{"data":[
			  {"id":"qwen","name":"Qwen","status":{"value":"loaded","args":["--hf-repo","Qwen/Qwen3"]},"meta":{"n_ctx":8192},"architecture":{"input_modalities":["text","image"]},"source":"preset"},
			  {"id":"llama","status":{"value":"unloaded","args":["--ctx-size","4096"]}}
			]}
			""");

		var models = await LlamaRouter.ListAsync(handler);

		Assert.Equal(2, models.Count);
		Assert.Equal("qwen", models[0].Id);
		Assert.Equal("loaded", models[0].Status);
		Assert.True(models[0].SupportsImages);
		Assert.Equal(8192, models[0].ContextWindow);
		Assert.Equal("llama", models[1].Id);
		Assert.Equal("unloaded", models[1].Status);
		Assert.Equal(4096, models[1].ContextWindow);
		Assert.Equal(["--ctx-size", "4096"], models[1].StatusArgs);

		var classified = LlamaRouter.Classify(models);
		Assert.Equal(["qwen", "llama"], classified.Select(entry => entry.Model.Id));
		Assert.Equal("preset", classified[0].Label);
		Assert.Null(classified[1].Label);

		// 注入的 handler 由调用方持有；连续两次调用不能因为第一次释放客户端而失效。
		Assert.Equal(2, (await LlamaRouter.ListAsync(handler)).Count);
		Assert.Equal(0, handler.DisposedCount);
	}

	[Fact]
	public async Task RequestErrorsUseJsonErrorOrBodyAndReturnNullForNonJsonSuccess()
	{
		var error = new FakeHandler("""{"error":"bad request"}""", HttpStatusCode.BadRequest);
		var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => LlamaRouter.LoadAsync("m", error));
		Assert.Equal("llama.cpp HTTP 400: bad request", exception.Message);

		var plain = new FakeHandler("upstream failed", HttpStatusCode.BadGateway);
		var plainError = await Assert.ThrowsAsync<InvalidOperationException>(() => LlamaRouter.UnloadAsync("m", plain));
		Assert.Equal("llama.cpp HTTP 502: upstream failed", plainError.Message);

		var nonJson = new FakeHandler("not json", HttpStatusCode.OK);
		var props = await LlamaRouter.PropsAsync("m", nonJson);
		Assert.Null(props.ChatTemplate);
		Assert.Empty(props.EffortLevels);
	}

	[Fact]
	public void ThinkingFromPropsAndClassifyFallBackByTemplateAndRank()
	{
		var effort = LlamaRouter.ThinkingFromProps(new LlamaRouter.ServerProps("template", ["none", "low", "high"]));
		Assert.True(effort.Reasoning);
		Assert.Equal("none", effort.ThinkingLevelMap!["off"]);
		Assert.Equal("low", effort.ThinkingLevelMap["low"]);
		Assert.Null(effort.ThinkingLevelMap["medium"]);
		Assert.Equal("chat-template", effort.Compat!["thinkingFormat"]?.GetValue<string>());

		var toggle = LlamaRouter.ThinkingFromProps(new LlamaRouter.ServerProps("enable_thinking", []));
		Assert.True(toggle.Reasoning);
		Assert.Equal("qwen-chat-template", toggle.Compat!["thinkingFormat"]?.GetValue<string>());
		Assert.Equal("medium", toggle.ThinkingLevelMap!["medium"]);

		Assert.False(LlamaRouter.ThinkingFromProps(null).Reasoning);
	}

	private sealed class FakeHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
	{
		public int DisposedCount { get; private set; }

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			if (DisposedCount > 0)
			{
				throw new ObjectDisposedException(nameof(FakeHandler));
			}

			return Task.FromResult(new HttpResponseMessage(status)
			{
				Content = new StringContent(body, Encoding.UTF8, status == HttpStatusCode.OK ? "application/json" : "text/plain"),
			});
		}

		protected override void Dispose(bool disposing)
		{
			DisposedCount++;
			base.Dispose(disposing);
		}
	}
}
