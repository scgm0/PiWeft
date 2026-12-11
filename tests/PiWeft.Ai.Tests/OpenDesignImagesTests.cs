using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Providers.OpenDesign;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 只测协议解析与任务轮询，全程 <see cref="FakeHttpHandler"/>；不发真实请求，也不依赖订阅。
public class OpenDesignImagesTests
{
	private static Model Model() => new()
	{
		Id = "test-image-model",
		Provider = "opendesign",
		Api = OpenDesignImagesProvider.ApiId,
		Type = ModelType.Image,
		BaseUrl = "https://amr-link.open-design.ai/v1",
		Input = ["text"],
		Output = ["image"],
	};

	private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
	{
		Content = new StringContent(body, Encoding.UTF8, "application/json"),
	};

	private static FakeHttpHandler TaskHandler(
		int runningPolls,
		string finalStatus,
		string? error = null)
	{
		var polls = 0;
		return new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/generations")
				{
					return Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					polls++;
					if (polls <= runningPolls)
					{
						return Json(HttpStatusCode.OK, """{"task_id":"task-1","status":"running"}""");
					}

					var root = new JsonObject
					{
						["task_id"] = "task-1",
						["status"] = finalStatus,
						["request_id"] = "req-1",
					};
					var assets = new JsonArray();
					assets.Add(JsonNode.Parse("""{"url":"https://cdn.example/out.png","mime_type":"image/png","size_bytes":4}"""));
					root["assets"] = assets;
					if (error is not null)
					{
						root["error"] = new JsonObject { ["message"] = error };
					}

					return Json(HttpStatusCode.OK, root.ToJsonString());
				}

				if (uri.Host == "cdn.example")
				{
					var content = new ByteArrayContent([1, 2, 3, 4]);
					content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};
	}

	[Fact]
	public async Task GatewaySubmitsPollsAndDownloads()
	{
		var handler = TaskHandler(runningPolls: 1, finalStatus: "succeeded");
		HttpRequestMessage? submitRequest = null;
		HttpRequestMessage? downloadRequest = null;
		var probe = handler.Responder!;
		handler.Responder = request =>
		{
			if (request.Method == HttpMethod.Post)
			{
				submitRequest = request;
			}

			if (request.RequestUri!.Host == "cdn.example")
			{
				downloadRequest = request;
			}

			return probe(request);
		};

		var gateway = new ImagesGateway();
		gateway.Register(new OpenDesignImagesProvider(new HttpClient(handler)));

		var result = await gateway.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a red circle" }],
				AspectRatio = "1:1",
				Size = "1K",
				Background = "transparent",
				OutputFormat = "png",
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		var image = Assert.IsType<ImageContent>(Assert.Single(result.Output));
		Assert.Equal("AQIDBA==", image.Data);
		Assert.Equal("image/png", image.MimeType);
		Assert.Equal("req-1", result.ResponseId);
		Assert.Equal("test-image-model", result.Model);

		var submitted = JsonNode.Parse(handler.Bodies[0])!.AsObject();
		Assert.Equal("test-image-model", submitted["model"]!.GetValue<string>());
		Assert.Equal("a red circle", submitted["prompt"]!.GetValue<string>());
		Assert.Equal("1:1", submitted["output"]!["aspect_ratio"]!.GetValue<string>());
		Assert.Equal("1K", submitted["output"]!["resolution"]!.GetValue<string>());
		Assert.Equal("transparent", submitted["background"]!.GetValue<string>());
		Assert.Equal("png", submitted["output_format"]!.GetValue<string>());
		Assert.True(submitRequest!.Headers.Contains("idempotency-key"));

		// 签名 URL 自带鉴权，下载请求不能带 Bearer。
		Assert.NotNull(downloadRequest);
		Assert.Null(downloadRequest.Headers.Authorization);
	}

	[Fact]
	public async Task PollsUntilSucceeded()
	{
		var handler = TaskHandler(runningPolls: 3, finalStatus: "succeeded");
		var provider = new OpenDesignImagesProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Single(result.Output);
	}

	[Fact]
	public async Task PollRetriesTransientFailure()
	{
		var polls = 0;
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/generations")
				{
					return Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					polls++;
					return polls == 1
						? Json(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"busy"}}""")
						: Json(HttpStatusCode.OK, """{"task_id":"task-1","status":"succeeded","assets":[{"url":"https://cdn.example/out.png","mime_type":"image/png","size_bytes":4}]}""");
				}

				if (uri.Host == "cdn.example")
				{
					var content = new ByteArrayContent([1, 2, 3, 4]);
					content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};

		var provider = new OpenDesignImagesProvider(new HttpClient(handler));
		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Equal(2, polls);
	}

	[Fact]
	public async Task PollGivesUpAfterConsecutiveTransientFailures()
	{
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/generations")
				{
					return Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					return Json(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"busy"}}""");
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};

		var provider = new OpenDesignImagesProvider(new HttpClient(handler));
		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskTimeoutMs = 5_000,
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("busy", result.ErrorMessage!);
	}

	[Fact]
	public async Task SubmitRetriesTransientFailureWithSameIdempotencyKey()
	{
		var posts = 0;
		var keys = new List<string?>();
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/generations")
				{
					posts++;
					keys.Add(request.Headers.TryGetValues("idempotency-key", out var values)
						? values.FirstOrDefault()
						: null);
					return posts == 1
						? Json(HttpStatusCode.ServiceUnavailable, """{"error":{"message":"busy"}}""")
						: Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					return Json(HttpStatusCode.OK, """{"task_id":"task-1","status":"succeeded","assets":[{"url":"https://cdn.example/out.png","mime_type":"image/png","size_bytes":4}]}""");
				}

				if (uri.Host == "cdn.example")
				{
					var content = new ByteArrayContent([1, 2, 3, 4]);
					content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};

		var provider = new OpenDesignImagesProvider(new HttpClient(handler));
		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Equal(2, posts);
		Assert.Equal(2, keys.Count);
		Assert.Equal(keys[0], keys[1]);
		Assert.False(string.IsNullOrEmpty(keys[0]));
	}

	[Fact]
	public async Task GetTaskReusesSubmissionApiKey()
	{
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
				Assert.Equal("key", request.Headers.Authorization?.Parameter);
				return Json(HttpStatusCode.OK, """{"task_id":"task-1","status":"running"}""");
			},
		};

		var provider = new OpenDesignImagesProvider(new HttpClient(handler));
		var snapshot = await provider.GetTaskAsync(
			Model(),
			new ImageTaskSubmission { TaskId = "task-1", ApiKey = "key" },
			new ProviderRequestOptions());

		Assert.Equal(ImageTaskState.Running, snapshot.State);
	}

	[Fact]
	public async Task DownloadRetriesTransientFailure()
	{
		var downloads = 0;
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/generations")
				{
					return Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					return Json(HttpStatusCode.OK, """{"task_id":"task-1","status":"succeeded","assets":[{"url":"https://cdn.example/out.png","mime_type":"image/png","size_bytes":4}]}""");
				}

				if (uri.Host == "cdn.example")
				{
					downloads++;
					if (downloads == 1)
					{
						return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
					}

					var content = new ByteArrayContent([1, 2, 3, 4]);
					content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};

		var provider = new OpenDesignImagesProvider(new HttpClient(handler));
		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Equal(2, downloads);
	}

	[Fact]
	public async Task FailedTaskReturnsProviderMessage()
	{
		var handler = TaskHandler(runningPolls: 0, finalStatus: "failed", error: "quota exhausted");
		var provider = new OpenDesignImagesProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Equal("quota exhausted", result.ErrorMessage);
	}

	[Fact]
	public async Task SubmitErrorIncludesCode()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => Json(
				HttpStatusCode.PaymentRequired,
				"""{"error":{"code":"model_unpriced","message":"no rate defined"}}"""),
		};
		var provider = new OpenDesignImagesProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest { Input = [new TextContent { Text = "a fox" }] },
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("model_unpriced", result.ErrorMessage!);
		Assert.Contains("no rate defined", result.ErrorMessage!);
	}

	[Fact]
	public async Task PollTimeoutReturnsError()
	{
		var handler = TaskHandler(runningPolls: int.MaxValue, finalStatus: "running");
		var provider = new OpenDesignImagesProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input = [new TextContent { Text = "a fox" }],
				TaskTimeoutMs = 30,
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("timed out", result.ErrorMessage!);
	}

	[Fact]
	public async Task UploadsReferenceImagesAndUsesEdits()
	{
		HttpRequestMessage? putRequest = null;
		HttpRequestMessage? editsRequest = null;
		HttpRequestMessage? downloadRequest = null;
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				var uri = request.RequestUri!;
				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/uploads")
				{
					return Json(
						HttpStatusCode.Created,
						"""{"asset_id":"asset-1","upload_url":"https://upload.example/put","upload_expires_in_seconds":300}""");
				}

				if (request.Method == HttpMethod.Put && uri.Host == "upload.example")
				{
					putRequest = request;
					return new HttpResponseMessage(HttpStatusCode.OK);
				}

				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/uploads/asset-1/commit")
				{
					return Json(HttpStatusCode.OK, """{"asset_id":"asset-1","status":"ready"}""");
				}

				if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/api/v1/media/images/edits")
				{
					editsRequest = request;
					return Json(HttpStatusCode.Accepted, """{"task_id":"task-1","status":"queued"}""");
				}

				if (uri.AbsolutePath == "/api/v1/media/images/tasks/task-1")
				{
					return Json(
						HttpStatusCode.OK,
						"""{"task_id":"task-1","status":"succeeded","assets":[{"url":"https://cdn.example/out.png","mime_type":"image/png","size_bytes":4}]}""");
				}

				if (uri.Host == "cdn.example")
				{
					downloadRequest = request;
					var content = new ByteArrayContent([1, 2, 3, 4]);
					content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
					return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
				}

				return new HttpResponseMessage(HttpStatusCode.NotFound);
			},
		};

		var gateway = new ImagesGateway();
		gateway.Register(new OpenDesignImagesProvider(new HttpClient(handler)));
		var imageBytes = Encoding.UTF8.GetBytes("hello");

		var result = await gateway.GenerateAsync(
			Model() with { Input = ["text", "image"] },
			new ImageGenerationRequest
			{
				Input =
				[
					new TextContent { Text = "make it blue" },
					new ImageContent
					{
						Data = Convert.ToBase64String(imageBytes),
						MimeType = "image/png",
					},
				],
				TaskPollIntervalMs = 1,
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.NotNull(editsRequest);
		Assert.Equal("/api/v1/media/images/edits", editsRequest.RequestUri!.AbsolutePath);
		Assert.NotNull(putRequest);
		Assert.Null(putRequest.Headers.Authorization);
		Assert.Equal("hello", handler.Bodies[1]);

		var createBody = JsonNode.Parse(handler.Bodies[0])!.AsObject();
		Assert.Equal("image/png", createBody["mime_type"]!.GetValue<string>());
		Assert.Equal(imageBytes.Length, createBody["size_bytes"]!.GetValue<int>());

		var editsBody = JsonNode.Parse(handler.Bodies[3])!.AsObject();
		Assert.Equal("asset-1", editsBody["images"]![0]!.GetValue<string>());

		Assert.NotNull(downloadRequest);
		Assert.Null(downloadRequest.Headers.Authorization);
	}

	[Fact]
	public async Task RejectsReferenceImagesWhenModelLacksImageInput()
	{
		var calls = 0;
		var handler = new FakeHttpHandler
		{
			Responder = _ =>
			{
				calls++;
				return Json(HttpStatusCode.OK, "{}");
			},
		};
		var provider = new OpenDesignImagesProvider(new HttpClient(handler));

		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest
			{
				Input =
				[
					new TextContent { Text = "a fox" },
					new ImageContent { Data = "cmVm", MimeType = "image/png" },
				],
			},
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("does not support image input", result.ErrorMessage!);
		Assert.Equal(0, calls);
	}

	[Fact]
	public async Task RequiresTextPrompt()
	{
		var provider = new OpenDesignImagesProvider(new HttpClient(new FakeHttpHandler()));
		var result = await provider.GenerateAsync(
			Model(),
			new ImageGenerationRequest { Input = [] },
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("require a text prompt", result.ErrorMessage!);
	}
}
