using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.Mcp;

/// <summary>
/// MCP 2026-07-28 的 HTTP 头绑定：<c>Mcp-Method</c> / <c>Mcp-Name</c> 镜像请求方法，
/// 工具 <c>inputSchema</c> 里标了 <c>x-mcp-header</c> 的参数放进 <c>Mcp-Param-*</c>。
/// 注解不合法时整个工具在 HTTP 上不可用，否则服务器会以 -32020 拒绝每次调用。
/// </summary>
internal static class McpHeaderBindings
{
	private const string HeaderAnnotation = "x-mcp-header";
	private const int MaxSchemaDepth = 64;

	/// 值是实例数据，不是 schema：其中的 x-mcp-header 不算注解。
	private static readonly HashSet<string> DataKeywords = ["const", "default", "enum", "examples"];

	private static readonly HashSet<string> PrimitiveTypes = ["string", "integer", "boolean"];

	/// 从 schema 根到参数的属性路径与头名。
	public sealed record Binding(IReadOnlyList<string> Path, string Header);

	/// 合法绑定，或该工具的注解为何不可用。
	public sealed record Result(IReadOnlyList<Binding> Bindings, string? Problem)
	{
		public bool IsValid => Problem is null;
	}

	public static Result Read(JsonObject inputSchema)
	{
		var bindings = new List<Binding>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string? problem = null;

		void Visit(JsonNode? schema, IReadOnlyList<string>? path, int depth)
		{
			if (problem is not null || depth > MaxSchemaDepth)
			{
				return;
			}

			if (schema is JsonArray array)
			{
				foreach (var item in array)
				{
					Visit(item, path: null, depth + 1);
				}

				return;
			}

			if (schema is not JsonObject obj)
			{
				return;
			}

			if (obj.ContainsKey(HeaderAnnotation))
			{
				if (path is null)
				{
					problem = $"{HeaderAnnotation} outside of nested properties";
					return;
				}

				var annotation = ReadAnnotation(obj, seen);
				if (annotation.Problem is not null)
				{
					problem = annotation.Problem;
					return;
				}

				seen.Add(annotation.Header!);
				bindings.Add(new Binding(path, annotation.Header!));
			}

			foreach (var (key, value) in obj)
			{
				if (key == "properties" && path is not null && value is JsonObject properties)
				{
					foreach (var (name, property) in properties)
					{
						Visit(property, [.. path, name], depth + 1);
					}
				}
				else if (key != HeaderAnnotation && !DataKeywords.Contains(key))
				{
					Visit(value, path: null, depth + 1);
				}
			}
		}

		if (inputSchema["properties"] is JsonObject rootProperties)
		{
			foreach (var (name, property) in rootProperties)
			{
				Visit(property, [name], 1);
			}
		}

		foreach (var (key, value) in inputSchema)
		{
			if (key == HeaderAnnotation)
			{
				problem ??= $"{HeaderAnnotation} on the schema root";
			}
			else if (key != "properties" && !DataKeywords.Contains(key))
			{
				Visit(value, path: null, depth: 1);
			}
		}

		return problem is null
			? new Result(bindings, null)
			: new Result([], problem);
	}

	/// <summary>方法头；<c>resources/read</c> 用 uri，<c>tools/call</c> 与 <c>prompts/get</c> 用名字。</summary>
	public static (string Method, string? Name) StandardRequestHeaders(string method, JsonObject? parameters)
	{
		var name = method switch
		{
			"resources/read" => McpProtocol.StringOf(parameters ?? new JsonObject(), "uri"),
			"tools/call" or "prompts/get" => McpProtocol.StringOf(parameters ?? new JsonObject(), "name"),
			_ => null,
		};

		return (method, name is null ? null : EncodeHeaderValue(name));
	}

	/// <summary>
	/// 头的值：无首尾空白、全在可打印 ASCII、且不像 Base64 哨兵时原样发；否则 UTF-8 的 Base64
	/// 包成 <c>=?base64?…?=</c>。像哨兵的值也编码，免得被误读。
	/// </summary>
	public static string EncodeHeaderValue(string value)
	{
		var plain = value == value.Trim() && !IsBase64Sentinel(value);
		for (var index = 0; plain && index < value.Length; index++)
		{
			var code = value[index];
			plain = code is >= (char)0x20 and <= (char)0x7e;
		}

		return plain ? value : "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "?=";
	}

	/// <summary>一次工具调用的 <c>Mcp-Param-*</c> 头；缺席、null 与非原始类型的参数不发头。</summary>
	public static Dictionary<string, string> ParamHeaders(IReadOnlyList<Binding> bindings, JsonObject? arguments)
	{
		var headers = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var binding in bindings)
		{
			JsonNode? value = arguments;
			foreach (var key in binding.Path)
			{
				value = value is JsonObject obj ? obj[key] : null;
			}

			if (ParamValue(value) is { } encoded)
			{
				headers[$"Mcp-Param-{binding.Header}"] = encoded;
			}
		}

		return headers;
	}

	private static string? ParamValue(JsonNode? value)
	{
		if (value is not JsonValue scalar)
		{
			return null;
		}

		if (scalar.TryGetValue<string>(out var text))
		{
			return EncodeHeaderValue(text);
		}

		if (scalar.TryGetValue<bool>(out var boolean))
		{
			return boolean ? "true" : "false";
		}

		return scalar.TryGetValue<long>(out var integer) ? integer.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
	}

	private static (string? Header, string? Problem) ReadAnnotation(JsonObject schema, HashSet<string> seen)
	{
		static (string?, string?) Invalid(string reason) => (null, $"{HeaderAnnotation} {reason}");

		if (schema[HeaderAnnotation] is not JsonValue annotationValue ||
			!annotationValue.TryGetValue<string>(out var header) || header.Length == 0)
		{
			return Invalid("must be a non-empty string");
		}

		if (!IsHeaderToken(header))
		{
			return Invalid($"\"{header}\" is not a valid header name");
		}

		if (seen.Contains(header))
		{
			return Invalid($"\"{header}\" is not unique");
		}

		var types = new List<string>();
		if (schema["type"] is JsonArray typeArray)
		{
			foreach (var item in typeArray)
			{
				if (item is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) && type != "null")
				{
					types.Add(type);
				}
			}
		}
		else if (schema["type"] is JsonValue singleValue && singleValue.TryGetValue<string>(out var single))
		{
			types.Add(single);
		}

		if (types.Count != 1 || !PrimitiveTypes.Contains(types[0]))
		{
			return Invalid($"\"{header}\" must be on a string, integer, or boolean property");
		}

		return (header, null);
	}

	/// RFC 9110 的 token 字符。
	private static bool IsHeaderToken(string value)
	{
		if (value.Length == 0)
		{
			return false;
		}

		foreach (var character in value)
		{
			var valid = char.IsAsciiLetterOrDigit(character) || character is '!' or '#' or '$' or '%' or '&' or '\'' or '*'
				or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
			if (!valid)
			{
				return false;
			}
		}

		return true;
	}

	private static bool IsBase64Sentinel(string value) =>
		value.StartsWith("=?base64?", StringComparison.Ordinal) &&
		value.EndsWith("?=", StringComparison.Ordinal);
}
