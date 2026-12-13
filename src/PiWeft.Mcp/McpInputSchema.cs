using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiWeft.Mcp;

/// <summary>
/// MCP 输入 schema 的声明能力：属性名必须是各家 provider 都接受的形状。
/// Anthropic 等会因为一个 <c>$vectorSearch</c> 这样的参数名拒绝整个请求，这种工具只能从
/// codemode 脚本里调用，不能直接声明给模型。
/// </summary>
public static partial class McpInputSchema
{
	[GeneratedRegex("^[a-zA-Z0-9_.-]{1,64}$", RegexOptions.CultureInvariant)]
	private static partial Regex PropertyName();

	/// <summary>递归检查 <c>properties</c> 里的每个属性名；其它 JSON 值只看结构。</summary>
	public static bool IsDeclarable(JsonNode? schema)
	{
		switch (schema)
		{
			case JsonArray array:
				return array.All(IsDeclarable);
			case JsonObject obj:
				foreach (var (key, value) in obj)
				{
					if (key == "properties" && value is JsonObject properties)
					{
						foreach (var (name, property) in properties)
						{
							if (!PropertyName().IsMatch(name) || !IsDeclarable(property))
							{
								return false;
							}
						}

						continue;
					}

					// const / enum / default / examples 里的是数据值，不是 schema，不按属性名检查。
					if (key is "const" or "enum" or "default" or "examples")
					{
						continue;
					}

					if (!IsDeclarable(value))
					{
						return false;
					}
				}

				return true;
			default:
				return true;
		}
	}
}
