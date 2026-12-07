using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Mcp;
using Xunit;

namespace PiWeft.Mcp.Tests;

/// MCP 2026-07-28 无状态修订：没有 initialize 握手，每个请求带 _meta，HTTP 上带方法头。
public class McpStatelessTests
{
	private const string Url = "https://mcp.example.test/mcp";

	private static JsonObject DiscoverResult => new()
	{
		["supportedVersions"] = new JsonArray("2026-07-28"),
		["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
		["instructions"] = "stateless instructions",
		["_meta"] = new JsonObject
		{
			["io.modelcontextprotocol/serverInfo"] = new JsonObject
			{
				["name"] = "stateless-server",
				["version"] = "2.0.0",
			},
		},
	};

	[Fact]
	public async Task StdioClientFallsBackToDiscoverWhenInitializeIsRejected()
	{
		var (client, server) = FakeMcpServer.Create(stateless: true);
		await using var _ = client;
		await using var __ = server;

		Assert.Equal("fake-server", client.ServerName);
		Assert.True(client.Capabilities.HasResources);
		Assert.Equal(server.Instructions, client.Instructions);

		Assert.Contains("initialize", server.Methods);
		Assert.Contains("server/discover", server.Methods);
		Assert.DoesNotContain("notifications/initialized", server.Methods);

		var discover = Assert.Single(server.Requests, request => (string?)request["method"] == "server/discover");
		var meta = Assert.IsType<JsonObject>(discover["params"]!["_meta"]);
		Assert.Equal("2026-07-28", (string?)meta["io.modelcontextprotocol/protocolVersion"]);
		Assert.Equal("PiWeft", (string?)meta["io.modelcontextprotocol/clientInfo"]!["name"]);
	}

	[Fact]
	public async Task ConfiguredStatelessProtocolSkipsInitialize()
	{
		var (client, server) = FakeMcpServer.Create("2026-07-28", stateless: true);
		await using var _ = client;
		await using var __ = server;

		Assert.DoesNotContain("initialize", server.Methods);
		Assert.Contains("server/discover", server.Methods);
	}

	[Fact]
	public async Task HttpInitializeRejectedWithAJsonRpcErrorFallsBackToDiscover()
	{
		var handler = new FakeMcpHttpHandler();
		handler.EnqueueStatus(
			HttpStatusCode.BadRequest,
			"""{"jsonrpc":"2.0","id":1,"error":{"code":-32022,"message":"stateless revision only"}}""");
		handler.EnqueueJson(DiscoverResult);
		handler.EnqueueJson(new JsonObject { ["tools"] = new JsonArray() });

		var client = await McpHttpClient.ConnectAsync(
			Url,
			headers: null,
			timeout: TimeSpan.FromSeconds(10),
			httpClient: new HttpClient(handler));
		await using var _ = client;

		Assert.Equal("stateless-server", client.ServerName);
		Assert.Null(handler.LastSessionHeader);

		var discoverIndex = handler.Requests
			.Select((request, index) => (request, index))
			.Single(pair => (string?)pair.request["method"] == "server/discover").index;
		var discoverHeaders = handler.RequestHeaders[discoverIndex];
		Assert.Equal("server/discover", discoverHeaders["Mcp-Method"]);
		Assert.False(discoverHeaders.ContainsKey("Mcp-Session-Id"));

		var discover = handler.Requests[discoverIndex];
		var meta = Assert.IsType<JsonObject>(discover["params"]!["_meta"]);
		Assert.Equal("2026-07-28", (string?)meta["io.modelcontextprotocol/protocolVersion"]);

		// 列举工具也要带方法头。
		Assert.Empty(await client.ListToolsAsync(CancellationToken.None));
		var listIndex = handler.Requests
			.Select((request, index) => (request, index))
			.Single(pair => (string?)pair.request["method"] == "tools/list").index;
		Assert.Equal("tools/list", handler.RequestHeaders[listIndex]["Mcp-Method"]);
	}

	[Fact]
	public async Task HttpToolCallSendsParamHeadersAndRetriesOnHeaderMismatch()
	{
		var handler = new FakeMcpHttpHandler();
		handler.EnqueueJson(DiscoverResult);
		handler.EnqueueJson(new JsonObject
		{
			["tools"] = new JsonArray(new JsonObject
			{
				["name"] = "search",
				["inputSchema"] = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["query"] = new JsonObject { ["type"] = "string" },
						["region"] = new JsonObject { ["type"] = "string", ["x-mcp-header"] = "Region" },
					},
				},
			}),
		});
		handler.EnqueueStatus(
			HttpStatusCode.OK,
			"""{"jsonrpc":"2.0","id":1,"error":{"code":-32020,"message":"header mismatch"}}""");
		handler.EnqueueJson(new JsonObject
		{
			["tools"] = new JsonArray(new JsonObject
			{
				["name"] = "search",
				["inputSchema"] = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["query"] = new JsonObject { ["type"] = "string" },
						["region"] = new JsonObject { ["type"] = "string", ["x-mcp-header"] = "Region" },
					},
				},
			}),
		});
		handler.EnqueueJson(new JsonObject
		{
			["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "ok" }),
		});

		var client = await McpHttpClient.ConnectAsync(
			Url,
			headers: null,
			timeout: TimeSpan.FromSeconds(10),
			httpClient: new HttpClient(handler),
			protocol: "2026-07-28");
		await using var _ = client;

		var tools = await client.ListToolsAsync(CancellationToken.None);
		Assert.Single(tools);

		var result = await client.CallToolAsync(
			"search",
			new JsonObject { ["query"] = "cats", ["region"] = " eu-west " },
			CancellationToken.None);

		Assert.False(result.IsError);
		var callIndex = handler.Requests
			.Select((request, index) => (request, index))
			.First(pair => (string?)pair.request["method"] == "tools/call").index;
		var callHeaders = handler.RequestHeaders[callIndex];
		Assert.Equal("tools/call", callHeaders["Mcp-Method"]);
		Assert.Equal("search", callHeaders["Mcp-Name"]);
		// 首尾有空白、不能原样进头的值按 Base64 哨兵形式发送。
		Assert.Equal("=?base64?IGV1LXdlc3Qg?=", callHeaders["Mcp-Param-Region"]);

		// -32020 之后重新列举工具，再按新绑定重发一次。
		Assert.Equal(2, handler.Requests.Count(request => (string?)request["method"] == "tools/call"));
		Assert.Equal(2, handler.Requests.Count(request => (string?)request["method"] == "tools/list"));
	}

	[Fact]
	public void InvalidHeaderAnnotationsExcludeTheToolOnHttp()
	{
		var bindings = McpHeaderBindings.Read(new JsonObject
		{
			["type"] = "object",
			["properties"] = new JsonObject
			{
				["notPrimitive"] = new JsonObject { ["type"] = "object", ["x-mcp-header"] = "Bad" },
			},
		});

		Assert.False(bindings.IsValid);
		Assert.Contains("must be on a string, integer, or boolean property", bindings.Problem);
	}

	[Fact]
	public void HeaderEncodingKeepsPlainAsciiAndEncodesTheRest()
	{
		Assert.Equal("eu-west", McpHeaderBindings.EncodeHeaderValue("eu-west"));
		Assert.Equal("=?base64?5Lit5paH?=", McpHeaderBindings.EncodeHeaderValue("中文"));
		Assert.Equal("=?base64?PT9iYXNlNjQ/YWJjPz0=?=", McpHeaderBindings.EncodeHeaderValue("=?base64?abc?="));
	}

	[Fact]
	public async Task InputRequiredResultsAreReportedAsUnsupported()
	{
		var handler = new FakeMcpHttpHandler();
		handler.EnqueueJson(DiscoverResult);
		handler.EnqueueJson(new JsonObject
		{
			["resultType"] = "input_required",
			["inputRequests"] = new JsonObject
			{
				["confirm"] = new JsonObject { ["method"] = "elicitation/create" },
			},
		});

		var client = await McpHttpClient.ConnectAsync(
			Url,
			headers: null,
			timeout: TimeSpan.FromSeconds(10),
			httpClient: new HttpClient(handler),
			protocol: "2026-07-28");
		await using var _ = client;

		var error = await Assert.ThrowsAsync<McpException>(() => client.ListToolsAsync(CancellationToken.None));
		Assert.Contains("asks for input", error.Message);
	}
}
