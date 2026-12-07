using System.Text.Json.Nodes;

namespace PiWeft.Mcp;

/// <summary>
/// MCP 2026-07-28 无状态修订的线上规则：没有 <c>initialize</c> 握手，每个请求在
/// <c>params._meta</c> 里声明协议版本与客户端身份，HTTP 上还要把方法与工具名放进
/// <c>Mcp-Method</c> / <c>Mcp-Name</c> 头。
/// </summary>
internal static class McpStateless
{
	public const string ProtocolVersion = "2026-07-28";

	/// 请求头与正文不一致。
	public const int HeaderMismatchCode = -32020;

	/// 缺少请求声明的客户端能力。
	public const int MissingCapabilityCode = -32021;

	/// 不支持请求声明的协议版本。
	public const int UnsupportedVersionCode = -32022;

	/// 只有 2026-07-28 的服务器会用的错误码：能据此确认它是无状态服务器。
	public static readonly int[] ErrorCodes = [HeaderMismatchCode, MissingCapabilityCode, UnsupportedVersionCode];

	public const string ProtocolVersionMetaKey = "io.modelcontextprotocol/protocolVersion";

	public const string ClientInfoMetaKey = "io.modelcontextprotocol/clientInfo";

	public const string ClientCapabilitiesMetaKey = "io.modelcontextprotocol/clientCapabilities";

	public const string ServerInfoMetaKey = "io.modelcontextprotocol/serverInfo";

	public static bool IsErrorCode(int code) => Array.IndexOf(ErrorCodes, code) >= 0;

	/// 请求参数加上无状态元数据；已有 <c>_meta</c> 的键保留。
	public static JsonObject WithMeta(JsonObject? parameters, string clientName, string clientVersion)
	{
		var parametersWithMeta = parameters?.DeepClone() as JsonObject ?? new JsonObject();
		var meta = parametersWithMeta["_meta"] as JsonObject ?? new JsonObject();
		meta[ProtocolVersionMetaKey] = ProtocolVersion;
		meta[ClientInfoMetaKey] = new JsonObject
		{
			["name"] = clientName,
			["version"] = clientVersion,
		};
		meta[ClientCapabilitiesMetaKey] = new JsonObject();
		parametersWithMeta["_meta"] = meta;
		return parametersWithMeta;
	}

	/// <summary>
	/// 无状态请求的结果：<c>resultType</c> 缺省或 <c>complete</c> 才算完成。需要输入的
	/// 多轮请求与扩展结果类型本端不支持，交给调用方报错，不把半个结果当完整结果使用。
	/// </summary>
	public static JsonObject ReadResult(string method, JsonObject result)
	{
		var resultType = result["resultType"]?.GetValue<string>();
		if (resultType is null || resultType == "complete")
		{
			return result;
		}

		if (resultType == "input_required")
		{
			throw new McpException(
				-32600,
				$"MCP {method} asks for input, which this client does not support");
		}

		throw new McpException(-32600, $"Unsupported MCP {method} result type: {resultType}");
	}

	/// <summary>解析 <c>server/discover</c> 的结果，并取 <c>_meta</c> 里的服务器名与版本。</summary>
	public static (McpServerCapabilities Capabilities, string? Instructions, string? Name, string? Version)
		DecodeDiscover(JsonObject result)
	{
		if (result["supportedVersions"] is not JsonArray versions ||
			!versions.Any(version => version?.GetValue<string>() == ProtocolVersion))
		{
			throw new McpException(
				-32600,
				$"MCP server supports none of this client's protocol versions: {result["supportedVersions"]?.ToJsonString() ?? "none"}");
		}

		var name = (string?)null;
		var version = (string?)null;
		if (result["_meta"]?[ServerInfoMetaKey] is JsonObject info)
		{
			name = McpProtocol.StringOf(info, "name");
			version = McpProtocol.StringOf(info, "version");
		}

		return (
			McpServerCapabilities.From(result["capabilities"] as JsonObject),
			McpProtocol.StringOf(result, "instructions"),
			name,
			version);
	}
}
